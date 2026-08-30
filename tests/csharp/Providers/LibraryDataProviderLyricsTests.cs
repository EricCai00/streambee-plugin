using System.Collections.Generic;
using AwesomeAssertions;
using MusicBeePlugin;
using MusicBeePlugin.Providers;
using Xunit;

namespace MusicBeeRemote.Core.Tests.Providers
{
    public sealed class LibraryDataProviderLyricsTests
    {
        [Fact]
        public void GetLyricsForTrack_PrefersSynchronizedLyrics()
        {
            var requestedTypes = new List<Plugin.LyricsType>();
            var api = new Plugin.MusicBeeApiInterface
            {
                Library_GetLyrics = (_, type) =>
                {
                    requestedTypes.Add(type);
                    return type == Plugin.LyricsType.Synchronised ? "[00:01.00]Line" : "Line";
                }
            };

            var lyrics = new LibraryDataProvider(api).GetLyricsForTrack(@"D:\Music\song.flac");

            lyrics.Should().Be("[00:01.00]Line");
            requestedTypes.Should().ContainSingle().Which.Should().Be(Plugin.LyricsType.Synchronised);
        }

        [Fact]
        public void GetLyricsForTrack_FallsBackToUnsynchronizedLyrics()
        {
            var requestedTypes = new List<Plugin.LyricsType>();
            var api = new Plugin.MusicBeeApiInterface
            {
                Library_GetLyrics = (_, type) =>
                {
                    requestedTypes.Add(type);
                    return type == Plugin.LyricsType.UnSynchronised ? "Plain line" : string.Empty;
                }
            };

            var lyrics = new LibraryDataProvider(api).GetLyricsForTrack(@"D:\Music\song.flac");

            lyrics.Should().Be("Plain line");
            requestedTypes.Should().ContainInOrder(
                Plugin.LyricsType.Synchronised,
                Plugin.LyricsType.UnSynchronised);
        }

        [Fact]
        public void GetLyricsForTrack_FallsBackToProviderOrCachedLyrics()
        {
            var requestedTypes = new List<Plugin.LyricsType>();
            var api = new Plugin.MusicBeeApiInterface
            {
                Library_GetLyrics = (_, type) =>
                {
                    requestedTypes.Add(type);
                    return type == Plugin.LyricsType.NotSpecified
                        ? "[00:02.00]Provider line"
                        : string.Empty;
                }
            };

            var lyrics = new LibraryDataProvider(api).GetLyricsForTrack(@"D:\Music\song.flac");

            lyrics.Should().Be("[00:02.00]Provider line");
            requestedTypes.Should().ContainInOrder(
                Plugin.LyricsType.Synchronised,
                Plugin.LyricsType.UnSynchronised,
                Plugin.LyricsType.NotSpecified);
        }
    }
}
