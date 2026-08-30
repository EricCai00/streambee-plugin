using System;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using MusicBeePlugin;
using MusicBeePlugin.Providers;
using Xunit;

namespace MusicBeeRemote.Core.Tests.Providers
{
    public sealed class LibraryDataProviderGenreTests
    {
        [Fact]
        public void BrowseGenres_ReturnsMusicBeeGenreCategory()
        {
            var storagePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(storagePath);
            File.WriteAllText(
                Path.Combine(storagePath, "GenreMapping.xml"),
                "<Genres><Genre Name=\"Alternative Rock\" Category=\"Rock &amp; Pop\" /></Genres>");

            string requestedKeys = null;
            string requestedValues = null;
            var api = new Plugin.MusicBeeApiInterface
            {
                Setting_GetPersistentStoragePath = () => storagePath,
                Library_QueryLookupTable = (keys, values, _) =>
                {
                    if (keys != null)
                    {
                        requestedKeys = keys;
                        requestedValues = values;
                    }
                    return true;
                },
                Library_QueryGetLookupTableValue = _ =>
                    "Alternative Rock\0" +
                    "42\0\0"
            };

            try
            {
                var genres = new LibraryDataProvider(api).BrowseGenres().ToList();

                requestedKeys.Should().Be("genre");
                requestedValues.Should().Be("count");
                genres.Should().ContainSingle();
                genres[0].genre.Should().Be("Alternative Rock");
                genres[0].category.Should().Be("Rock & Pop");
                genres[0].count.Should().Be(42);
            }
            finally
            {
                Directory.Delete(storagePath, true);
            }
        }

        [Fact]
        public void BrowseGenres_MissingCategoryFallsBackToEmptyString()
        {
            var api = new Plugin.MusicBeeApiInterface
            {
                Setting_GetPersistentStoragePath = () => Path.Combine(
                    Path.GetTempPath(), Guid.NewGuid().ToString("N")),
                Library_QueryLookupTable = (_, __, ___) => true,
                Library_QueryGetLookupTableValue = _ => "Jazz\0" + "7\0\0"
            };

            var genre = new LibraryDataProvider(api).BrowseGenres().Single();

            genre.category.Should().BeEmpty();
        }
    }
}
