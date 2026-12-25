using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;
using MusicBeePlugin;
using MusicBeePlugin.Logging;
using MusicBeePlugin.Streaming;
using NSubstitute;
using Xunit;
using Request = MusicBeePlugin.Streaming.LibrarySync.Request;
using Tag = MusicBeePlugin.Plugin.MetaDataType;

namespace MusicBeeRemote.Core.Tests.Streaming
{
    public sealed class LibrarySyncTests : IDisposable
    {
        private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        private readonly string _a, _b, _outside, _url;
        private string[] _files;
        private readonly LibrarySync _sync;
        private readonly Dictionary<Tag, string> _tags = new Dictionary<Tag, string> { [Tag.TrackTitle] = "Before" };
        private string _created;
        private int _index, _writes, _commits;
        private bool _failCommit;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();

        public LibrarySyncTests()
        {
            _a = Path.Combine(_root, "a.mp3");
            _b = Path.Combine(_root, "b.mp3");
            _outside = Path.Combine(_root, "unlisted.mp3");
            File.WriteAllText(_a, "");
            _url = Path.Combine(_root, "Playlists", "Test.mbp");
            Directory.CreateDirectory(Path.Combine(_root, "Playlists", "Folder"));
            _files = new[] { _a, _outside, _b, _a };
            var api = new Plugin.MusicBeeApiInterface
            {
                Library_QueryFilesEx = (string query, out string[] files) => { files = new[] { _a, _b }; return true; },
                Playlist_QueryPlaylists = () => { _index = 0; return true; },
                Playlist_QueryGetNextPlaylist = () => _index++ == 0 ? _url : _index == 2 ? _created : null,
                Playlist_GetName = url => Path.GetFileNameWithoutExtension(url),
                Playlist_QueryFilesEx = (string url, out string[] files) =>
                { files = url == _url ? _files : Array.Empty<string>(); return true; },
                Playlist_SetFiles = (url, files) => { _writes++; _files = files; return true; },
                Playlist_CreatePlaylist = (dir, name, files) =>
                    _created = Path.Combine(_root, "Playlists", dir, name + ".mbp"),
                Playlist_DeletePlaylist = url => { _created = null; return true; },
                Library_GetFileTag = (path, key) => _tags.TryGetValue(key, out var value) ? value : null,
                Setting_GetFieldName = key => key == Tag.Custom4 ? "Region" : null,
                Library_SetFileTag = (file, field, value) => { _writes++; _tags[field] = value; return true; },
                Library_CommitTagsToFile = file => { _commits++; return !_failCommit || _commits > 1; }
            };
            _sync = new LibrarySync(api, new object(), _root);
        }

        private LibrarySync.Playlist Read()
        {
            var data = _json.Serialize(_sync.Execute("playlists", new Request()));
            return _json.Deserialize<Results>(data).lists[0];
        }

        private sealed class Results
        {
            public LibrarySync.Playlist[] lists { get; set; }
            public LibrarySync.Playlist list { get; set; }
        }

        [Fact]
        public void OnlyExplicitClientsAndNonBrowserRequestsCanUseSync()
        {
            var headers = new Dictionary<string, string> { ["X-StreamBee-Sync"] = "1" };
            Assert.True(_sync.Allowed(IPAddress.Loopback, headers));
            var phone = IPAddress.Parse("192.168.1.20");
            Assert.False(_sync.Allowed(phone, headers));
            string token = Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(_root, "sync-token.txt"), token);
            headers["Authorization"] = "Bearer " + token;
            Assert.True(_sync.Allowed(phone, headers));
            headers["Origin"] = "http://example.org";
            Assert.False(_sync.Allowed(IPAddress.Loopback, headers));
        }

        [Fact]
        public void PostReturnsLibraryAndOutsideFilesInSeparateRanges()
        {
            using (var stream = new MemoryStream())
            {
                stream.WriteByte(123);
                stream.WriteByte(125);
                stream.Position = 0;
                _sync.Serve(stream, IPAddress.Loopback, "POST", "snapshot", new Dictionary<string, string>
                {
                    ["X-StreamBee-Sync"] = "1", ["Content-Type"] = "application/json", ["Content-Length"] = "2"
                }, Substitute.For<IPluginLogger>());
                string text = Encoding.UTF8.GetString(stream.ToArray());
                Assert.Contains("200 OK", text);
                Assert.Contains("\"libraryCount\":2", text);
                Assert.Contains("\"region\"", text);
                Assert.Contains("Folder", text);
                Assert.Contains("unlisted.mp3", text);
            }
        }

        [Fact]
        public void MovePreservesOutsideSlotsAndRemoveTargetsOnlyOneOccurrence()
        {
            var move = new Request { op = "move", url = _url, version = Read().version, index = 2, to = 0, path = _b };
            _sync.Execute("playlist", move);
            Assert.Equal(new[] { _b, _outside, _a, _a }, _files);
            Assert.Equal(409, Assert.Throws<LibrarySync.Failure>(() => _sync.Execute("playlist", move)).Status);
            _sync.Execute("playlist", new Request { op = "remove", url = _url, version = Read().version, index = 3, path = _a });
            Assert.Equal(new[] { _b, _outside, _a }, _files);
            _sync.Execute("playlist", new Request { op = "add", url = _url, version = Read().version, index = 1, path = _a });
            Assert.Equal(new[] { _b, _a, _outside, _a }, _files);
            Assert.Equal(3, _writes);
        }

        [Fact]
        public void InvalidWritesLeaveLibraryIntact()
        {
            foreach (var path in new[] { _outside, "http://test", _a + ".bak" })
            {
                Assert.Throws<LibrarySync.Failure>(() => _sync.Execute("tags", new Request { path = path }));
                Assert.Throws<LibrarySync.Failure>(() => _sync.Execute("playlist",
                    new Request { path = path, url = _url, op = "add", version = Read().version }));
            }
            foreach (var folder in new[] { null, "..", @"D:\Music", @"Folder\..\escape", "x/foo", "NUL" })
                Assert.Throws<LibrarySync.Failure>(() => _sync.Execute("playlist",
                    new Request { op = "create", folder = folder, name = "List" }));
            Assert.Null(_created);
            Assert.Equal(0, _writes);
        }

        [Fact]
        public void EmptyListAndFolderRoundTrip()
        {
            var reply = _sync.Execute("playlist", new Request { op = "create", folder = "Folder", name = "新建" });
            var list = _json.Deserialize<Results>(_json.Serialize(reply)).list;
            Assert.EndsWith(@"Folder\新建.mbp", _created);
            Assert.Empty(list.files);
            _sync.Execute("playlist", new Request { op = "undoCreate", url = _created, version = list.version });
            Assert.Null(_created);
        }

        [Fact]
        public void TagWriteChecksOnlyChangedFieldsAndRollsBackFailedCommit()
        {
            var request = new Request
            {
                path = _a, before = new Dictionary<string, string> { ["title"] = "Before", ["region"] = "" },
                changes = new Dictionary<string, string> { ["title"] = "After", ["region"] = "CN" }
            };
            _tags[Tag.Album] = "New album";
            _failCommit = true;
            Assert.Throws<LibrarySync.Failure>(() => _sync.Execute("tags", request));
            Assert.Equal("Before", _tags[Tag.TrackTitle]);
            Assert.Equal("", _tags[Tag.Custom4]);
            _sync.Execute("tags", request);
            Assert.Equal("After", _tags[Tag.TrackTitle]);
            Assert.Equal("CN", _tags[Tag.Custom4]);
            Assert.Equal("New album", _tags[Tag.Album]);
            Assert.Equal(409, Assert.Throws<LibrarySync.Failure>(() => _sync.Execute("tags", request)).Status);
            Assert.Equal(3, _commits);
        }

        public void Dispose() => Directory.Delete(_root, true);
    }
}
