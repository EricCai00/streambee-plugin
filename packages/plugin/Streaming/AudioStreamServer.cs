using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MusicBeePlugin.Logging;
using MusicBeePlugin.Providers;
using MusicBeePlugin.Settings;

namespace MusicBeePlugin.Streaming
{
    /// <summary>
    ///     Small HTTP/1.1 file server used by the Android client for on-device
    ///     playback. Only paths present in MusicBee's current library or one of
    ///     its playlists are served. One byte range is supported so Media3 can
    ///     seek efficiently.
    /// </summary>
    internal sealed class AudioStreamServer : IDisposable
    {
        private const int MaxHeaderBytes = 32 * 1024;
        private const int CopyBufferBytes = 128 * 1024;
        private static readonly char[] QueryValueSeparator = { '=' };
        private static readonly string[] HeaderLineSeparator = { "\r\n" };
        private readonly ILibraryDataProvider _library;
        private readonly IPlaylistDataProvider _playlists;
        private readonly ITrackDataProvider _track;
        private readonly IPlayerDataProvider _player;
        private readonly ILyricsPluginProvider _lyricsPlugins;
        private readonly IPluginLogger _logger;
        private readonly object _apiLock;
        private readonly LibrarySync _sync;
        private readonly ReaderWriterLockSlim _libraryLock = new ReaderWriterLockSlim();
        private HashSet<string> _libraryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource _cancellation;
        private TcpListener _listener;
        private CoreSettings _settings;
        private Task _acceptLoop;

        public AudioStreamServer(
            ILibraryDataProvider library,
            IPlaylistDataProvider playlists,
            ITrackDataProvider track,
            IPlayerDataProvider player,
            IPluginLogger logger,
            ILyricsPluginProvider lyricsPlugins = null,
            object apiLock = null,
            LibrarySync sync = null)
        {
            _library = library ?? throw new ArgumentNullException(nameof(library));
            _playlists = playlists ?? throw new ArgumentNullException(nameof(playlists));
            _track = track ?? throw new ArgumentNullException(nameof(track));
            _player = player ?? throw new ArgumentNullException(nameof(player));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _lyricsPlugins = lyricsPlugins;
            _apiLock = apiLock ?? new object();
            _sync = sync;
        }

        public void Start(int port, CoreSettings settings)
        {
            Stop();
            if (port <= 0 || port > ushort.MaxValue)
            {
                _logger.Warn("Audio streaming disabled: invalid stream port {0}", port);
                return;
            }

            try
            {
                RefreshLibrary();
                _settings = settings ?? new CoreSettings();
                _cancellation = new CancellationTokenSource();
                _listener = new TcpListener(IPAddress.Any, port);
                _listener.Start();
                _acceptLoop = Task.Run(() => AcceptLoop(_cancellation.Token));
                _logger.Info("Audio streaming server listening on port {0}", port);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Audio streaming server failed to start on port {0}", port);
                Stop();
            }
        }

        public void RefreshLibrary()
        {
            try
            {
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                lock (_apiLock)
                {
                    foreach (var path in _library.GetAllTrackPaths() ?? new List<string>())
                        AddStreamablePath(paths, path);

                    foreach (var path in _playlists.GetAllPlaylistTrackPaths() ?? new List<string>())
                        AddStreamablePath(paths, path);
                }

                _libraryLock.EnterWriteLock();
                try
                {
                    _libraryPaths = paths;
                }
                finally
                {
                    _libraryLock.ExitWriteLock();
                }

                _logger.Info(
                    "Audio streaming library and playlist snapshot contains {0} local tracks",
                    paths.Count);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to refresh audio streaming path snapshot");
            }
        }

        private static void AddStreamablePath(HashSet<string> paths, string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return;

            try
            {
                paths.Add(Path.GetFullPath(path));
            }
            catch (Exception)
            {
                // A malformed library or playlist entry must not prevent
                // streaming the remaining files.
            }
        }

        public void Stop()
        {
            var cancellation = _cancellation;
            _cancellation = null;
            cancellation?.Cancel();

            try
            {
                _listener?.Stop();
            }
            catch (SocketException)
            {
                // Listener may already have been stopped during shutdown.
            }

            _listener = null;
            try
            {
                _acceptLoop?.Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
                // Cancellation/Stop tears down AcceptTcpClient; expected.
            }

            _acceptLoop = null;
            cancellation?.Dispose();
        }

        private void AcceptLoop(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch (SocketException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Audio streaming accept failed");
                    continue;
                }

                Task.Run(() => HandleClient(client));
            }
        }

        private void HandleClient(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.NoDelay = true;
                    client.ReceiveTimeout = 15000;
                    client.SendTimeout = 30000;

                    var remote = client.Client.RemoteEndPoint as IPEndPoint;
                    if (remote == null || !IsClientAllowed(remote.Address, _settings))
                    {
                        WriteError(client.GetStream(), 403, "Forbidden");
                        return;
                    }

                    using (var stream = client.GetStream())
                    {
                        var request = ReadRequest(stream);
                        if (request == null)
                        {
                            WriteError(stream, 400, "Bad Request");
                            return;
                        }

                        const string syncPrefix = "/sync/v1/";
                        if (_sync != null && request.Target.StartsWith(syncPrefix, StringComparison.Ordinal))
                        {
                            _sync.Serve(stream, remote.Address, request.Method,
                                request.Target.Substring(syncPrefix.Length), request.Headers, _logger);
                            return;
                        }

                        const string audioPrefix = "/audio/";
                        const string lyricsPrefix = "/lyrics/";
                        const string coverPrefix = "/cover/";
                        const string artistPrefix = "/artist/";
                        const string favoritePrefix = "/favorite/";
                        const string ratingPrefix = "/rating/";
                        const string playedPrefix = "/played/";
                        var requestPath = request.Target.Split('?')[0];
                        var isAudio = requestPath.StartsWith(audioPrefix, StringComparison.Ordinal);
                        var isLyrics = requestPath.StartsWith(lyricsPrefix, StringComparison.Ordinal);
                        var isCover = requestPath.StartsWith(coverPrefix, StringComparison.Ordinal);
                        var isArtist = requestPath.StartsWith(artistPrefix, StringComparison.Ordinal);
                        var isFavorite = requestPath.StartsWith(favoritePrefix, StringComparison.Ordinal);
                        var isRating = requestPath.StartsWith(ratingPrefix, StringComparison.Ordinal);
                        var isPlayed = requestPath.StartsWith(playedPrefix, StringComparison.Ordinal);
                        if (!isAudio && !isLyrics && !isCover && !isArtist && !isFavorite && !isRating && !isPlayed)
                        {
                            WriteError(stream, 404, "Not Found");
                            return;
                        }

                        var isRead = string.Equals(request.Method, "GET", StringComparison.Ordinal) ||
                                     string.Equals(request.Method, "HEAD", StringComparison.Ordinal);
                        var isWrite = (isFavorite || isRating || isPlayed) &&
                                      string.Equals(request.Method, "PUT", StringComparison.Ordinal);
                        if (!isRead && !isWrite)
                        {
                            WriteError(stream, 405, "Method Not Allowed", "Allow: GET, HEAD, PUT\r\n");
                            return;
                        }

                        var prefix = isAudio ? audioPrefix : isLyrics ? lyricsPrefix :
                            isCover ? coverPrefix : isArtist ? artistPrefix :
                            isFavorite ? favoritePrefix : isRating ? ratingPrefix : playedPrefix;
                        var encoded = requestPath.Substring(prefix.Length);
                        var path = DecodePath(encoded);
                        if (path == null || (!isArtist && !IsLibraryPath(path)))
                        {
                            WriteError(stream, 404, "Not Found");
                            return;
                        }

                        if (isAudio)
                            ServeFile(stream, request, path);
                        else if (isLyrics)
                            ServeLyrics(stream, request, path);
                        else if (isCover)
                            ServeArtwork(stream, request, path);
                        else if (isArtist)
                            ServeArtistPicture(stream, request, path);
                        else if (isFavorite)
                            ServeFavorite(stream, request, path);
                        else if (isRating)
                            ServeRating(stream, request, path);
                        else
                            ServePlayed(stream, request, path);
                    }
                }
                catch (IOException ex)
                {
                    _logger.Debug("Audio stream client disconnected: {0}", ex.Message);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Audio streaming request failed");
                }
            }
        }

        private bool IsLibraryPath(string path)
        {
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch (Exception)
            {
                return false;
            }

            _libraryLock.EnterReadLock();
            try
            {
                return _libraryPaths.Contains(fullPath) && File.Exists(fullPath);
            }
            finally
            {
                _libraryLock.ExitReadLock();
            }
        }

        private static void ServeFile(Stream output, HttpRequest request, string path)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete, CopyBufferBytes, FileOptions.SequentialScan))
            {
                var playableOffset = DetectPlayableOffset(file, path, out var contentType);
                var playableLength = file.Length - playableOffset;
                var start = 0L;
                var end = playableLength - 1;
                var partial = false;

                if (request.Headers.TryGetValue("range", out var rangeHeader))
                {
                    if (!TryParseRange(rangeHeader, playableLength, out start, out end))
                    {
                        WriteError(output, 416, "Range Not Satisfiable",
                            "Content-Range: bytes */" + playableLength.ToString(CultureInfo.InvariantCulture) +
                            "\r\n");
                        return;
                    }

                    partial = true;
                }

                var length = end - start + 1;
                var headers = new StringBuilder()
                    .Append("HTTP/1.1 ").Append(partial ? "206 Partial Content" : "200 OK").Append("\r\n")
                    .Append("Connection: close\r\n")
                    .Append("Accept-Ranges: bytes\r\n")
                    .Append("Content-Type: ").Append(contentType).Append("\r\n")
                    .Append("Content-Length: ").Append(length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                if (partial)
                {
                    headers.Append("Content-Range: bytes ")
                        .Append(start.ToString(CultureInfo.InvariantCulture)).Append('-')
                        .Append(end.ToString(CultureInfo.InvariantCulture)).Append('/')
                        .Append(playableLength.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                }

                headers.Append("\r\n");
                WriteAscii(output, headers.ToString());
                if (string.Equals(request.Method, "HEAD", StringComparison.Ordinal))
                    return;

                file.Position = playableOffset + start;
                var remaining = length;
                var buffer = new byte[CopyBufferBytes];
                while (remaining > 0)
                {
                    var read = file.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                    if (read <= 0)
                        break;
                    output.Write(buffer, 0, read);
                    remaining -= read;
                }
            }
        }

        /// <summary>
        ///     Some downloaders create files with an .mp3 extension but store an MP4/M4A
        ///     container behind an ID3 tag. MusicBee tolerates that layout, while Media3's
        ///     MP4 extractor requires the first MP4 box at byte zero. Expose the container
        ///     as a virtual stream without the leading ID3 tag so range requests remain
        ///     consistent and standards-compliant.
        /// </summary>
        internal static long DetectPlayableOffset(Stream stream, string path, out string contentType)
        {
            contentType = ContentType(path);
            if (stream == null || !stream.CanRead || !stream.CanSeek || stream.Length < 8)
                return 0;

            var originalPosition = stream.Position;
            try
            {
                if (HasMp4FileTypeBox(stream, 0))
                {
                    contentType = "audio/mp4";
                    return 0;
                }

                if (stream.Length < 18)
                    return 0;

                stream.Position = 0;
                var header = new byte[10];
                if (stream.Read(header, 0, header.Length) != header.Length ||
                    header[0] != (byte)'I' || header[1] != (byte)'D' || header[2] != (byte)'3' ||
                    (header[6] & 0x80) != 0 || (header[7] & 0x80) != 0 ||
                    (header[8] & 0x80) != 0 || (header[9] & 0x80) != 0)
                    return 0;

                var tagSize = ((long)header[6] << 21) |
                              ((long)header[7] << 14) |
                              ((long)header[8] << 7) |
                              header[9];
                var candidate = header.Length + tagSize;
                if (HasMp4FileTypeBox(stream, candidate))
                {
                    contentType = "audio/mp4";
                    return candidate;
                }

                // ID3v2.4 can place a ten-byte footer after the declared tag payload.
                if ((header[5] & 0x10) != 0 && HasMp4FileTypeBox(stream, candidate + 10))
                {
                    contentType = "audio/mp4";
                    return candidate + 10;
                }

                return 0;
            }
            finally
            {
                stream.Position = originalPosition;
            }
        }

        private static bool HasMp4FileTypeBox(Stream stream, long offset)
        {
            if (offset < 0 || offset > stream.Length - 8)
                return false;

            stream.Position = offset;
            var boxHeader = new byte[8];
            if (stream.Read(boxHeader, 0, boxHeader.Length) != boxHeader.Length)
                return false;

            var boxSize = ((long)boxHeader[0] << 24) |
                          ((long)boxHeader[1] << 16) |
                          ((long)boxHeader[2] << 8) |
                          boxHeader[3];
            return boxSize >= 8 && boxSize <= stream.Length - offset &&
                   boxHeader[4] == (byte)'f' && boxHeader[5] == (byte)'t' &&
                   boxHeader[6] == (byte)'y' && boxHeader[7] == (byte)'p';
        }

        private void ServeLyrics(Stream output, HttpRequest request, string path)
        {
            string lyrics;
            bool pending;
            lock (_apiLock)
            {
                lyrics = ResolveLyrics(path, out pending);
            }
            if (lyrics.Length == 0)
            {
                if (pending)
                {
                    WriteAscii(output,
                        "HTTP/1.1 202 Accepted\r\n" +
                        "Connection: close\r\n" +
                        "Retry-After: 1\r\n" +
                        "Content-Length: 0\r\n\r\n");
                    return;
                }
                WriteError(output, 404, "Not Found");
                return;
            }

            var body = Encoding.UTF8.GetBytes(lyrics);
            WriteAscii(output,
                "HTTP/1.1 200 OK\r\n" +
                "Connection: close\r\n" +
                "Content-Type: text/plain; charset=utf-8\r\n" +
                "Content-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n");
            if (!string.Equals(request.Method, "HEAD", StringComparison.Ordinal))
                output.Write(body, 0, body.Length);
        }

        internal string ResolveLyrics(string path, out bool pending)
        {
            pending = false;
            var lyrics = _library.GetLyricsForTrack(path) ?? string.Empty;
            if (lyrics.Length > 0)
                return lyrics;

            if (PathsEqual(path, _track.GetNowPlayingFileUrl()))
            {
                // Keep MusicBee's native provider pipeline for the computer's
                // current track. The first call may complete asynchronously.
                lyrics = _track.GetNowPlayingLyrics() ?? string.Empty;
                pending = lyrics.Length == 0;
                return lyrics;
            }

            // App playback is independent from MusicBee playback. Invoke enabled
            // lyrics-retrieval plugins with the requested file and its tags; this
            // never changes MusicBee's now-playing list or transport state.
            var pluginLookup = _lyricsPlugins?.GetLyricsForTrack(path);
            if (pluginLookup == null)
                return string.Empty;

            pending = pluginLookup.IsPending;
            return pluginLookup.Lyrics;
        }

        internal static bool PathsEqual(string first, string second)
        {
            if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
                return false;

            try
            {
                return string.Equals(
                    Path.GetFullPath(first),
                    Path.GetFullPath(second),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
            }
        }

        private void ServeArtwork(Stream output, HttpRequest request, string path)
        {
            byte[] body;
            lock (_apiLock)
            {
                body = _library.GetArtworkDataForTrack(path) ?? Array.Empty<byte>();
            }
            if (body.Length == 0)
            {
                WriteError(output, 404, "Not Found");
                return;
            }

            WriteAscii(output,
                "HTTP/1.1 200 OK\r\n" +
                "Connection: close\r\n" +
                "Cache-Control: private, max-age=3600\r\n" +
                "Content-Type: " + ArtworkContentType(body) + "\r\n" +
                "Content-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n");
            if (!string.Equals(request.Method, "HEAD", StringComparison.Ordinal))
                output.Write(body, 0, body.Length);
        }

        private void ServeArtistPicture(Stream output, HttpRequest request, string artist)
        {
            byte[] body;
            lock (_apiLock)
            {
                body = _library.GetArtistPictureData(artist) ?? Array.Empty<byte>();
            }
            if (body.Length == 0)
            {
                WriteError(output, 404, "Not Found");
                return;
            }

            WriteAscii(output,
                "HTTP/1.1 200 OK\r\n" +
                "Connection: close\r\n" +
                "Cache-Control: private, max-age=3600\r\n" +
                "Content-Type: " + ArtworkContentType(body) + "\r\n" +
                "Content-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n");
            if (!string.Equals(request.Method, "HEAD", StringComparison.Ordinal))
                output.Write(body, 0, body.Length);
        }

        private void ServeFavorite(Stream output, HttpRequest request, string path)
        {
            bool lovedState;
            lock (_apiLock)
            {
                if (string.Equals(request.Method, "PUT", StringComparison.Ordinal))
                {
                    if (!TryGetBooleanQueryValue(request.Target, "loved", out var loved))
                    {
                        WriteError(output, 400, "Bad Request");
                        return;
                    }

                    if (!_library.SetTrackLoved(path, loved))
                    {
                        _logger.Warn("Favorite update failed for library path (length {0})", path.Length);
                        WriteError(output, 500, "Internal Server Error");
                        return;
                    }
                }

                lovedState = _library.IsTrackLoved(path);
            }

            WriteTrackValue(output, request, lovedState ? "loved" : "normal");
        }

        private void ServeRating(Stream output, HttpRequest request, string path)
        {
            var write = string.Equals(request.Method, "PUT", StringComparison.Ordinal);
            float? value = null;
            if (write && (!TryGetQueryValue(request.Target, "value", out var text) ||
                          !TrackDataProvider.TryParseRating(text, out value)))
            {
                WriteError(output, 400, "Bad Request");
                return;
            }

            string rating;
            lock (_apiLock)
            {
                if (write && !_track.SetTrackRating(path, value))
                {
                    _logger.Warn("Star rating update failed for library path (length {0})", path.Length);
                    WriteError(output, 500, "Internal Server Error");
                    return;
                }

                rating = _track.GetTrackRating(path);
            }

            WriteTrackValue(output, request, rating);
        }

        private static void WriteTrackValue(Stream output, HttpRequest request, string value)
        {
            var body = Encoding.ASCII.GetBytes(value);
            WriteAscii(output,
                "HTTP/1.1 200 OK\r\n" +
                "Connection: close\r\n" +
                "Cache-Control: no-store\r\n" +
                "Content-Type: text/plain; charset=us-ascii\r\n" +
                "Content-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n");
            if (!string.Equals(request.Method, "HEAD", StringComparison.Ordinal))
                output.Write(body, 0, body.Length);
        }

        private void ServePlayed(Stream output, HttpRequest request, string path)
        {
            if (!TryGetBooleanQueryValue(request.Target, "scrobble", out var scrobble))
            {
                WriteError(output, 400, "Bad Request");
                return;
            }

            bool recorded;
            lock (_apiLock)
            {
                recorded = _player.RecordAppPlayback(path, scrobble);
            }

            if (!recorded)
            {
                WriteError(output, 500, "Internal Server Error");
                return;
            }

            WriteAscii(output,
                "HTTP/1.1 204 No Content\r\n" +
                "Connection: close\r\n" +
                "Cache-Control: no-store\r\n" +
                "Content-Length: 0\r\n\r\n");
        }

        private static bool TryGetBooleanQueryValue(string target, string name, out bool value)
        {
            value = false;
            return TryGetQueryValue(target, name, out var text) && bool.TryParse(text, out value);
        }

        private static bool TryGetQueryValue(string target, string name, out string value)
        {
            value = null;
            var queryStart = target.IndexOf('?');
            if (queryStart < 0 || queryStart == target.Length - 1)
                return false;

            foreach (var item in target.Substring(queryStart + 1).Split('&'))
            {
                var parts = item.Split(QueryValueSeparator, 2);
                if (parts.Length == 2 && string.Equals(parts[0], name, StringComparison.OrdinalIgnoreCase))
                {
                    value = parts[1];
                    return true;
                }
            }

            return false;
        }

        private static string ArtworkContentType(byte[] data)
        {
            if (data.Length >= 3 && data[0] == 0xff && data[1] == 0xd8 && data[2] == 0xff)
                return "image/jpeg";
            if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4e && data[3] == 0x47)
                return "image/png";
            if (data.Length >= 6 && data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46)
                return "image/gif";
            if (data.Length >= 12 && data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 &&
                data[8] == 0x57 && data[9] == 0x45 && data[10] == 0x42 && data[11] == 0x50)
                return "image/webp";
            return "application/octet-stream";
        }

        internal static bool TryParseRange(string value, long fileLength, out long start, out long end)
        {
            start = 0;
            end = fileLength - 1;
            if (fileLength <= 0 || string.IsNullOrWhiteSpace(value) ||
                !value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                return false;

            var spec = value.Substring(6).Trim();
            if (spec.Contains(","))
                return false;

            var parts = spec.Split('-');
            if (parts.Length != 2)
                return false;

            if (parts[0].Length == 0)
            {
                if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var suffix) ||
                    suffix <= 0)
                    return false;
                suffix = Math.Min(suffix, fileLength);
                start = fileLength - suffix;
                end = fileLength - 1;
                return true;
            }

            if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out start) ||
                start < 0 || start >= fileLength)
                return false;

            if (parts[1].Length == 0)
            {
                end = fileLength - 1;
                return true;
            }

            if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out end) ||
                end < start)
                return false;
            end = Math.Min(end, fileLength - 1);
            return true;
        }

        internal static string DecodePath(string encoded)
        {
            if (string.IsNullOrWhiteSpace(encoded))
                return null;
            try
            {
                var base64 = encoded.Replace('-', '+').Replace('_', '/');
                switch (base64.Length % 4)
                {
                    case 2: base64 += "=="; break;
                    case 3: base64 += "="; break;
                    case 1: return null;
                }

                return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            }
            catch (FormatException)
            {
                return null;
            }
        }

        internal static bool IsClientAllowed(IPAddress address, CoreSettings settings)
        {
            if (address == null || IPAddress.IsLoopback(address))
                return true;
            settings = settings ?? new CoreSettings();
            var mode = settings.filter_mode ?? "all";
            if (string.Equals(mode, "all", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(mode, "specific", StringComparison.OrdinalIgnoreCase))
                return (settings.allowed_addresses ?? new List<string>())
                    .Any(item => AddressMatches(address, item));
            if (!string.Equals(mode, "range", StringComparison.OrdinalIgnoreCase) ||
                !IPAddress.TryParse(settings.base_ip, out var baseAddress))
                return false;

            var actual = address.MapToIPv4().GetAddressBytes();
            var basis = baseAddress.MapToIPv4().GetAddressBytes();
            return actual[0] == basis[0] && actual[1] == basis[1] && actual[2] == basis[2] &&
                   actual[3] >= basis[3] && actual[3] <= settings.last_octet_max;
        }

        private static bool AddressMatches(IPAddress address, string entry)
        {
            entry = entry?.Trim();
            if (string.IsNullOrEmpty(entry))
                return false;
            var slash = entry.IndexOf('/');
            if (slash < 0)
                return string.Equals(entry, address.ToString(), StringComparison.OrdinalIgnoreCase);

            if (!IPAddress.TryParse(entry.Substring(0, slash), out var network) ||
                !int.TryParse(entry.Substring(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture,
                    out var prefix))
                return false;
            var actual = address.MapToIPv4().GetAddressBytes();
            var basis = network.MapToIPv4().GetAddressBytes();
            if (prefix < 0 || prefix > 32)
                return false;
            var actualValue = ((uint)actual[0] << 24) | ((uint)actual[1] << 16) |
                              ((uint)actual[2] << 8) | actual[3];
            var basisValue = ((uint)basis[0] << 24) | ((uint)basis[1] << 16) |
                             ((uint)basis[2] << 8) | basis[3];
            var mask = prefix == 0 ? 0U : uint.MaxValue << (32 - prefix);
            return (actualValue & mask) == (basisValue & mask);
        }

        private static HttpRequest ReadRequest(Stream stream)
        {
            var bytes = new List<byte>();
            var matched = 0;
            var terminator = new byte[] { 13, 10, 13, 10 };
            while (bytes.Count < MaxHeaderBytes)
            {
                var value = stream.ReadByte();
                if (value < 0)
                    return null;
                var current = (byte)value;
                bytes.Add(current);
                matched = current == terminator[matched] ? matched + 1 : current == terminator[0] ? 1 : 0;
                if (matched == terminator.Length)
                    break;
            }

            if (matched != terminator.Length)
                return null;

            var lines = Encoding.ASCII.GetString(bytes.ToArray()).Split(HeaderLineSeparator, StringSplitOptions.None);
            var first = lines[0].Split(' ');
            if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
                return null;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                if (line.Length == 0)
                    break;
                var separator = line.IndexOf(':');
                if (separator <= 0)
                    return null;
                headers[line.Substring(0, separator).Trim()] = line.Substring(separator + 1).Trim();
            }

            return new HttpRequest(first[0], first[1], headers);
        }

        private static string ContentType(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".mp3": return "audio/mpeg";
                case ".m4a":
                case ".m4b":
                case ".mp4": return "audio/mp4";
                case ".aac": return "audio/aac";
                case ".flac": return "audio/flac";
                case ".ogg":
                case ".oga": return "audio/ogg";
                case ".opus": return "audio/opus";
                case ".wav": return "audio/wav";
                default: return "application/octet-stream";
            }
        }

        private static void WriteError(Stream stream, int code, string reason, string extraHeaders = "")
        {
            var body = Encoding.UTF8.GetBytes(reason + "\n");
            WriteAscii(stream,
                "HTTP/1.1 " + code.ToString(CultureInfo.InvariantCulture) + " " + reason + "\r\n" +
                "Connection: close\r\n" + extraHeaders +
                "Content-Type: text/plain; charset=utf-8\r\n" +
                "Content-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n");
            stream.Write(body, 0, body.Length);
        }

        private static void WriteAscii(Stream stream, string value)
        {
            var bytes = Encoding.ASCII.GetBytes(value);
            stream.Write(bytes, 0, bytes.Length);
        }

        public void Dispose()
        {
            Stop();
            _libraryLock.Dispose();
            GC.SuppressFinalize(this);
        }

        private sealed class HttpRequest
        {
            public HttpRequest(string method, string target, Dictionary<string, string> headers)
            {
                Method = method;
                Target = target;
                Headers = headers;
            }

            public string Method { get; }
            public string Target { get; }
            public Dictionary<string, string> Headers { get; }
        }
    }
}
