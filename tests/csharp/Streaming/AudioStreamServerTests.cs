using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using MusicBeePlugin;
using MusicBeePlugin.Logging;
using MusicBeePlugin.Providers;
using MusicBeePlugin.Settings;
using MusicBeePlugin.Streaming;
using NSubstitute;
using Xunit;

namespace MusicBeeRemote.Core.Tests.Streaming
{
    public sealed class AudioStreamServerTests
    {
        [Theory]
        [InlineData("bytes=0-9", 100, 0, 9)]
        [InlineData("bytes=50-", 100, 50, 99)]
        [InlineData("bytes=-20", 100, 80, 99)]
        [InlineData("bytes=95-200", 100, 95, 99)]
        public void TryParseRange_ValidSingleRange_ReturnsBounds(
            string header, long length, long expectedStart, long expectedEnd)
        {
            AudioStreamServer.TryParseRange(header, length, out var start, out var end)
                .Should().BeTrue();
            start.Should().Be(expectedStart);
            end.Should().Be(expectedEnd);
        }

        [Theory]
        [InlineData("bytes=100-", 100)]
        [InlineData("bytes=20-10", 100)]
        [InlineData("bytes=0-1,4-5", 100)]
        [InlineData("items=0-10", 100)]
        public void TryParseRange_InvalidRange_IsRejected(string header, long length)
        {
            AudioStreamServer.TryParseRange(header, length, out _, out _).Should().BeFalse();
        }

        [Fact]
        public void DecodePath_UrlSafeBase64_RoundTripsUnicodeWindowsPath()
        {
            const string path = @"D:\音乐\Artist\song.flac";
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(path))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');

            AudioStreamServer.DecodePath(encoded).Should().Be(path);
        }

        [Fact]
        public void DetectPlayableOffset_Id3WrappedMp4_SkipsTagAndCorrectsContentType()
        {
            var data = new byte[42];
            data[0] = (byte)'I';
            data[1] = (byte)'D';
            data[2] = (byte)'3';
            data[3] = 4;
            data[9] = 4;
            data[14] = 0;
            data[15] = 0;
            data[16] = 0;
            data[17] = 28;
            data[18] = (byte)'f';
            data[19] = (byte)'t';
            data[20] = (byte)'y';
            data[21] = (byte)'p';

            using (var stream = new MemoryStream(data))
            {
                AudioStreamServer.DetectPlayableOffset(stream, "track.mp3", out var contentType)
                    .Should().Be(14);
                contentType.Should().Be("audio/mp4");
                stream.Position.Should().Be(0);
            }
        }

        [Fact]
        public void DetectPlayableOffset_RegularId3Mp3_KeepsOriginalStream()
        {
            var data = new byte[32];
            data[0] = (byte)'I';
            data[1] = (byte)'D';
            data[2] = (byte)'3';
            data[3] = 3;
            data[9] = 4;
            data[14] = 0xff;
            data[15] = 0xfb;

            using (var stream = new MemoryStream(data))
            {
                AudioStreamServer.DetectPlayableOffset(stream, "track.mp3", out var contentType)
                    .Should().Be(0);
                contentType.Should().Be("audio/mpeg");
            }
        }

        [Fact]
        public void IsClientAllowed_SpecificMode_UsesConfiguredAddress()
        {
            var settings = new CoreSettings
            {
                filter_mode = "specific",
                allowed_addresses = new System.Collections.Generic.List<string> { "192.168.1.20" }
            };

            AudioStreamServer.IsClientAllowed(IPAddress.Parse("192.168.1.20"), settings)
                .Should().BeTrue();
            AudioStreamServer.IsClientAllowed(IPAddress.Parse("192.168.1.21"), settings)
                .Should().BeFalse();
        }

        [Fact]
        public void RatingRequests_ReadAndCommitOnlyTheStreamedTrack()
        {
            var streamedPath = Path.GetTempFileName();
            var stoppedPath = Path.GetTempFileName();
            var previousCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                var ratings = new Dictionary<string, string>
                {
                    [streamedPath] = "2,5",
                    [stoppedPath] = "1"
                };
                var commits = new List<string>();
                var provider = new TrackDataProvider(new Plugin.MusicBeeApiInterface
                {
                    NowPlaying_GetFileUrl = () => stoppedPath,
                    Library_GetFileTag = (path, field) => field == Plugin.MetaDataType.Rating ? ratings[path] : null,
                    Library_SetFileTag = (path, field, value) =>
                    {
                        if (field != Plugin.MetaDataType.Rating)
                            return false;
                        ratings[path] = value;
                        return true;
                    },
                    Library_CommitTagsToFile = path =>
                    {
                        commits.Add(path);
                        return true;
                    }
                });
                var library = Substitute.For<ILibraryDataProvider>();
                library.GetAllTrackPaths().Returns(new List<string> { streamedPath, stoppedPath });
                var portProbe = new TcpListener(IPAddress.Loopback, 0);
                portProbe.Start();
                var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
                portProbe.Stop();

                using (var server = CreateServer(library, provider))
                {
                    server.Start(port, new CoreSettings());

                    SendRatingRequest(port, "GET", streamedPath).Should().Contain("200 OK").And.EndWith("\r\n\r\n2.5");
                    SendRatingRequest(port, "PUT", streamedPath, "?value=4.5")
                        .Should().Contain("200 OK").And.EndWith("\r\n\r\n4.5");
                    ratings[streamedPath].Should().Be("4,5");
                    SendRatingRequest(port, "PUT", streamedPath).Should().Contain("400 Bad Request");
                    SendRatingRequest(port, "PUT", streamedPath, "?value=6").Should().Contain("400 Bad Request");
                    SendRatingRequest(port, "PUT", streamedPath, "?value=0")
                        .Should().Contain("200 OK").And.EndWith("\r\n\r\n0");
                    SendRatingRequest(port, "PUT", streamedPath, "?value=")
                        .Should().Contain("200 OK").And.EndWith("\r\n\r\n");
                    SendRatingRequest(port, "GET", streamedPath).Should().Contain("200 OK").And.EndWith("\r\n\r\n");
                    SendRatingRequest(port, "GET", stoppedPath).Should().Contain("200 OK").And.EndWith("\r\n\r\n1");
                }

                commits.Should().Equal(streamedPath, streamedPath, streamedPath);
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
                File.Delete(streamedPath);
                File.Delete(stoppedPath);
            }
        }

        private static string SendRatingRequest(int port, string method, string path, string query = "")
        {
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(path))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var request = Encoding.ASCII.GetBytes(
                $"{method} /rating/{encoded}{query} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
            using (var client = new TcpClient { ReceiveTimeout = 5000 })
            {
                client.Connect(IPAddress.Loopback, port);
                using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, Encoding.ASCII))
                {
                    stream.Write(request, 0, request.Length);
                    return reader.ReadToEnd();
                }
            }
        }

        [Fact]
        public void ResolveLyrics_CurrentTrack_UsesMusicBeeProviderLyrics()
        {
            const string path = @"D:\Music\song.flac";
            var library = Substitute.For<ILibraryDataProvider>();
            var track = Substitute.For<ITrackDataProvider>();
            library.GetLyricsForTrack(path).Returns(string.Empty);
            track.GetNowPlayingFileUrl().Returns(path.ToLowerInvariant());
            track.GetNowPlayingLyrics().Returns("[00:01.00]Downloaded line");

            using (var server = CreateServer(library, track))
            {
                server.ResolveLyrics(path, out var pending)
                    .Should().Be("[00:01.00]Downloaded line");
                pending.Should().BeFalse();
            }
        }

        [Fact]
        public void ResolveLyrics_CurrentTrackDownloadPending_AsksClientToRetry()
        {
            const string path = @"D:\Music\song.flac";
            var library = Substitute.For<ILibraryDataProvider>();
            var track = Substitute.For<ITrackDataProvider>();
            library.GetLyricsForTrack(path).Returns(string.Empty);
            track.GetNowPlayingFileUrl().Returns(path);
            track.GetNowPlayingLyrics().Returns(string.Empty);

            using (var server = CreateServer(library, track))
            {
                server.ResolveLyrics(path, out var pending).Should().BeEmpty();
                pending.Should().BeTrue();
            }
        }

        [Fact]
        public void ResolveLyrics_AppOnlyTrack_UsesLyricsPluginWithoutChangingNowPlaying()
        {
            const string path = @"D:\Music\app-song.flac";
            var library = Substitute.For<ILibraryDataProvider>();
            var track = Substitute.For<ITrackDataProvider>();
            var lyricsPlugins = Substitute.For<ILyricsPluginProvider>();
            library.GetLyricsForTrack(path).Returns(string.Empty);
            track.GetNowPlayingFileUrl().Returns(@"D:\Music\computer-song.flac");
            lyricsPlugins.GetLyricsForTrack(path).Returns(
                new LyricsPluginLookup("[00:01.00]App song line", false));

            using (var server = CreateServer(library, track, lyricsPlugins))
            {
                server.ResolveLyrics(path, out var pending)
                    .Should().Be("[00:01.00]App song line");
                pending.Should().BeFalse();
            }

            track.DidNotReceive().GetNowPlayingLyrics();
        }

        [Fact]
        public void ResolveLyrics_AppOnlyTrackLookupPending_AsksClientToRetry()
        {
            const string path = @"D:\Music\app-song.flac";
            var library = Substitute.For<ILibraryDataProvider>();
            var track = Substitute.For<ITrackDataProvider>();
            var lyricsPlugins = Substitute.For<ILyricsPluginProvider>();
            library.GetLyricsForTrack(path).Returns(string.Empty);
            track.GetNowPlayingFileUrl().Returns(@"D:\Music\computer-song.flac");
            lyricsPlugins.GetLyricsForTrack(path).Returns(LyricsPluginLookup.Pending);

            using (var server = CreateServer(library, track, lyricsPlugins))
            {
                server.ResolveLyrics(path, out var pending).Should().BeEmpty();
                pending.Should().BeTrue();
            }

            track.DidNotReceive().GetNowPlayingLyrics();
        }

        private static AudioStreamServer CreateServer(
            ILibraryDataProvider library,
            ITrackDataProvider track,
            ILyricsPluginProvider lyricsPlugins = null)
        {
            return new AudioStreamServer(
                library,
                Substitute.For<IPlaylistDataProvider>(),
                track,
                Substitute.For<IPlayerDataProvider>(),
                Substitute.For<IPluginLogger>(),
                lyricsPlugins);
        }
    }
}
