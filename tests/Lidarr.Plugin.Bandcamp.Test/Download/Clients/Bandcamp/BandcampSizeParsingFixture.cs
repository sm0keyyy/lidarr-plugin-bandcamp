using System.Text.Json;
using NzbDrone.Core.Download.Clients.Bandcamp;
using Xunit;

namespace Lidarr.Plugin.Bandcamp.Test.Download.Clients.Bandcamp
{
    public class BandcampSizeParsingFixture
    {
        private const long MiB = 1024L * 1024;

        [Theory]
        [InlineData("\"1.9GB\"", (long)(1.9 * 1024 * 1024 * 1024))]
        [InlineData("\"1.9 gb\"", (long)(1.9 * 1024 * 1024 * 1024))]
        [InlineData("\"850MB\"", 850 * MiB)]
        [InlineData("\"850.5 MB\"", (long)(850.5 * 1024 * 1024))]
        [InlineData("\"512 KB\"", 512L * 1024)]
        [InlineData("\"1.2TB\"", (long)(1.2 * 1024 * 1024 * 1024 * 1024))]
        [InlineData("\"42\"", 42 * MiB)]
        [InlineData("42", 42 * MiB)]
        [InlineData("12.5", (long)(12.5 * 1024 * 1024))]
        [InlineData("\"about a gig\"", 0L)]
        [InlineData("\"\"", 0L)]
        [InlineData("null", 0L)]
        public void ParseSizeBytes_ShouldReadEveryUnit(string json, long expected)
        {
            using var doc = JsonDocument.Parse(json);

            Assert.Equal(expected, BandcampApiClient.ParseSizeBytes(doc.RootElement));
        }
    }
}
