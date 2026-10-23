using System;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using MusicBeePlugin;
using MusicBeePlugin.Models;
using MusicBeePlugin.Providers;
using Xunit;

namespace MusicBeeRemote.Core.Tests.Providers
{
    public sealed class LibraryDataProviderMediaTests
    {
        [Theory]
        [InlineData("D-A-D")]
        [InlineData("")]
        [InlineData(null)]
        public void BrowseAndBatchTracks_ReadSortAlbumArtistWithoutReplacingMetadata(string sortName)
        {
            var next = true;
            var api = new Plugin.MusicBeeApiInterface
            {
                Library_QueryFiles = query => true,
                Library_QueryGetNextFile = () => { if (!next) return null; next = false; return "path"; },
                Library_GetFileTags = (string path, Plugin.MetaDataType[] fields, out string[] tags) =>
                {
                    fields.Last().Should().Be(Plugin.MetaDataType.SortAlbumArtist);
                    tags = new[] { "Singer", "Title", "Album", "D.A.D", "Rock", "1", "1", "2026", "English", "L", sortName };
                    return true;
                }
            };
            var provider = new LibraryDataProvider(api);
            var results = provider.BrowseTracks().Concat(provider.GetTracksForPaths(new[] { "path" })).ToList();
            results.Should().HaveCount(2);
            foreach (var track in results)
            {
                track.sort_album_artist.Should().Be(sortName ?? string.Empty);
                track.album_artist.Should().Be("D.A.D");
                track.artist.Should().Be("Singer");
                track.album.Should().Be("Album");
                track.language.Should().Be("English");
                track.loved.Should().BeTrue();
            }
        }

        [Fact]
        public void GetTracksForPaths_MapsMusicBeeLanguageAndLoveStatus()
        {
            Plugin.MetaDataType[] requestedFields = null;
            var api = new Plugin.MusicBeeApiInterface
            {
                Library_GetFileTags = (string pathValue, Plugin.MetaDataType[] fields, out string[] tags) =>
                {
                    requestedFields = fields;
                    tags = new[]
                    {
                        "Artist", "Title", "Album", "Album Artist", "Rock",
                        "1", "1", "2026", "English", "Llfm"
                    };
                    return true;
                }
            };

            var track = new LibraryDataProvider(api).GetTracksForPaths(new[] { @"D:\Music\song.flac" })
                .Single();

            requestedFields.Should().Contain(Plugin.MetaDataType.RatingLove);
            requestedFields.Should().Contain(Plugin.MetaDataType.Language);
            track.language.Should().Be("English");
            track.loved.Should().BeTrue();
        }

        [Fact]
        public void GetAlbumTracks_MapsGenreYearLanguageAndLoveStatus()
        {
            var nextFile = true;
            var api = new Plugin.MusicBeeApiInterface
            {
                Library_QueryFiles = query => true,
                Library_QueryGetNextFile = () =>
                {
                    if (!nextFile)
                        return null;
                    nextFile = false;
                    return @"D:\Music\album-song.flac";
                },
                Library_GetFileTags = (string pathValue, Plugin.MetaDataType[] fields, out string[] tags) =>
                {
                    tags = new[]
                    {
                        "Artist", "Title", "Album Artist", "2", "1", "Trip-Hop", "1998",
                        "English", "L"
                    };
                    return true;
                }
            };

            var track = new LibraryDataProvider(api).GetAlbumTracks("Album", SearchSource.Library)
                .Single();

            track.genre.Should().Be("Trip-Hop");
            track.year.Should().Be("1998");
            track.language.Should().Be("English");
            track.loved.Should().BeTrue();
        }

        [Fact]
        public void SetTrackLoved_UsesMusicBeeLoveValuesAndCommitsExactPath()
        {
            Plugin.MetaDataType capturedField = default;
            string capturedValue = null;
            string committedPath = null;
            var api = new Plugin.MusicBeeApiInterface
            {
                Library_SetFileTag = (path, field, value) =>
                {
                    capturedField = field;
                    capturedValue = value;
                    return true;
                },
                Library_CommitTagsToFile = path =>
                {
                    committedPath = path;
                    return true;
                }
            };

            var provider = new LibraryDataProvider(api);
            provider.SetTrackLoved(@"D:\Music\phone-track.flac", true).Should().BeTrue();

            capturedField.Should().Be(Plugin.MetaDataType.RatingLove);
            capturedValue.Should().Be("L");
            committedPath.Should().Be(@"D:\Music\phone-track.flac");

            provider.SetTrackLoved(@"D:\Music\phone-track.flac", false).Should().BeTrue();
            capturedValue.Should().BeEmpty();
        }

        [Fact]
        public void GetArtistPictureData_PrefersMusicBeeThumbnailFile()
        {
            var path = Path.GetTempFileName();
            var expected = new byte[] { 0xff, 0xd8, 0xff, 0xd9 };
            File.WriteAllBytes(path, expected);
            var api = new Plugin.MusicBeeApiInterface
            {
                ApiRevision = 53,
                Library_GetArtistPictureThumb = artistName => path,
                Library_GetArtistPicture = (artistName, fadingPercent, fadingColor) =>
                    throw new InvalidOperationException()
            };

            try
            {
                new LibraryDataProvider(api).GetArtistPictureData("Björk")
                    .Should().Equal(expected);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void GetArtistPictureData_DecodesLegacyBase64Payload()
        {
            var expected = new byte[] { 0x89, 0x50, 0x4e, 0x47 };
            var api = new Plugin.MusicBeeApiInterface
            {
                ApiRevision = 27,
                Library_GetArtistPicture = (artistName, fadingPercent, fadingColor) =>
                    Convert.ToBase64String(expected)
            };

            new LibraryDataProvider(api).GetArtistPictureData("Massive Attack")
                .Should().Equal(expected);
        }
    }
}
