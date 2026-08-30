using System;
using System.IO;
using AwesomeAssertions;
using MusicBeePlugin.Providers;
using Xunit;

namespace MusicBeeRemote.Core.Tests.Providers
{
    public sealed class MusicBeeLyricsPluginProviderTests
    {
        [Fact]
        public void ReadEnabledPluginPaths_ReturnsOnlyEnabledExistingDlls()
        {
            var root = Path.Combine(Path.GetTempPath(), "mbrc-lyrics-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var enabled = Path.Combine(root, "Enabled & Provider.dll");
                var disabled = Path.Combine(root, "Disabled.dll");
                File.WriteAllBytes(enabled, Array.Empty<byte>());
                File.WriteAllBytes(disabled, Array.Empty<byte>());
                File.WriteAllText(
                    Path.Combine(root, "MusicBee3Settings.ini"),
                    "<ApplicationSettings>" +
                    "<State><Id>" + enabled.Replace("&", "&amp;") + "</Id><Enabled>true</Enabled></State>" +
                    "<State><Id>" + disabled + "</Id><Enabled>false</Enabled></State>" +
                    "<State><Id>" + Path.Combine(root, "Missing.dll") +
                    "</Id><Enabled>true</Enabled></State>" +
                    "</ApplicationSettings>");

                var paths = MusicBeeLyricsPluginProvider.ReadEnabledPluginPaths(root);

                paths.Should().ContainSingle().Which.Should().Be(enabled);
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        [Theory]
        [InlineData("mb_NeteaseLyrics", true)]
        [InlineData("MB_NETEASELYRICS", true)]
        [InlineData("mb_LyricsReloaded", false)]
        [InlineData("unknown_lyrics_plugin", false)]
        [InlineData(null, false)]
        public void SupportsDirectInvocation_AllowsOnlyVerifiedReentrantPlugins(
            string assemblyName,
            bool expected)
        {
            MusicBeeLyricsPluginProvider.SupportsDirectInvocation(assemblyName)
                .Should()
                .Be(expected);
        }
    }
}
