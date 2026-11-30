using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MaxRumsey.PluginUpdater.Hotswap;
using MaxRumsey.PluginUpdater.Integrity;
using MaxRumsey.PluginUpdater.IO;
using vatsys;
using vatsys.Plugin;
using Xunit;

namespace MaxRumsey.PluginUpdater.Tests
{
    internal sealed class DisposablePlugin : IPlugin, IDisposable
    {
        public string Name => "Disposable";
        public void OnFDRUpdate(FDP2.FDR updated) { }
        public void OnRadarTrackUpdate(RDP.RadarTrack updated) { }
        public void Dispose() { }
    }

    public class FileTransactionTests
    {
        [Fact]
        public void Rename_copy_then_rollback_restores_original_tree()
        {
            using var tmp = new TempDir();
            var dir = tmp.Sub("plugin");
            var src = tmp.Sub("src");
            File.WriteAllText(Path.Combine(dir, "GUI.dll"), "old");
            File.WriteAllText(Path.Combine(src, "GUI.dll"), "new");
            File.WriteAllText(Path.Combine(src, "added.dat"), "added");

            var tx = new FileTransaction(dir, new DateTime(2026, 11, 30, 1, 2, 3, DateTimeKind.Utc));
            Assert.True(tx.RenameAside("GUI.dll"));
            Assert.False(tx.RenameAside("missing.dll"));
            Assert.True(File.Exists(Path.Combine(dir, "GUI.dll.20261130010203.old")));

            tx.CopyIn(Path.Combine(src, "GUI.dll"), "GUI.dll", Hashing.Sha256HexFile(Path.Combine(src, "GUI.dll")));
            tx.CopyIn(Path.Combine(src, "added.dat"), "sub/added.dat", Hashing.Sha256HexFile(Path.Combine(src, "added.dat")));
            Assert.Equal("new", File.ReadAllText(Path.Combine(dir, "GUI.dll")));

            Assert.Empty(tx.Rollback());
            Assert.Equal("old", File.ReadAllText(Path.Combine(dir, "GUI.dll")));
            Assert.False(File.Exists(Path.Combine(dir, "sub", "added.dat")));
            Assert.Empty(Directory.GetFiles(dir, "*.old"));
        }

        [Fact]
        public void Copy_with_changed_source_throws_hash_mismatch()
        {
            using var tmp = new TempDir();
            var dir = tmp.Sub("plugin");
            var src = Path.Combine(tmp.Path, "x.dll");
            File.WriteAllText(src, "swapped after verification");
            var tx = new FileTransaction(dir, DateTime.UtcNow);

            var ex = Assert.Throws<IntegrityException>(() => tx.CopyIn(src, "x.dll", new string('0', 64)));
            Assert.Equal(IntegrityFailure.HashMismatch, ex.Failure);
            Assert.Empty(tx.Rollback());
            Assert.False(File.Exists(Path.Combine(dir, "x.dll")));
        }

        [Fact]
        public void Same_second_renames_do_not_collide()
        {
            using var tmp = new TempDir();
            var dir = tmp.Sub("plugin");
            var stamp = DateTime.UtcNow;
            File.WriteAllText(Path.Combine(dir, "a.dll"), "1");
            new FileTransaction(dir, stamp).RenameAside("a.dll");
            File.WriteAllText(Path.Combine(dir, "a.dll"), "2");
            new FileTransaction(dir, stamp).RenameAside("a.dll");
            Assert.Equal(2, Directory.GetFiles(dir, "a.dll.*.old").Length);
        }
    }

    public class SwapPlanTests
    {
        private static readonly string ManagedSource = typeof(Assert).Assembly.Location; // xunit.assert.dll
        private static readonly string ManagedName = typeof(Assert).Assembly.GetName().Name!;
        private static readonly string ManagedFullName = typeof(Assert).Assembly.FullName!;
        private static readonly string UpdaterSource = typeof(Updater).Assembly.Location;

        private static SwapPlan Plan(TempDir tmp, Action<string> stage, IReadOnlyList<LoadedAssembly>? loaded = null,
            ISet<string>? natives = null, Manifest? installed = null, string pluginDll = "Main.dll")
        {
            var plugin = Path.Combine(tmp.Path, "plugin");
            var staging = Path.Combine(tmp.Path, "staging");
            Directory.CreateDirectory(plugin);
            Directory.CreateDirectory(staging);
            stage(staging);
            return SwapPlan.Create(plugin, staging, Manifest.Build(staging, "GUI", 1), installed,
                Path.Combine(plugin, pluginDll), loaded ?? new List<LoadedAssembly>(), natives ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        private static LoadedAssembly InPlugin(TempDir tmp, string file, string name, string fullName, params string[] refs) =>
            new(name, fullName, Path.Combine(tmp.Path, "plugin", file), refs);

        [Fact]
        public void Unchanged_files_are_skipped_and_dropped_files_removed()
        {
            using var tmp = new TempDir();
            var plugin = tmp.Sub("plugin");
            File.WriteAllText(Path.Combine(plugin, "same.dat"), "same");
            File.WriteAllText(Path.Combine(plugin, "gone.dat"), "gone");
            File.WriteAllText(Path.Combine(plugin, "user-settings.xml"), "mine");
            var installed = Manifest.Build(plugin, "GUI", 0);
            installed.Files.Remove("user-settings.xml"); // not ours

            var plan = Plan(tmp, s =>
            {
                File.WriteAllText(Path.Combine(s, "same.dat"), "same");
                File.WriteAllText(Path.Combine(s, "new.dat"), "new");
            }, installed: installed);

            Assert.Equal(new[] { "new.dat" }, plan.Changes.Select(c => c.RelativePath));
            Assert.Equal(new[] { "gone.dat" }, plan.Removals);
            Assert.Empty(plan.RestartReasons);
        }

        [Fact]
        public void Changed_native_dll_that_is_loaded_requires_restart()
        {
            using var tmp = new TempDir();
            var plan = Plan(tmp, s => { Directory.CreateDirectory(Path.Combine(s, "x86")); File.WriteAllText(Path.Combine(s, "x86", "libSkiaSharp.dll"), "native"); },
                natives: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "LIBSKIASHARP.DLL" });
            Assert.Equal(FileKind.Native, plan.Changes.Single().Kind);
            Assert.Contains(plan.RestartReasons, r => r.Contains("Native library"));
        }

        [Fact]
        public void Changed_native_dll_not_loaded_is_fine()
        {
            using var tmp = new TempDir();
            var plan = Plan(tmp, s => File.WriteAllText(Path.Combine(s, "native.dll"), "native"));
            Assert.Empty(plan.RestartReasons);
        }

        [Fact]
        public void Managed_dll_with_new_version_from_plugin_dir_is_loaded()
        {
            using var tmp = new TempDir();
            var file = ManagedName + ".dll";
            var plan = Plan(tmp, s => File.Copy(ManagedSource, Path.Combine(s, file)),
                loaded: new[] { InPlugin(tmp, file, ManagedName, ManagedName + ", Version=0.0.0.1, Culture=neutral, PublicKeyToken=null") },
                pluginDll: file);
            Assert.True(plan.Changes.Single().Load);
            Assert.Empty(plan.RestartReasons);
        }

        [Fact]
        public void Managed_dll_with_same_assembly_version_requires_restart()
        {
            using var tmp = new TempDir();
            var file = ManagedName + ".dll";
            var plan = Plan(tmp, s => File.Copy(ManagedSource, Path.Combine(s, file)),
                loaded: new[] { InPlugin(tmp, file, ManagedName, ManagedFullName) }, pluginDll: file);
            Assert.Contains(plan.RestartReasons, r => r.Contains("Bump AssemblyVersion"));
        }

        private static string WithVersion(string fullName, string version) =>
            System.Text.RegularExpressions.Regex.Replace(fullName, @"Version=[^,]+", "Version=" + version);

        [Fact]
        public void Dependency_with_same_identity_loaded_from_elsewhere_is_installed_not_loaded()
        {
            using var tmp = new TempDir();
            var plan = Plan(tmp, s => File.Copy(ManagedSource, Path.Combine(s, ManagedName + ".dll")),
                loaded: new[] { new LoadedAssembly(ManagedName, ManagedFullName, @"C:\Program Files (x86)\vatSys\bin\" + ManagedName + ".dll", Array.Empty<string>()) });
            var change = plan.Changes.Single();
            Assert.Equal(FileKind.Managed, change.Kind);
            Assert.False(change.Load);
            Assert.Empty(plan.RestartReasons);
        }

        [Fact]
        public void Framework_unified_dependency_in_gac_is_installed_not_loaded()
        {
            // System.ValueTuple: the plugin ships 4.0.3.0, the runtime binds the GAC 4.0.0.0 and never loads ours.
            using var tmp = new TempDir();
            var gac = new LoadedAssembly(ManagedName, WithVersion(ManagedFullName, "0.0.0.1"),
                @"C:\WINDOWS\Microsoft.Net\assembly\GAC_MSIL\" + ManagedName + ".dll", Array.Empty<string>(), fromGac: true);
            var plan = Plan(tmp, s => File.Copy(ManagedSource, Path.Combine(s, ManagedName + ".dll")), loaded: new[] { gac });
            Assert.False(plan.Changes.Single().Load);
            Assert.Empty(plan.RestartReasons);
        }

        [Fact]
        public void Gac_copy_does_not_hide_our_own_loaded_copy()
        {
            using var tmp = new TempDir();
            var file = ManagedName + ".dll";
            var gac = new LoadedAssembly(ManagedName, WithVersion(ManagedFullName, "0.0.0.1"),
                @"C:\WINDOWS\Microsoft.Net\assembly\GAC_MSIL\" + file, Array.Empty<string>(), fromGac: true);
            var ours = InPlugin(tmp, file, ManagedName, WithVersion(ManagedFullName, "0.0.0.2"));
            var plan = Plan(tmp, s => File.Copy(ManagedSource, Path.Combine(s, file)), loaded: new[] { gac, ours }, pluginDll: file);
            Assert.True(plan.Changes.Single().Load);
            Assert.Empty(plan.RestartReasons);
        }

        [Fact]
        public void Dependency_with_other_version_loaded_from_elsewhere_is_loaded_side_by_side()
        {
            // e.g. vatSys bin has Logging.Abstractions 5.0 loaded; the plugin needs 10.0.
            using var tmp = new TempDir();
            var file = ManagedName + ".dll";
            var vatsys = new LoadedAssembly(ManagedName, WithVersion(ManagedFullName, "0.0.0.1"),
                @"C:\Program Files (x86)\vatSys\bin\" + file, Array.Empty<string>());
            var plan = Plan(tmp, s => File.Copy(ManagedSource, Path.Combine(s, file)), loaded: new[] { vatsys }, pluginDll: file);
            Assert.True(plan.Changes.Single().Load);
            Assert.Empty(plan.RestartReasons);
        }

        [Fact]
        public void Unchanged_plugin_assembly_referencing_changed_dependency_requires_restart()
        {
            using var tmp = new TempDir();
            var plan = Plan(tmp, s => File.Copy(ManagedSource, Path.Combine(s, ManagedName + ".dll")),
                loaded: new[] { InPlugin(tmp, "Main.dll", "Main", "Main, Version=1.0.0.0", ManagedName) },
                pluginDll: "Main.dll");
            Assert.Contains(plan.RestartReasons, r => r.Contains("references changed"));
            Assert.Contains(plan.RestartReasons, r => r.Contains("Main.dll"));
        }

        [Fact]
        public void Updater_dll_is_copied_but_never_loaded()
        {
            using var tmp = new TempDir();
            var plan = Plan(tmp, s => File.Copy(UpdaterSource, Path.Combine(s, "MaxRumsey.PluginUpdater.dll")));
            var change = plan.Changes.Single();
            Assert.Equal(FileKind.Managed, change.Kind);
            Assert.False(change.Load);
            Assert.Empty(plan.RestartReasons);
        }
    }

    public class HotswapFlowTests : IDisposable
    {
        private readonly TempDir _tmp = new();
        private readonly string _plugin;
        private readonly string _staged;
        private readonly System.Security.Cryptography.ECDsa _key = Release.NewKey();

        public HotswapFlowTests()
        {
            UpdaterTracker.ResetForTests();
            _plugin = _tmp.Sub("plugin");
            _staged = _tmp.Sub("staged");

            // Installed v1, plus a user file the manifest doesn't list.
            Release.CreateSigned(_plugin, _key, version: 1);
            File.WriteAllText(Path.Combine(_plugin, "obsolete.dat"), "v1 only");
            Release.Sign(_plugin, _key, "GUI", 1);
            File.WriteAllText(Path.Combine(_plugin, "settings.xml"), "user data");

            // Staged v2: GUI.dll changes, obsolete.dat dropped.
            Release.CreateSigned(_staged, _key, version: 2);
        }

        public void Dispose()
        {
            UpdaterTracker.ResetForTests();
            _key.Dispose();
            _tmp.Dispose();
        }

        private Updater Init(IPlugin? plugin = null) => Updater.Initialise(new UpdaterOptions
        {
            Plugin = plugin ?? new FakePlugin(),
            Name = "GUI",
            PluginDllPath = Path.Combine(_plugin, "GUI.dll"),
            StateDirectory = Path.Combine(_tmp.Path, "state"),
        });

        private async Task<Updater> Verified(IPlugin? plugin = null)
        {
            var u = Init(plugin);
            u.RegisterFolder(_staged);
            await u.VerifyIntegrityAsync(PublicKey.Export(_key));
            return u;
        }

        [Fact]
        public async Task Unverified_is_refused_unless_explicitly_allowed()
        {
            var u = Init();
            u.RegisterFolder(_staged);
            var r = await u.InstallForRestartAsync();
            Assert.Equal(HotswapStatus.Refused, r.Status);
            Assert.Contains("VerifyIntegrityAsync", r.Message);
            Assert.Equal("not really a dll v1", File.ReadAllText(Path.Combine(_plugin, "GUI.dll")));
        }

        [Fact]
        public async Task Nothing_staged_is_refused() =>
            Assert.Equal(HotswapStatus.Refused, (await Init().TryHotswapAsync()).Status);

        [Fact]
        public async Task Non_disposable_plugin_requires_restart() =>
            Assert.Equal(HotswapStatus.RestartRequired, (await (await Verified()).TryHotswapAsync()).Status);

        [Fact]
        public async Task Without_vatsys_running_hotswap_fails_safe_with_nothing_changed()
        {
            var r = await (await Verified(new DisposablePlugin())).TryHotswapAsync();
            Assert.Equal(HotswapStatus.RestartRequired, r.Status);
            Assert.Contains("Hot-swap unavailable", r.Message);
            Assert.Equal("not really a dll v1", File.ReadAllText(Path.Combine(_plugin, "GUI.dll")));
            Assert.False(UpdaterTracker.IsUpdateInProgress);
        }

        [Fact]
        public async Task Busy_when_another_swap_holds_the_lock()
        {
            var u = await Verified();
            Assert.True(UpdaterTracker.TryAcquireSwapLock("Other"));
            try { Assert.Equal(HotswapStatus.Busy, (await u.InstallForRestartAsync()).Status); }
            finally { UpdaterTracker.ReleaseSwapLock(); }
        }

        [Fact]
        public async Task Install_for_restart_swaps_only_owned_files_and_updates_state()
        {
            var u = await Verified();
            var r = await u.InstallForRestartAsync();

            Assert.Equal(HotswapStatus.RestartRequired, r.Status);
            Assert.True(r.InstalledForRestart, r.Message);
            Assert.Equal("not really a dll v2", File.ReadAllText(Path.Combine(_plugin, "GUI.dll")));
            Assert.False(File.Exists(Path.Combine(_plugin, "obsolete.dat")));
            Assert.Equal("user data", File.ReadAllText(Path.Combine(_plugin, "settings.xml")));
            Assert.Equal(2, Manifest.TryLoadUnverified(_plugin)!.Version);

            var old = Directory.GetFiles(_plugin, "*.old", SearchOption.AllDirectories).Select(Path.GetFileName).ToList();
            Assert.Contains(old, f => f!.StartsWith("GUI.dll.", StringComparison.Ordinal));
            Assert.Contains(old, f => f!.StartsWith("obsolete.dat.", StringComparison.Ordinal));
            Assert.Contains(old, f => f!.StartsWith("manifest.json.", StringComparison.Ordinal));
            Assert.DoesNotContain(old, f => f!.StartsWith("settings.xml", StringComparison.Ordinal));
            Assert.DoesNotContain(old, f => f!.StartsWith("assets", StringComparison.Ordinal)); // icon.dat unchanged: untouched

            Assert.Equal(2, new StateStore(Path.Combine(_tmp.Path, "state")).GetHighestVersion("GUI"));
            Assert.Null(u.StagingDirectory);

            // Next start: .old files are cleaned up and the floor is 2.
            var next = Init();
            Assert.Empty(Directory.GetFiles(_plugin, "*.old", SearchOption.AllDirectories));
            Assert.Equal(2, next.MinimumManifestVersion);
        }

        [Fact]
        public async Task Locked_file_mid_install_rolls_everything_back()
        {
            var u = await Verified();
            // "obsolete.dat" is renamed after GUI.dll; holding it open without FILE_SHARE_DELETE makes that rename fail.
            using (new FileStream(Path.Combine(_plugin, "obsolete.dat"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var r = await u.InstallForRestartAsync();
                Assert.Equal(HotswapStatus.RolledBack, r.Status);
            }

            Assert.Equal("not really a dll v1", File.ReadAllText(Path.Combine(_plugin, "GUI.dll")));
            Assert.Equal("v1 only", File.ReadAllText(Path.Combine(_plugin, "obsolete.dat")));
            Assert.Equal(1, Manifest.TryLoadUnverified(_plugin)!.Version);
            Assert.Empty(Directory.GetFiles(_plugin, "*.old", SearchOption.AllDirectories));
            Assert.NotNull(u.StagingDirectory); // kept for a retry
        }

        [Fact]
        public async Task Folder_tampered_after_verification_is_caught_during_copy()
        {
            var u = await Verified();
            File.WriteAllText(Path.Combine(_staged, "GUI.dll"), "evil, swapped in after verify");

            var r = await u.InstallForRestartAsync();
            Assert.Equal(HotswapStatus.RolledBack, r.Status);
            Assert.IsType<IntegrityException>(r.Error);
            Assert.Equal("not really a dll v1", File.ReadAllText(Path.Combine(_plugin, "GUI.dll")));
        }

        [Fact]
        public async Task Dev_override_installs_unverified_folder_without_manifest()
        {
            File.Delete(Path.Combine(_staged, Manifest.FileName));
            File.Delete(Path.Combine(_staged, Manifest.SignatureFileName));
            var u = Init();
            u.RegisterFolder(_staged);

            var r = await u.InstallForRestartAsync(allowUnverified: true);
            Assert.True(r.InstalledForRestart, r.Message);
            Assert.Equal("not really a dll v2", File.ReadAllText(Path.Combine(_plugin, "GUI.dll")));
            Assert.Equal(1, Manifest.TryLoadUnverified(_plugin)!.Version); // installed manifest left alone
            Assert.True(Directory.Exists(_staged)); // registered folders are never deleted
        }

        [Fact]
        public async Task Already_installed_is_refused()
        {
            var u = await Verified();
            Assert.True((await u.InstallForRestartAsync()).InstalledForRestart);
            u.RegisterFolder(_staged);
            await u.VerifyIntegrityAsync(PublicKey.Export(_key));
            Assert.Equal(HotswapStatus.Refused, (await u.InstallForRestartAsync()).Status);
        }
    }
}
