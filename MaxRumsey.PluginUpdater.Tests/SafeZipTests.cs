using System.IO;
using System.IO.Compression;
using System.Text;
using MaxRumsey.PluginUpdater.IO;
using Xunit;

namespace MaxRumsey.PluginUpdater.Tests
{
    public class SafeZipTests
    {
        internal static string MakeZip(string path, params (string Name, string Content)[] entries)
        {
            using var fs = new FileStream(path, FileMode.Create);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
            foreach (var (name, content) in entries)
            {
                var e = zip.CreateEntry(name);
                using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
                w.Write(content);
            }
            return path;
        }

        [Fact]
        public void Extracts_nested_files_and_backslash_names()
        {
            using var tmp = new TempDir();
            var zip = MakeZip(Path.Combine(tmp.Path, "a.zip"), ("GUI.dll", "x"), ("assets/icon.dat", "y"), ("x64\\native.dll", "z"));
            var dest = Path.Combine(tmp.Path, "out");

            SafeZip.Extract(zip, dest, maxTotalBytes: 1000);

            Assert.Equal("x", File.ReadAllText(Path.Combine(dest, "GUI.dll")));
            Assert.Equal("y", File.ReadAllText(Path.Combine(dest, "assets", "icon.dat")));
            Assert.Equal("z", File.ReadAllText(Path.Combine(dest, "x64", "native.dll")));
        }

        [Theory]
        [InlineData("../evil.dll")]
        [InlineData("a/../../evil.dll")]
        [InlineData("..\\evil.dll")]
        [InlineData("/abs.dll")]
        [InlineData("C:/Windows/evil.dll")]
        [InlineData("file.dll:stream")]
        public void Zip_slip_entries_are_rejected_and_nothing_escapes(string name)
        {
            using var tmp = new TempDir();
            var zip = MakeZip(Path.Combine(tmp.Path, "a.zip"), (name, "evil"));
            var dest = Path.Combine(tmp.Path, "deep", "out");

            Assert.Throws<InvalidDataException>(() => SafeZip.Extract(zip, dest, 1000));
            Assert.False(File.Exists(Path.Combine(tmp.Path, "deep", "evil.dll")));
            Assert.False(File.Exists(Path.Combine(tmp.Path, "evil.dll")));
        }

        [Fact]
        public void Oversize_content_is_rejected()
        {
            using var tmp = new TempDir();
            var zip = MakeZip(Path.Combine(tmp.Path, "a.zip"), ("a.dll", new string('a', 600)), ("b.dll", new string('b', 600)));
            Assert.Throws<InvalidDataException>(() => SafeZip.Extract(zip, Path.Combine(tmp.Path, "out"), maxTotalBytes: 1000));
        }

        [Fact]
        public void Too_many_entries_are_rejected()
        {
            using var tmp = new TempDir();
            var zip = MakeZip(Path.Combine(tmp.Path, "a.zip"), ("a", "1"), ("b", "2"), ("c", "3"));
            Assert.Throws<InvalidDataException>(() => SafeZip.Extract(zip, Path.Combine(tmp.Path, "out"), 1000, maxEntries: 2));
        }

        [Fact]
        public void Case_insensitive_duplicate_entries_are_rejected()
        {
            using var tmp = new TempDir();
            var zip = MakeZip(Path.Combine(tmp.Path, "a.zip"), ("GUI.dll", "good"), ("gui.DLL", "evil"));
            Assert.Throws<InvalidDataException>(() => SafeZip.Extract(zip, Path.Combine(tmp.Path, "out"), 1000));
        }
    }
}
