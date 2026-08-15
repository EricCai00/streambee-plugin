using System;
using System.Net;
using System.Text;
using AwesomeAssertions;
using MusicBeePlugin.Settings;
using MusicBeePlugin.Streaming;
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
    }
}
