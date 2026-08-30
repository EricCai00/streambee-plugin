using AwesomeAssertions;
using MusicBeePlugin;
using MusicBeePlugin.Providers;
using Xunit;

namespace MusicBeeRemote.Core.Tests.Providers
{
    public class AppPlaybackReportingTests
    {
        [Theory]
        [InlineData(true, "lastfm-user", false)]
        [InlineData(false, "lastfm-user", true)]
        [InlineData(true, "", true)]
        public void RecordAppPlayback_UpdatesPlayCount_WithExpectedScrobbleFlag(
            bool requestedScrobble,
            string lastFmUserId,
            bool expectedDisableScrobble)
        {
            string receivedPath = null;
            Plugin.PlayStatisticType? receivedCountType = null;
            bool? receivedDisableScrobble = null;
            var api = new Plugin.MusicBeeApiInterface
            {
                Setting_GetLastFmUserId = () => lastFmUserId,
                Player_UpdatePlayStatistics = (path, countType, disableScrobble) =>
                {
                    receivedPath = path;
                    receivedCountType = countType;
                    receivedDisableScrobble = disableScrobble;
                    return true;
                },
            };

            var result = new PlayerDataProvider(api)
                .RecordAppPlayback(@"D:\Music\song.flac", requestedScrobble);

            result.Should().BeTrue();
            receivedPath.Should().Be(@"D:\Music\song.flac");
            receivedCountType.Should().Be(Plugin.PlayStatisticType.IncreasePlayCount);
            receivedDisableScrobble.Should().Be(expectedDisableScrobble);
        }

        [Fact]
        public void RecordAppPlayback_EmptyPath_IsRejected()
        {
            var api = new Plugin.MusicBeeApiInterface();

            new PlayerDataProvider(api).RecordAppPlayback(" ", true).Should().BeFalse();
        }
    }
}
