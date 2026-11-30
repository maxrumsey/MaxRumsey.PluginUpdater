using System;
using System.IO;
using MaxRumsey.PluginUpdater.Integrity;
using MaxRumsey.PluginUpdater.IO;
using Xunit;

namespace MaxRumsey.PluginUpdater.Tests
{
    public class InitialiseAndTrackerTests : IDisposable
    {
        private readonly TempDir _tmp = new();

        public InitialiseAndTrackerTests() => UpdaterTracker.ResetForTests();

        public void Dispose()
        {
            UpdaterTracker.ResetForTests();
            _tmp.Dispose();
        }

        private Updater Init(string pluginDir, string name = "GUI") =>
            Updater.Initialise(new UpdaterOptions
            {
                Plugin = new FakePlugin(),
                Name = name,
                PluginDllPath = Path.Combine(pluginDir, "GUI.dll"),
                StateDirectory = Path.Combine(_tmp.Path, "state"),
            });

        [Fact]
        public void Initialise_deletes_old_files_but_skips_locked_ones_and_other_files()
        {
            var dir = _tmp.Sub("plugin");
            var stamp = Updater.OldFileName(Path.Combine(dir, "GUI.dll"), new DateTime(2026, 11, 30, 9, 30, 0, DateTimeKind.Utc));
            Assert.EndsWith("GUI.dll.20261130093000.old", stamp);
            File.WriteAllText(stamp, "old");
            Directory.CreateDirectory(Path.Combine(dir, "sub"));
            var nested = Path.Combine(dir, "sub", "x.dat.20261130093000.old");
            File.WriteAllText(nested, "old");
            var locked = Path.Combine(dir, "GUI.Shared.dll.20261130093000.old");
            File.WriteAllText(locked, "old");
            var userFile = Path.Combine(dir, "settings.old"); // not our pattern
            File.WriteAllText(userFile, "keep");

            Updater updater;
            using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                updater = Init(dir);
            }

            Assert.False(File.Exists(stamp));
            Assert.False(File.Exists(nested));
            Assert.True(File.Exists(locked));
            Assert.True(File.Exists(userFile));
            Assert.Equal(1, updater.OldFilesRemaining);
        }

        [Fact]
        public void Initialise_during_a_swap_keeps_old_files_for_rollback()
        {
            var dir = _tmp.Sub("plugin");
            var old = Path.Combine(dir, "data.dat.20261130093000.old");
            File.WriteAllText(old, "needed for rollback");

            Assert.True(UpdaterTracker.TryAcquireSwapLock("GUI"));
            try { Init(dir); }
            finally { UpdaterTracker.ReleaseSwapLock(); }

            Assert.True(File.Exists(old));
        }

        [Fact]
        public void First_registration_is_not_recursive_after_swap_it_is()
        {
            var dir = _tmp.Sub("plugin");
            Assert.False(Init(dir).IsRecursiveUpdate);

            UpdaterTracker.RecordSwap("GUI", new Version(1, 2));
            var after = Init(dir);

            Assert.True(after.IsRecursiveUpdate);
            Assert.Equal(1, UpdaterTracker.GetSwapCount("gui")); // case-insensitive
            Assert.Equal(new Version(1, 2), UpdaterTracker.GetLastSwappedToVersion("GUI"));
            Assert.False(Init(dir, "OtherPlugin").IsRecursiveUpdate);
        }

        [Fact]
        public void Swap_lock_is_exclusive()
        {
            Assert.True(UpdaterTracker.TryAcquireSwapLock("A"));
            Assert.True(UpdaterTracker.IsUpdateInProgress);
            Assert.Equal("A", UpdaterTracker.UpdateInProgressFor);
            Assert.False(UpdaterTracker.TryAcquireSwapLock("B"));

            UpdaterTracker.ReleaseSwapLock();
            Assert.False(UpdaterTracker.IsUpdateInProgress);
            Assert.True(UpdaterTracker.TryAcquireSwapLock("B"));
            UpdaterTracker.ReleaseSwapLock();
        }

        [Fact]
        public void Anti_rollback_floor_uses_max_of_installed_manifest_and_state()
        {
            var dir = _tmp.Sub("plugin");
            using var key = Release.NewKey();
            Release.CreateSigned(dir, key, version: 3);

            Assert.Equal(3, Init(dir).MinimumManifestVersion);

            new StateStore(Path.Combine(_tmp.Path, "state")).RecordHighestVersion("GUI", 10);
            var updater = Init(dir);
            Assert.Equal(3, updater.InstalledManifestVersion);
            Assert.Equal(10, updater.MinimumManifestVersion);
        }

        [Fact]
        public void State_store_never_lowers_and_remembers_failures()
        {
            var store = new StateStore(Path.Combine(_tmp.Path, "state"));
            Assert.Equal(-1, store.GetHighestVersion("GUI"));
            store.RecordHighestVersion("GUI", 5);
            store.RecordHighestVersion("GUI", 2);
            store.RecordFailure("GUI", new Version(2, 0, 1));

            var reopened = new StateStore(Path.Combine(_tmp.Path, "state"));
            Assert.Equal(5, reopened.GetHighestVersion("gui"));
            Assert.True(reopened.IsFailed("GUI", new Version(2, 0, 1)));
            Assert.False(reopened.IsFailed("GUI", new Version(2, 0, 2)));
        }

        [Fact]
        public void State_directory_inside_plugin_dir_is_refused()
        {
            var dir = _tmp.Sub("plugin");
            Assert.Throws<ArgumentException>(() => Updater.Initialise(new UpdaterOptions
            {
                Plugin = new FakePlugin(),
                Name = "GUI",
                PluginDllPath = Path.Combine(dir, "GUI.dll"),
                StateDirectory = Path.Combine(dir, "state"),
            }));
        }

        [Fact]
        public async System.Threading.Tasks.Task RegisterFolder_then_VerifyIntegrity_sets_IsVerified()
        {
            var dir = _tmp.Sub("plugin");
            var staged = _tmp.Sub("staged");
            using var key = Release.NewKey();
            Release.CreateSigned(staged, key, version: 2);

            var updater = Init(dir);
            updater.RegisterFolder(staged);
            Assert.False(updater.IsVerified);

            await updater.VerifyIntegrityAsync(PublicKey.Export(key));
            Assert.True(updater.IsVerified);

            File.AppendAllText(Path.Combine(staged, "GUI.dll"), "tamper");
            await Assert.ThrowsAsync<IntegrityException>(() => updater.VerifyIntegrityAsync(PublicKey.Export(key)));
            Assert.False(updater.IsVerified);
        }
    }
}
