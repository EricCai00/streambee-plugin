using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using MusicBeePlugin.Logging;
using Field = MusicBeePlugin.Plugin.MetaDataType;

namespace MusicBeePlugin.Streaming
{
    // This API deliberately has a narrower scope than the streaming allow-list.
    // A path in a playlist does not grant permission to modify a file.
    internal sealed partial class LibrarySync
    {
        private readonly Plugin.MusicBeeApiInterface _api;
        private readonly object _gate;
        private readonly string _storage;
        private readonly string _session = Guid.NewGuid().ToString("N");
        private long _library, _playlists;
        private int _writing;
        private readonly object _scan = new object();

        internal LibrarySync(Plugin.MusicBeeApiInterface api, object gate, string storage)
        {
            _api = api;
            _gate = gate;
            _storage = storage;
        }

        internal bool Writing => Volatile.Read(ref _writing) != 0;

        internal void Changed(bool playlistsOnly)
        {
            if (!playlistsOnly) Interlocked.Increment(ref _library);
            Interlocked.Increment(ref _playlists);
        }

        internal sealed class Request
        {
            public string path { get; set; }
            public Dictionary<string, string> before { get; set; }
            public Dictionary<string, string> changes { get; set; }
            public string op { get; set; }
            public string url { get; set; }
            public string version { get; set; }
            public int? index { get; set; }
            public int? to { get; set; }
            public string folder { get; set; }
            public string name { get; set; }
        }

        internal sealed class Failure : Exception
        {
            internal int Status { get; }
            internal Failure(string code, int status = 400) : base(code) { Status = status; }
        }

        // Normal StreamBee access can be open to the entire LAN. This endpoint
        // needs a separate, explicitly provisioned credential off the PC.
        internal bool Allowed(IPAddress address, Dictionary<string, string> headers)
        {
            if (headers.ContainsKey("Origin") || headers.ContainsKey("Sec-Fetch-Site") ||
                !headers.TryGetValue("X-StreamBee-Sync", out var version) || version != "1") return false;
            if (IPAddress.IsLoopback(address)) return true;
            if (!headers.TryGetValue("Authorization", out var supplied)) return false;
            var file = Path.Combine(_storage, "sync-token.txt");
            if (!File.Exists(file)) return false;
            var token = File.ReadAllText(file).Trim();
            if (token.Length < 32 || token.Length > 256) return false;
            var expected = "Bearer " + token;
            if (supplied.Length != expected.Length) return false;
            var diff = 0;
            for (var i = 0; i < expected.Length; i++) diff |= expected[i] ^ supplied[i];
            return diff == 0;
        }

        internal void Serve(Stream stream, IPAddress client, string method, string route,
            Dictionary<string, string> headers, IPluginLogger logger)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024, RecursionLimit = 12 };
            int status = 200;
            string body;
            try
            {
                if (!Allowed(client, headers)) throw new Failure("forbidden", 403);
                if (method != "POST") throw new Failure("post_required", 405);
                if (headers.ContainsKey("Transfer-Encoding") ||
                    !headers.TryGetValue("Content-Type", out var type) ||
                    !string.Equals(type.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase) ||
                    !headers.TryGetValue("Content-Length", out var size) ||
                    !int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var length) ||
                    length < 2 || length > 128 * 1024)
                    throw new Failure("invalid_body");

                var bytes = new byte[length];
                for (var offset = 0; offset < length;)
                {
                    int n = stream.Read(bytes, offset, length - offset);
                    if (n == 0) throw new EndOfStreamException();
                    offset += n;
                }

                Request input;
                try { input = json.Deserialize<Request>(new UTF8Encoding(false, true).GetString(bytes)); }
                catch (Exception) { throw new Failure("invalid_json"); }
                if (input == null) throw new Failure("invalid_body");
                body = json.Serialize(Execute(route, input));
            }
            catch (Failure ex)
            {
                status = ex.Status;
                body = json.Serialize(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "StreamBee sync request failed");
                status = 500;
                body = "{\"error\":\"musicbee_error\"}";
            }
            var payload = Encoding.UTF8.GetBytes(body);
            var head = Encoding.ASCII.GetBytes("HTTP/1.1 " + status.ToString(CultureInfo.InvariantCulture) +
                (status == 200 ? " OK" : " Error") + "\r\nConnection: close\r\nCache-Control: no-store\r\n" +
                "Content-Type: application/json; charset=utf-8\r\nContent-Length: " +
                payload.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n");
            stream.Write(head, 0, head.Length);
            stream.Write(payload, 0, payload.Length);
        }

        private object Status() => new
        {
            protocol = "streambee-sync-v1", session = _session,
            library = Interlocked.Read(ref _library), playlists = Interlocked.Read(ref _playlists)
        };

        internal object Execute(string route, Request input)
        {
            if (route == "status") return Status();
            if (route == "snapshot" || route == "playlists")
            {
                if (!Monitor.TryEnter(_scan)) throw new Failure("busy", 503);
                try { return Snapshot(route == "snapshot"); }
                finally { Monitor.Exit(_scan); }
            }
            lock (_gate)
            {
                if (route == "tags" && input.changes == null) return Tags(input);
                if (route != "tags" && route != "playlist") throw new Failure("unknown_route", 404);
                Interlocked.Exchange(ref _writing, 1);
                try
                {
                    return route == "tags" ? Tags(input) : EditPlaylist(input);
                }
                finally
                {
                    // Even a lost reply or a partial commit must trigger a rescan.
                    Changed(route == "playlist");
                    Interlocked.Exchange(ref _writing, 0);
                }
            }
        }

        private string[] Library()
        {
            if (!_api.Library_QueryFilesEx(null, out var files) || files == null || files.Length == 0 ||
                files.Any(string.IsNullOrWhiteSpace)) throw new Failure("library_unavailable", 503);
            return files;
        }

        private static string InLibrary(IEnumerable<string> files, string path)
        {
            var actual = files.FirstOrDefault(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase));
            if (actual == null || !Path.IsPathRooted(actual) || actual.StartsWith(@"\\", StringComparison.Ordinal))
                throw new Failure("not_in_library", 403);
            return actual;
        }

        private object Snapshot(bool includeTracks)
        {
            var revision = Status();
            List<Playlist> lists;
            string[] folders, files;
            Dictionary<string, Field> fields;
            lock (_gate)
            {
                var urls = Urls();
                if (urls.Count == 0) throw new Failure("playlists_unavailable", 503);
                folders = Folders(urls);
                lists = urls.Select(ReadPlaylist).ToList();
                if (!includeTracks) return new { revision, lists, folders };
                files = Library();
                fields = TagFields();
                fields.Add("love", Field.RatingLove);
            }

            var library = files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var paths = library.Concat(lists.SelectMany(l => l.files)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var tracks = new string[paths.Length][];
            var columns = fields.Values.ToArray();
            // Release the common MusicBee gate regularly for playback and the
            // scanner. The starting revision makes concurrent changes observable.
            for (int start = 0; start < paths.Length; start += 100)
            {
                lock (_gate)
                    for (var i = start; i < Math.Min(start + 100, paths.Length); i++)
                        tracks[i] = ReadTags(paths[i], columns);
            }
            return new { revision, lists, folders, fields = fields.Keys.ToArray(),
                libraryCount = library.Length, paths, tracks };
        }

        private Dictionary<string, Field> TagFields()
        {
            var tags = new Dictionary<string, Field>(StringComparer.Ordinal)
            {
                ["title"] = Field.TrackTitle, ["artist"] = Field.Artist, ["album"] = Field.Album,
                ["albumArtist"] = Field.AlbumArtist, ["year"] = Field.Year, ["genre"] = Field.Genre,
                ["trackNo"] = Field.TrackNo, ["trackCount"] = Field.TrackCount,
                ["discNo"] = Field.DiscNo, ["discCount"] = Field.DiscCount, ["language"] = Field.Language,
                ["composer"] = Field.Composer, ["lyricist"] = Field.Lyricist, ["publisher"] = Field.Publisher,
                ["grouping"] = Field.Grouping, ["sortArtist"] = Field.SortArtist,
                ["sortAlbumArtist"] = Field.SortAlbumArtist, ["comment"] = Field.Comment
            };
            if (_api.Setting_GetFieldName == null) return tags;
            var custom = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Region"] = "region", ["Country"] = "region", ["Album Genre"] = "albumGenre",
                ["Genre Categories"] = "genreCategory", ["Continent (Stored)"] = "continent"
            };
            for (var i = 1; i <= 16; i++)
            {
                var field = (Field)Enum.Parse(typeof(Field), "Custom" + i.ToString(CultureInfo.InvariantCulture));
                if (custom.TryGetValue(_api.Setting_GetFieldName(field) ?? "", out var key) && !tags.ContainsKey(key))
                    tags.Add(key, field);
            }
            return tags;
        }

        private string[] ReadTags(string file, Field[] keys)
        {
            if (_api.Library_GetFileTags == null || !_api.Library_GetFileTags(file, keys, out var values) ||
                values == null || values.Length != keys.Length)
                values = keys.Select(f => _api.Library_GetFileTag(file, f)).ToArray();
            for (int i = 0; i < values.Length; i++) values[i] = values[i] ?? "";
            return values;
        }

        private object Tags(Request input)
        {
            var file = InLibrary(Library(), input.path);
            var fields = TagFields();
            var before = fields.ToDictionary(p => p.Key, p => _api.Library_GetFileTag(file, p.Value) ?? "");
            var changes = input.changes;
            if (changes == null) return new { tags = before };
            if (!File.Exists(file)) throw new Failure("file_unavailable", 409);
            if (changes.Count == 0 || input.before == null) throw new Failure("invalid_tags");
            foreach (var pair in changes)
            {
                var text = pair.Value;
                if (!fields.ContainsKey(pair.Key) || text == null || text.IndexOf('\0') >= 0 ||
                    text.Length > (pair.Key == "comment" ? 16384 : 1024) ||
                    (pair.Key == "title" && string.IsNullOrWhiteSpace(text)))
                    throw new Failure("invalid_tags");
                if (!input.before.TryGetValue(pair.Key, out var old) || old != before[pair.Key])
                    throw new Failure("tag_conflict", 409);
            }

            var changed = new List<string>();
            try
            {
                foreach (var pair in changes)
                {
                    if (before[pair.Key] == pair.Value) continue;
                    if (!_api.Library_SetFileTag(file, fields[pair.Key], pair.Value))
                        throw new Failure("tag_write_failed", 500);
                    changed.Add(pair.Key);
                }
                if (changed.Count > 0 && !_api.Library_CommitTagsToFile(file))
                    throw new Failure("tag_commit_failed", 500);
            }
            catch
            {
                var ok = true;
                foreach (var key in changed) ok &= _api.Library_SetFileTag(file, fields[key], before[key]);
                if (changed.Count > 0) ok &= _api.Library_CommitTagsToFile(file);
                if (!ok) throw new Failure("tag_rollback_failed", 500);
                throw;
            }
            return new { tags = fields.ToDictionary(p => p.Key, p => _api.Library_GetFileTag(file, p.Value) ?? "") };
        }
    }
}
