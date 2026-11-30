using System;
using System.CodeDom.Compiler;
using System.IO;
using System.Linq;
using System.Reflection;
using MaxRumsey.PluginUpdater.Hotswap;
using MaxRumsey.PluginUpdater.Integrity;
using MaxRumsey.PluginUpdater.Interop;
using Microsoft.CSharp;
using Xunit;

namespace MaxRumsey.PluginUpdater.Tests
{
    public sealed class ShadowCopiesTests : IDisposable
    {
        private readonly TempDir _tmp = new();

        public void Dispose() => _tmp.Dispose();

        private string State => Path.Combine(_tmp.Path, "state");

        // The bug this exists for: vatSys loaded GUI.dll from the plugin dir; the swap replaced the file and LoadFile'd the
        // same path, and .NET Framework returned the old assembly from its path cache.
        [Fact]
        public void New_version_at_an_already_loaded_path_loads_from_a_copy()
        {
            var plugin = _tmp.Sub("plugin");
            var installed = Path.Combine(plugin, "ShadowLib.dll");
            var name = "ShadowLib" + Guid.NewGuid().ToString("N").Substring(0, 8);

            Compile(installed, name, "1.0.0.0");
            var old = Assembly.LoadFile(installed);
            Assert.Equal(new Version(1, 0, 0, 0), old.GetName().Version);

            File.Move(installed, installed + ".old");
            Compile(installed, name, "2.0.0.0");
            Assert.Same(old, Assembly.LoadFile(installed)); // the path cache, as seen in vatSys

            var copies = ShadowCopies.Create(State, "Test", new[] { (installed, "ShadowLib.dll", Hashing.Sha256HexFile(installed)) });
            var loaded = PluginBridge.LoadAssemblies(copies).Single();

            Assert.Equal(new Version(2, 0, 0, 0), loaded.GetName().Version);
            Assert.NotSame(old, loaded);
            Assert.Equal(Path.GetFullPath(installed), Updater.GetInstalledLocation(loaded), ignoreCase: true);
            Assert.False(loaded.Location.StartsWith(plugin, StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void Copies_keep_relative_paths_and_map_back()
        {
            var plugin = _tmp.Sub("plugin");
            Directory.CreateDirectory(Path.Combine(plugin, "sub"));
            var file = Path.Combine(plugin, "sub", "a.dll");
            File.WriteAllText(file, "a");

            var copy = ShadowCopies.Create(State, "Test", new[] { (file, "sub/a.dll",Hashing.Sha256HexFile(file)) }).Single();

            Assert.EndsWith(@"\sub\a.dll", copy, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(ShadowCopies.RootFor(State, "Test"), copy, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("a", File.ReadAllText(copy));
            Assert.Equal(Path.GetFullPath(file), ShadowCopies.ToOriginal(copy), ignoreCase: true);
            Assert.Equal(file, ShadowCopies.ToOriginal(file));
        }

        [Fact]
        public void Hash_mismatch_throws_and_leaves_no_copy()
        {
            var plugin = _tmp.Sub("plugin");
            var file = Path.Combine(plugin, "a.dll");
            File.WriteAllText(file, "a");

            Assert.Throws<IntegrityException>(() => ShadowCopies.Create(State, "Test", new[] { (file, "a.dll", new string('0', 64)) }));
            var root = ShadowCopies.RootFor(State, "Test");
            Assert.True(!Directory.Exists(root) || Directory.GetDirectories(root).Length == 0);
        }

        [Fact]
        public void Stale_copies_are_deleted_but_recent_and_in_use_ones_kept()
        {
            var plugin = _tmp.Sub("plugin");
            var file = Path.Combine(plugin, "a.dll");
            File.WriteAllText(file, "a");
            var inUse = Path.GetDirectoryName(ShadowCopies.Create(State, "Test", new[] { (file, "a.dll", Hashing.Sha256HexFile(file)) }).Single())!;

            var root = ShadowCopies.RootFor(State, "Test");
            var stale = Directory.CreateDirectory(Path.Combine(root, "stale")).FullName;
            var recent = Directory.CreateDirectory(Path.Combine(root, "recent")).FullName;
            var longAgo = DateTime.UtcNow.AddDays(-1);
            Directory.SetCreationTimeUtc(stale, longAgo);
            Directory.SetCreationTimeUtc(inUse, longAgo);

            ShadowCopies.DeleteStale(State, "Test");

            Assert.False(Directory.Exists(stale));
            Assert.True(Directory.Exists(recent));
            Assert.True(Directory.Exists(inUse));
        }

        [Fact]
        public void Initialise_with_a_copied_dll_path_uses_the_installed_plugin_directory()
        {
            UpdaterTracker.ResetForTests();
            var plugin = _tmp.Sub("plugin");
            var file = Path.Combine(plugin, "GUI.dll");
            File.WriteAllText(file, "gui");
            var copy = ShadowCopies.Create(State, "Test", new[] { (file, "GUI.dll", Hashing.Sha256HexFile(file)) }).Single();

            var updater = Updater.Initialise(new UpdaterOptions { Plugin = new FakePlugin(), Name = "Test", PluginDllPath = copy, StateDirectory = State });

            Assert.Equal(Path.GetFullPath(plugin), updater.PluginDirectory, ignoreCase: true);
        }

        [Fact]
        public void Installed_location_of_an_ordinary_assembly_is_its_location() =>
            Assert.Equal(typeof(Assert).Assembly.Location, Updater.GetInstalledLocation(typeof(Assert).Assembly));

        private static void Compile(string output, string assemblyName, string version)
        {
            using var provider = new CSharpCodeProvider();
            var options = new CompilerParameters { OutputAssembly = output, GenerateInMemory = false };
            var source = $"[assembly: System.Reflection.AssemblyVersion(\"{version}\")] " +
                         $"[assembly: System.Reflection.AssemblyTitle(\"{assemblyName}\")] " +
                         $"namespace {assemblyName} {{ public static class Marker {{ public const string Version = \"{version}\"; }} }}";
            var result = provider.CompileAssemblyFromSource(options, source);
            Assert.False(result.Errors.HasErrors, string.Join("\n", result.Errors.Cast<CompilerError>().Select(e => e.ToString())));
        }
    }
}
