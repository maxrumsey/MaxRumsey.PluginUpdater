using System.IO;
using System.Text;
using MaxRumsey.PluginUpdater.Integrity;
using Xunit;

namespace MaxRumsey.PluginUpdater.Tests
{
    public class ManifestTests
    {
        [Fact]
        public void Build_serialise_parse_round_trips()
        {
            using var tmp = new TempDir();
            File.WriteAllText(Path.Combine(tmp.Path, "a.dll"), "a");
            Directory.CreateDirectory(Path.Combine(tmp.Path, "sub"));
            File.WriteAllText(Path.Combine(tmp.Path, "sub", "b.txt"), "b");
            File.WriteAllText(Path.Combine(tmp.Path, Manifest.FileName), "ignored");

            var built = Manifest.Build(tmp.Path, "GUI", 7);
            var parsed = Manifest.Parse(built.ToJsonBytes());

            Assert.Equal("GUI", parsed.Name);
            Assert.Equal(7, parsed.Version);
            Assert.Equal(2, parsed.Files.Count);
            Assert.Equal(built.Files["sub/b.txt"], parsed.Files["SUB/B.TXT"]); // case-insensitive lookup
        }

        [Theory]
        [InlineData("../x.dll")]
        [InlineData("a/../../x.dll")]
        [InlineData("/abs.dll")]
        [InlineData("C:/abs.dll")]
        [InlineData("a\\b.dll")]
        [InlineData("a//b.dll")]
        [InlineData("x.dll.")]
        [InlineData("x.dll ")]
        [InlineData("./x.dll")]
        public void Unsafe_paths_are_rejected(string path) =>
            Assert.False(Manifest.IsSafeRelativePath(path, out _));

        [Theory]
        [InlineData("GUI.dll")]
        [InlineData("x64/libSkiaSharp.dll")]
        [InlineData("assets/My File.png")]
        public void Normal_paths_are_accepted(string path) =>
            Assert.True(Manifest.IsSafeRelativePath(path, out _));

        [Fact]
        public void Case_insensitive_duplicate_keys_are_rejected()
        {
            var h = new string('a', 64);
            var json = Encoding.UTF8.GetBytes("{\"name\":\"GUI\",\"version\":1,\"files\":{\"a.dll\":\"" + h + "\",\"A.DLL\":\"" + h + "\"}}");
            Assert.Equal(IntegrityFailure.MalformedManifest, Assert.Throws<IntegrityException>(() => Manifest.Parse(json)).Failure);
        }

        [Fact]
        public void Uppercase_or_short_hashes_are_rejected()
        {
            var json = Encoding.UTF8.GetBytes("{\"name\":\"GUI\",\"version\":1,\"files\":{\"a.dll\":\"" + new string('A', 64) + "\"}}");
            Assert.Throws<IntegrityException>(() => Manifest.Parse(json));
        }

        [Fact]
        public void Malformed_json_is_rejected() =>
            Assert.Equal(IntegrityFailure.MalformedManifest,
                Assert.Throws<IntegrityException>(() => Manifest.Parse(Encoding.UTF8.GetBytes("{not json"))).Failure);
    }
}
