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
    ///     playback. Only paths present in MusicBee's current library snapshot
    ///     are served. One byte range is supported so Media3 can seek efficiently.
    /// </summary>
    internal sealed class AudioStreamServer : IDisposable
    {
        private const int MaxHeaderBytes = 32 * 1024;
        private const int CopyBufferBytes = 128 * 1024;
        private readonly ILibraryDataProvider _library;
        private readonly IPluginLogger _logger;
        private readonly ReaderWriterLockSlim _libraryLock = new ReaderWriterLockSlim();
        private HashSet<string> _libraryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource _cancellation;
        private TcpListener _listener;
        private CoreSettings _settings;
        private Task _acceptLoop;

        public AudioStreamServer(ILibraryDataProvider library, IPluginLogger logger)
        {
            _library = library ?? throw new ArgumentNullException(nameof(library));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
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
                foreach (var path in _library.GetAllTrackPaths() ?? new List<string>())
                {
                    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                        continue;

                    try
                    {
                        paths.Add(Path.GetFullPath(path));
                    }
                    catch (Exception)
                    {
                        // A malformed library entry must not prevent streaming
                        // the rest of the library.
                    }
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

                _logger.Info("Audio streaming library snapshot contains {0} local tracks", paths.Count);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to refresh audio streaming library snapshot");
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

                        const string audioPrefix = "/audio/";
                        const string lyricsPrefix = "/lyrics/";
                        const string coverPrefix = "/cover/";
                        const string favoritePrefix = "/favorite/";
                        var requestPath = request.Target.Split('?')[0];
                        var isAudio = requestPath.StartsWith(audioPrefix, StringComparison.Ordinal);
                        var isLyrics = requestPath.StartsWith(lyricsPrefix, StringComparison.Ordinal);
                        var isCover = requestPath.StartsWith(coverPrefix, StringComparison.Ordinal);
                        var isFavorite = requestPath.StartsWith(favoritePrefix, StringComparison.Ordinal);
                        if (!isAudio && !isLyrics && !isCover && !isFavorite)
                        {
                            WriteError(stream, 404, "Not Found");
                            return;
                        }

                        var isRead = string.Equals(request.Method, "GET", StringComparison.Ordinal) ||
                                     string.Equals(request.Method, "HEAD", StringComparison.Ordinal);
                        var isFavoriteWrite = isFavorite &&
                                              string.Equals(request.Method, "PUT", StringComparison.Ordinal);
                        if (!isRead && !isFavoriteWrite)
                        {
                            WriteError(stream, 405, "Method Not Allowed", "Allow: GET, HEAD, PUT\r\n");
                            return;
                        }

                        var prefix = isAudio ? audioPrefix : isLyrics ? lyricsPrefix :
                            isCover ? coverPrefix : favoritePrefix;
                        var encoded = requestPath.Substring(prefix.Length);
                        var path = DecodePath(encoded);
                        if (path == null || !IsLibraryPath(path))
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
                        else
                            ServeFavorite(stream, request, path);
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
                var start = 0L;
                var end = file.Length - 1;
                var partial = false;

                if (request.Headers.TryGetValue("range", out var rangeHeader))
                {
                    if (!TryParseRange(rangeHeader, file.Length, out start, out end))
                    {
                        WriteError(output, 416, "Range Not Satisfiable",
                            "Content-Range: bytes */" + file.Length.ToString(CultureInfo.InvariantCulture) + "\r\n");
                        return;
                    }

                    partial = true;
                }

                var length = end - start + 1;
                var headers = new StringBuilder()
                    .Append("HTTP/1.1 ").Append(partial ? "206 Partial Content" : "200 OK").Append("\r\n")
                    .Append("Connection: close\r\n")
                    .Append("Accept-Ranges: bytes\r\n")
                    .Append("Content-Type: ").Append(ContentType(path)).Append("\r\n")
                    .Append("Content-Length: ").Append(length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                if (partial)
                {
                    headers.Append("Content-Range: bytes ")
                        .Append(start.ToString(CultureInfo.InvariantCulture)).Append('-')
                        .Append(end.ToString(CultureInfo.InvariantCulture)).Append('/')
                        .Append(file.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                }

                headers.Append("\r\n");
                WriteAscii(output, headers.ToString());
                if (string.Equals(request.Method, "HEAD", StringComparison.Ordinal))
                    return;

                file.Position = start;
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

        private void ServeLyrics(Stream output, HttpRequest request, string path)
        {
            var lyrics = _library.GetLyricsForTrack(path) ?? string.Empty;
            if (lyrics.Length == 0)
            {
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

        private void ServeArtwork(Stream output, HttpRequest request, string path)
        {
            var body = _library.GetArtworkDataForTrack(path) ?? Array.Empty<byte>();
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
            if (string.Equals(request.Method, "PUT", StringComparison.Ordinal))
            {
                if (!TryGetBooleanQueryValue(request.Target, "loved", out var loved))
                {
                    WriteError(output, 400, "Bad Request");
                    return;
                }

                if (!_library.SetTrackLoved(path, loved))
                {
                    WriteError(output, 500, "Internal Server Error");
                    return;
                }
            }

            var body = Encoding.ASCII.GetBytes(_library.IsTrackLoved(path) ? "loved" : "normal");
            WriteAscii(output,
                "HTTP/1.1 200 OK\r\n" +
                "Connection: close\r\n" +
                "Cache-Control: no-store\r\n" +
                "Content-Type: text/plain; charset=us-ascii\r\n" +
                "Content-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n");
            if (!string.Equals(request.Method, "HEAD", StringComparison.Ordinal))
                output.Write(body, 0, body.Length);
        }

        private static bool TryGetBooleanQueryValue(string target, string name, out bool value)
        {
            value = false;
            var queryStart = target.IndexOf('?');
            if (queryStart < 0 || queryStart == target.Length - 1)
                return false;

            foreach (var item in target.Substring(queryStart + 1).Split('&'))
            {
                var parts = item.Split(new[] { '=' }, 2);
                if (parts.Length == 2 && string.Equals(parts[0], name, StringComparison.OrdinalIgnoreCase))
                    return bool.TryParse(parts[1], out value);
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

            var lines = Encoding.ASCII.GetString(bytes.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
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
