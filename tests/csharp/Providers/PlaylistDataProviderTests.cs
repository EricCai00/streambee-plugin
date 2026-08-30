using System;
using AwesomeAssertions;
using MusicBeePlugin;
using MusicBeePlugin.Providers;
using Xunit;

namespace MusicBeeRemote.Core.Tests.Providers
{
    public sealed class PlaylistDataProviderTests
    {
        [Fact]
        public void GetAllPlaylistTrackPaths_IncludesFilesOutsideLibrary()
        {
            var playlistIndex = 0;
            var playlists = new[] { "playlist://one", "playlist://two" };
            var api = new Plugin.MusicBeeApiInterface
            {
                Playlist_QueryPlaylists = () =>
                {
                    playlistIndex = 0;
                    return true;
                },
                Playlist_QueryGetNextPlaylist = () =>
                    playlistIndex < playlists.Length ? playlists[playlistIndex++] : string.Empty,
                Playlist_QueryFilesEx = (string url, out string[] files) =>
                {
                    files = url == playlists[0]
                        ? new[] { @"D:\Music\library.flac", @"D:\Downloads\outside.flac" }
                        : new[] { @"D:\Other\second.flac" };
                    return true;
                }
            };

            var paths = new PlaylistDataProvider(api).GetAllPlaylistTrackPaths();

            paths.Should().ContainInOrder(
                @"D:\Music\library.flac",
                @"D:\Downloads\outside.flac",
                @"D:\Other\second.flac");
        }
    }
}
