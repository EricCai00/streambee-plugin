using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MusicBeePlugin.Streaming
{
    internal sealed partial class LibrarySync
    {
        private static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;
        private static readonly string[] Writable = { ".mbp", ".m3u", ".m3u8", ".xspf", ".wpl", ".pls" };
        private readonly HashSet<string> _newEmpty = new HashSet<string>(Same);

        internal sealed class Playlist
        {
            public string url, name, version;
            public string[] files;
            public bool automatic, editable;
        }

        private List<string> Urls()
        {
            var urls = new List<string>();
            _api.Playlist_QueryPlaylists();
            string url;
            while (!string.IsNullOrEmpty(url = _api.Playlist_QueryGetNextPlaylist())) urls.Add(url);
            return urls;
        }

        private Playlist ReadPlaylist(string url)
        {
            var automatic = url.EndsWith(".xautopf", StringComparison.OrdinalIgnoreCase) ||
                            (_api.Playlist_GetType != null && _api.Playlist_GetType(url) == Plugin.PlaylistFormat.Auto);
            var ok = _api.Playlist_QueryFilesEx(url, out var files);
            // Some builds report false with an empty array for an empty list.
            if (!ok && files == null && !automatic)
            {
                var entries = new List<string>();
                if (_api.Playlist_QueryFiles(url))
                {
                    string path;
                    while (!string.IsNullOrEmpty(path = _api.Playlist_QueryGetNextFile())) entries.Add(path);
                }
                else if (!File.Exists(url)) throw new Failure("playlist_unavailable", 503);
                files = entries.ToArray();
            }
            files = files ?? Array.Empty<string>();
            if (files.Any(string.IsNullOrWhiteSpace)) throw new Failure("playlist_unavailable", 503);
            string version;
            using (var hash = SHA256.Create())
                version = Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(
                    url + "\0" + string.Join("\0", files))));
            return new Playlist
            {
                url = url, name = _api.Playlist_GetName(url), files = files, version = version,
                automatic = automatic, editable = !automatic &&
                    Writable.Contains(Path.GetExtension(url), Same)
            };
        }

        private static string PlaylistRoot(IEnumerable<string> urls)
        {
            const string marker = @"\Playlists\";
            return urls.Select(u =>
            {
                var n = u.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                return n > 0 ? u.Substring(0, n + marker.Length) : null;
            }).Where(root => root != null).GroupBy(root => root, Same)
                .OrderByDescending(group => group.Count()).Select(group => group.Key).FirstOrDefault();
        }

        private static string[] Folders(List<string> urls)
        {
            var result = new HashSet<string>(Same) { "" };
            var root = PlaylistRoot(urls);
            if (root != null && Directory.Exists(root))
            {
                var pending = new Stack<string>();
                pending.Push(root);
                while (pending.Count > 0)
                {
                    foreach (var dir in Directory.EnumerateDirectories(pending.Pop()))
                    {
                        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                        if (result.Add(dir.Substring(root.Length))) pending.Push(dir);
                    }
                }
            }
            return result.OrderBy(v => v, Same).ToArray();
        }

        private static bool ValidName(string name) =>
            !string.IsNullOrWhiteSpace(name) && name == name.Trim() && name.Length <= 180 &&
            !name.EndsWith(".", StringComparison.Ordinal) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
            !Regex.IsMatch(name, @"^(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(?:\.|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private object Create(Request input, List<string> urls)
        {
            if (!ValidName(input.name) || input.folder == null || input.folder.Length > 220 ||
                (input.folder.Length > 0 && !input.folder.Split('\\').All(ValidName)))
                throw new Failure("invalid_destination");
            var root = PlaylistRoot(urls);
            var relative = Path.Combine(input.folder, input.name);
            if (root != null)
            {
                var dir = root;
                foreach (var part in input.folder.Split('\\'))
                {
                    dir = Path.Combine(dir, part);
                    if (Directory.Exists(dir) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                        throw new Failure("invalid_destination");
                }
                if (Directory.Exists(dir) && Directory.EnumerateFiles(dir)
                    .Any(f => Same.Equals(Path.GetFileNameWithoutExtension(f), input.name)))
                    throw new Failure("duplicate_playlist", 409);
            }
            if (urls.Any(u => Same.Equals(_api.Playlist_GetName(u), relative)))
                throw new Failure("duplicate_playlist", 409);
            var files = input.path == null ? Array.Empty<string>() : new[] { InLibrary(Library(), input.path) };
            // MusicBee owns the playlist root, extension and database entry.
            var created = _api.Playlist_CreatePlaylist(input.folder, input.name, files);
            if (string.IsNullOrEmpty(created) || urls.Contains(created, Same))
                throw new Failure("create_failed", 500);
            var list = ReadPlaylist(created);
            if (files.Length == 0) _newEmpty.Add(created);
            if (!list.files.SequenceEqual(files, Same)) throw new Failure("playlist_verify_failed", 409);
            return new { list };
        }

        private object EditPlaylist(Request input)
        {
            var urls = Urls();
            if (input.op == "create") return Create(input, urls);
            var url = urls.FirstOrDefault(u => Same.Equals(u, input.url));
            if (url == null) throw new Failure("playlist_missing", 409);
            var list = ReadPlaylist(url);
            if (!list.editable) throw new Failure("read_only", 403);
            if (list.version != input.version) throw new Failure("playlist_conflict", 409);
            if (input.op == "undoCreate" && list.files.Length == 0 && _newEmpty.Contains(url))
            {
                if (!_api.Playlist_DeletePlaylist(url)) throw new Failure("undo_failed", 500);
                _newEmpty.Remove(url);
                return new { removed = true };
            }
            var library = new HashSet<string>(Library(), Same);
            var track = InLibrary(library, input.path);
            var files = list.files.ToList();
            int index = input.index ?? -1;
            if (input.op == "add")
            {
                index = input.index ?? files.Count;
                if (index < 0 || index > files.Count) throw new Failure("invalid_position");
                files.Insert(index, track);
            }
            else
            {
                if (index < 0 || index >= files.Count || !Same.Equals(files[index], track))
                    throw new Failure("playlist_conflict", 409);
                if (input.op == "remove") files.RemoveAt(index);
                else if (input.op == "move")
                {
                    // Shuffle only library positions. Non-library entries retain
                    // their exact slots, even when the move crosses several.
                    var slots = Enumerable.Range(0, files.Count).Where(i => library.Contains(files[i]) &&
                        !files[i].StartsWith(@"\\", StringComparison.Ordinal)).ToList();
                    int from = slots.IndexOf(index), to = slots.IndexOf(input.to ?? -1);
                    if (from < 0 || to < 0) throw new Failure("invalid_position");
                    var ordered = slots.Select(i => files[i]).ToList();
                    ordered.RemoveAt(from);
                    ordered.Insert(to, track);
                    for (int i = 0; i < slots.Count; i++) files[slots[i]] = ordered[i];
                }
                else throw new Failure("invalid_operation");
            }

            if (files.SequenceEqual(list.files, Same)) return new { list };
            // Check again immediately before setting the sequence, after the
            // potentially slow library query. Never replay a stale operation.
            if (ReadPlaylist(url).version != input.version) throw new Failure("playlist_conflict", 409);
            if (!_api.Playlist_SetFiles(url, files.ToArray())) throw new Failure("playlist_write_failed", 500);
            var saved = ReadPlaylist(url);
            if (!saved.files.SequenceEqual(files, Same)) throw new Failure("playlist_verify_failed", 409);
            return new { list = saved };
        }
    }
}
