using System;
using System.Reflection;
using AwesomeAssertions;
using MusicBeePlugin;
using Xunit;

namespace MusicBeeRemote.Core.Tests
{
    public sealed class PluginVersionTests
    {
        [Fact]
        public void ProductVersion_UsesInformationalVersionWithoutBuildMetadata()
        {
            var method = typeof(Plugin).GetMethod(
                "ProductVersion",
                BindingFlags.NonPublic | BindingFlags.Static);
            method.Should().NotBeNull();

            var informational = typeof(Plugin).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                .InformationalVersion;
            var plus = informational.IndexOf('+');
            var expected = plus >= 0 ? informational.Substring(0, plus) : informational;

            var actual = method.Invoke(null, new object[] { new Version(9, 8, 7, 6) });

            actual.Should().Be(expected);
        }
    }
}
