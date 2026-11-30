using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MaxRumsey.PluginUpdater.Diagnostics;
using MaxRumsey.PluginUpdater.Hotswap;
using MaxRumsey.PluginUpdater.Integrity;
using MaxRumsey.PluginUpdater.Interop;
using MaxRumsey.PluginUpdater.IO;
using vatsys.Plugin;

namespace MaxRumsey.PluginUpdater
{
    public sealed partial class Updater
    {
        private SynchronizationContext? _uiContext;

        /// <summary>
        /// Replaces the running plugin with the staged update, without restarting vatSys.
        /// <para>Preconditions: <see cref="VerifyIntegrityAsync"/> passed (or <paramref name="allowUnverified"/>, dev only),
        /// this plugin wasn't already swapped this session, no other swap is running, the plugin implements
        /// <see cref="IDisposable"/> (Dispose must stop all threads, timers, servers and event subscriptions), the vatSys
        /// plugin host is recognised, and the plugin directory is writable.</para>
        /// <para>Steps: rename the changed files and those the new release drops aside to <c>&lt;file&gt;.&lt;UTC stamp&gt;.old</c>
        /// (only files the manifests list: never user data), copy the new files in while re-hashing them, then on the UI
        /// thread remove the old plugin from vatSys, dispose it, load the new assemblies and register the new plugin.
        /// On any failure the files are renamed back and a fresh instance of the old plugin (still in memory) is registered.</para>
        /// <para>Native DLLs that are already loaded, shared dependencies, and assemblies whose AssemblyVersion didn't change
        /// can't be swapped live: those give <see cref="HotswapStatus.RestartRequired"/> with nothing changed
        /// (see <see cref="InstallForRestartAsync"/>).</para>
        /// The cancellation token is honoured only before files start changing.
        /// </summary>
        public Task<HotswapResult> TryHotswapAsync(bool allowUnverified = false, CancellationToken cancellationToken = default) =>
            RunAsync(live: true, allowUnverified, cancellationToken);

        /// <summary>
        /// Installs the staged update on disk only (same renaming, re-hashing and rollback as <see cref="TryHotswapAsync"/>),
        /// for use after <see cref="HotswapStatus.RestartRequired"/>. The running plugin is left alone; vatSys picks up the
        /// new files on its next start. Same preconditions apart from the hot-swap-specific ones.
        /// </summary>
        public Task<HotswapResult> InstallForRestartAsync(bool allowUnverified = false, CancellationToken cancellationToken = default) =>
            RunAsync(live: false, allowUnverified, cancellationToken);

        private async Task<HotswapResult> RunAsync(bool live, bool allowUnverified, CancellationToken cancellationToken)
        {
            using var op = UpdaterLog.StartOperation(live ? "updater.hotswap" : "updater.install_for_restart", Name,
                ("allow_unverified", allowUnverified), ("version.remote", LatestVersion?.ToString()));

            HotswapResult result;
            try
            {
                result = await RunCoreAsync(live, allowUnverified, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                op.Fail(ex);
                UpdaterLog.Warn(Name, "hotswap.cancelled_or_crashed", ex, "Update was interrupted before any file changed");
                throw;
            }

            op.SetTag("hotswap.status", result.Status.ToString())
              .SetTag("hotswap.installed_for_restart", result.InstalledForRestart)
              .SetTag("hotswap.new_plugins", result.NewPlugins.Count);
            if (result.Status is HotswapStatus.RolledBack or HotswapStatus.Failed) op.Fail(result.Message, result.Error);

            var level = result.Status switch
            {
                HotswapStatus.Failed => UpdaterLogLevel.Error,
                HotswapStatus.RolledBack => UpdaterLogLevel.Warning,
                HotswapStatus.Refused => UpdaterLogLevel.Warning,
                _ => UpdaterLogLevel.Information,
            };
            UpdaterLog.Write(level, Name, "hotswap." + result.Status.ToString().ToLowerInvariant(),
                (live ? "Hot-swap" : "Install for restart") + " finished {Status}: {Message}", result.Error,
                new (string, object?)[] { ("Status", result.Status.ToString()), ("Message", result.Message), ("InstalledForRestart", result.InstalledForRestart) });
            return result;
        }

        private async Task<HotswapResult> RunCoreAsync(bool live, bool allowUnverified, CancellationToken cancellationToken)
        {
            string? staging;
            Manifest? verified;
            lock (_gate)
            {
                staging = _stagingDirectory;
                verified = _verifiedManifest;
            }

            if (staging is null) return Result(HotswapStatus.Refused, "Nothing is staged.");
            if (verified is null && !allowUnverified)
                return Result(HotswapStatus.Refused, "The staged update has not passed VerifyIntegrityAsync.");

            if (live)
            {
                if (IsRecursiveUpdate)
                    return Result(HotswapStatus.RestartRequired, $"{Name} was already hot-swapped this session.");
                if (Plugin is not IDisposable)
                    return Result(HotswapStatus.RestartRequired, $"{Plugin.GetType().FullName} does not implement IDisposable, so it can't be stopped cleanly.");
                if (PluginBridge.UnsupportedReason is { } unsupported)
                    return Result(HotswapStatus.RestartRequired, "Hot-swap unavailable: " + unsupported);
            }

            if (!UpdaterTracker.TryAcquireSwapLock(Name))
                return Result(HotswapStatus.Busy, $"An update of {UpdaterTracker.UpdateInProgressFor ?? "another plugin"} is in progress.");

            try
            {
                if (!FileTransaction.IsWritable(PluginDirectory, out var notWritable))
                    return Result(HotswapStatus.Refused, $"Plugin directory is not writable: {notWritable}");

                // Dev path: no signed manifest, so hash the folder now; files are re-hashed against this while copying.
                var manifest = verified ?? await Task.Run(() => Manifest.Build(staging, Name, 0), cancellationToken).ConfigureAwait(false);
                var installed = Manifest.TryLoadUnverified(PluginDirectory);

                var pluginLocation = PluginAssemblyLocation();
                SwapPlan plan;
                using (var planOp = UpdaterLog.StartOperation("updater.hotswap.plan", Name))
                {
                    plan = await Task.Run(() => SwapPlan.Create(PluginDirectory, staging, manifest, installed, pluginLocation,
                        AppDomain.CurrentDomain.GetAssemblies().Select(LoadedAssembly.From).ToList(), LoadedNativeModules()), cancellationToken).ConfigureAwait(false);
                    planOp.SetTag("plan.changed", plan.Changes.Count)
                          .SetTag("plan.removed", plan.Removals.Count)
                          .SetTag("plan.assemblies_to_load", plan.Changes.Count(c => c.Load))
                          .SetTag("plan.native_changed", plan.Changes.Count(c => c.Kind == FileKind.Native))
                          .SetTag("plan.restart_reasons", plan.RestartReasons.ToArray());
                    UpdaterLog.Info(Name, "hotswap.plan",
                        "Update plan: {Changed} changed, {Removed} removed, {Loads} assembly load(s), {RestartReasonCount} restart reason(s)",
                        ("Changed", plan.Changes.Count), ("Removed", plan.Removals.Count), ("Loads", plan.Changes.Count(c => c.Load)),
                        ("RestartReasonCount", plan.RestartReasons.Count),
                        ("ChangedFiles", plan.Changes.Select(c => c.RelativePath).ToArray()), ("RestartReasons", plan.RestartReasons.ToArray()));
                }

                if (live && plan.RestartReasons.Count > 0)
                    return Result(HotswapStatus.RestartRequired, string.Join(" ", plan.RestartReasons));
                if (plan.Changes.Count == 0 && plan.Removals.Count == 0)
                    return Result(HotswapStatus.Refused, "The installed files already match the staged update.");

                cancellationToken.ThrowIfCancellationRequested();

                // ---- From here on, files change. No cancellation. ----
                var tx = new FileTransaction(PluginDirectory, DateTime.UtcNow, Name);
                using (var applyOp = UpdaterLog.StartOperation("updater.hotswap.apply_files", Name))
                {
                    try
                    {
                        await Task.Run(() => ApplyFiles(tx, plan, staging, verified)).ConfigureAwait(false);
                        applyOp.SetTag("files.renamed_aside", tx.Renamed.Count).SetTag("files.copied", tx.Created.Count);
                    }
                    catch (Exception ex)
                    {
                        applyOp.Fail(ex).SetTag("files.renamed_aside", tx.Renamed.Count).SetTag("files.copied", tx.Created.Count);
                        return FilesFailed(tx, ex);
                    }
                }

                if (!live)
                {
                    Committed(verified);
                    return Result(HotswapStatus.RestartRequired, "Update installed; it takes effect when vatSys restarts.", installedForRestart: true);
                }

                // Mark the swap before the new plugin's constructor runs, so its Initialise sees IsRecursiveUpdate.
                UpdaterTracker.RecordSwap(Name, LatestVersion ?? new Version(0, 0));

                HotswapResult result;
                using (var swapOp = UpdaterLog.StartOperation("updater.hotswap.swap_in_vatsys", Name,
                    ("ui_thread.marshalled", _uiContext != null && !ReferenceEquals(SynchronizationContext.Current, _uiContext))))
                {
                    result = await OnUiThread(() => SwapInVatSys(tx, plan, swapOp)).ConfigureAwait(false);
                    if (!result.Succeeded) swapOp.Fail(result.Message, result.Error);
                }
                if (result.Succeeded) Committed(verified);
                return result;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Failures before any file changed.
                return Result(HotswapStatus.Refused, "Could not plan the update: " + ex.Message, ex);
            }
            finally
            {
                UpdaterTracker.ReleaseSwapLock();
            }
        }

        private void ApplyFiles(FileTransaction tx, SwapPlan plan, string staging, Manifest? verified)
        {
            // 1. Rename aside: only files we are about to replace, and files the installed manifest lists that the new one drops.
            foreach (var c in plan.Changes) tx.RenameAside(c.RelativePath);
            foreach (var r in plan.Removals) tx.RenameAside(r);
            if (verified != null)
            {
                tx.RenameAside(Manifest.FileName);
                tx.RenameAside(Manifest.SignatureFileName);
            }

            // 2. Copy in, re-hashing every byte against the verified manifest.
            foreach (var c in plan.Changes) tx.CopyIn(c.StagedPath, c.RelativePath, c.Hash);
            if (verified != null)
            {
                // The signed manifest becomes the "installed manifest": which files we own next time, and the rollback floor.
                tx.CopyIn(Path.Combine(staging, Manifest.FileName), Manifest.FileName, verified.VerifiedJsonSha256!);
                tx.CopyIn(Path.Combine(staging, Manifest.SignatureFileName), Manifest.SignatureFileName, verified.VerifiedSignatureSha256!);
            }
        }

        /// <summary>Runs on the UI thread. Every exit path leaves either the new plugin or a fresh old plugin registered.</summary>
        private HotswapResult SwapInVatSys(FileTransaction tx, SwapPlan plan, UpdaterLog.Operation op)
        {
            // Old assemblies whose plugins are replaced: the plugin's own, plus every changed assembly loaded from our directory.
            var changedNames = new HashSet<string>(plan.Changes.Where(c => c.Load).Select(c => c.AssemblyName!.Name!), StringComparer.OrdinalIgnoreCase);
            var oldAssemblies = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && changedNames.Contains(a.GetName().Name ?? "") && IsUnder(ShadowCopies.ToOriginal(SafeLocation(a)), PluginDirectory))
                .Append(Plugin.GetType().Assembly)
                .Distinct()
                .ToList();

            List<Assembly> newAssemblies;
            try
            {
                // Load from fresh private copies, never the installed paths: .NET Framework caches images by path, so
                // LoadFile on a path vatSys already loaded hands back the old assembly even though the file was replaced.
                var toLoad = ShadowCopies.Create(Options.StateDirectory, Name, plan.Changes.Where(c => c.Load)
                    .Select(c => (Manifest.ToFullPath(PluginDirectory, c.RelativePath), c.RelativePath, c.Hash)));

                // Side-effect free (no type initialisers run): if this fails, vatSys hasn't been touched.
                newAssemblies = PluginBridge.LoadAssemblies(toLoad);
            }
            catch (Exception ex)
            {
                return FilesFailed(tx, ex);
            }

            // With only data files changed, a fresh instance of the same assembly picks them up.
            var composeFrom = plan.HasManagedChanges ? newAssemblies.Where(ReferencesVatSys).ToList() : oldAssemblies;

            PluginBridge.Removal removal;
            try
            {
                removal = PluginBridge.Remove(oldAssemblies);
            }
            catch (Exception ex)
            {
                return FilesFailed(tx, ex);
            }

            var disposeErrors = PluginBridge.Dispose(removal.Plugins, Name);
            op.SetTag("plugins.removed", removal.Plugins.Count).SetTag("plugins.dispose_errors", disposeErrors.Count)
              .SetTag("assemblies.loaded", newAssemblies.Count);

            try
            {
                var created = PluginBridge.ComposeAndRegister(composeFrom);
                op.SetTag("plugins.created", created.Count);
                var note = disposeErrors.Count > 0 ? $" ({disposeErrors.Count} Dispose error(s) in the old plugin were logged.)" : "";
                return Result(HotswapStatus.Success, $"{Name} hot-swapped: {created.Count} plugin(s) loaded.{note}", newPlugins: created);
            }
            catch (Exception ex)
            {
                // The old plugin was disposed, but its assemblies are still in memory: put the files back, then a fresh instance.
                var problems = tx.Rollback();
                RecordUpdateFailure();
                try
                {
                    var oldPluginAssemblies = removal.Plugins.Select(p => p.GetType().Assembly).Distinct().ToList();
                    if (oldPluginAssemblies.Count > 0) PluginBridge.ComposeAndRegister(oldPluginAssemblies);
                }
                catch (Exception recomposeError)
                {
                    problems.Add("Could not restart the old plugin: " + recomposeError.Message);
                    UpdaterLog.Error(Name, "hotswap.recompose_failed", recomposeError, "Could not restart the previous plugin version after a failed swap");
                }
                op.SetTag("rollback.recomposed_old_plugin", true).SetTag("rollback.problems", problems.ToArray());

                return problems.Count == 0
                    ? Result(HotswapStatus.RolledBack, "Loading the new plugin failed; the previous version was restored: " + ex.Message, ex)
                    : Result(HotswapStatus.Failed, "Loading the new plugin failed and rollback was incomplete; restart vatSys. " + ex.Message + " " + string.Join(" ", problems), ex);
            }
        }

        private HotswapResult FilesFailed(FileTransaction tx, Exception ex)
        {
            var problems = tx.Rollback();
            RecordUpdateFailure();
            return problems.Count == 0
                ? Result(HotswapStatus.RolledBack, "Installing the update failed; the previous files were restored: " + ex.Message, ex)
                : Result(HotswapStatus.Failed, "Installing the update failed and rollback was incomplete; restart vatSys. " + ex.Message + " " + string.Join(" ", problems), ex);
        }

        private void Committed(Manifest? verified)
        {
            if (verified != null)
            {
                try
                {
                    _state.RecordHighestVersion(Name, verified.Version);
                    MinimumManifestVersion = Math.Max(MinimumManifestVersion, verified.Version);
                    InstalledManifestVersion = verified.Version;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
                {
                    // The installed manifest still carries the floor.
                    UpdaterLog.Warn(Name, "state.write_failed", ex, "Could not persist installed manifest version {ManifestVersion}",
                        ("ManifestVersion", verified.Version));
                }
            }
            DiscardStaged();
        }

        private void RecordUpdateFailure()
        {
            if (LatestVersion is { } v) RecordFailure(v);
        }

        private Task<HotswapResult> OnUiThread(Func<HotswapResult> action)
        {
            var context = _uiContext;
            if (context is null || ReferenceEquals(SynchronizationContext.Current, context))
                return Task.FromResult(action());

            var tcs = new TaskCompletionSource<HotswapResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            context.Post(_ =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception ex) { tcs.SetException(ex); }
            }, null);
            return tcs.Task;
        }

        private string PluginAssemblyLocation()
        {
            var location = ShadowCopies.ToOriginal(SafeLocation(Plugin.GetType().Assembly));
            return location.Length > 0 ? location : ShadowCopies.ToOriginal(Path.GetFullPath(_options.PluginDllPath!));
        }

        private static string SafeLocation(Assembly a)
        {
            try { return a.IsDynamic ? "" : a.Location; }
            catch (NotSupportedException) { return ""; }
        }

        private static bool ReferencesVatSys(Assembly a)
        {
            var vatSys = typeof(IPlugin).Assembly.GetName().Name;
            try { return a.GetReferencedAssemblies().Any(n => string.Equals(n.Name, vatSys, StringComparison.OrdinalIgnoreCase)); }
            catch (Exception ex) when (ex is NotSupportedException or FileNotFoundException) { return false; }
        }

        private static HashSet<string> LoadedNativeModules()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var process = Process.GetCurrentProcess();
                foreach (ProcessModule module in process.Modules)
                {
                    set.Add(Path.GetFileName(module.FileName));
                    module.Dispose();
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
            {
                UpdaterLog.Warn(null, "hotswap.modules_unavailable", ex, "Could not list loaded native modules; native DLL changes can't be detected");
            }
            return set;
        }

        private static HotswapResult Result(HotswapStatus status, string message, Exception? error = null,
            IReadOnlyList<IPlugin>? newPlugins = null, bool installedForRestart = false)
            => new(status, message, error, newPlugins, installedForRestart); // logged once, by RunAsync
    }
}
