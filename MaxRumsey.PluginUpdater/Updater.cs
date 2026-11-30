using System;
using System.Linq;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxRumsey.PluginUpdater.Diagnostics;
using MaxRumsey.PluginUpdater.Hotswap;
using MaxRumsey.PluginUpdater.Integrity;
using MaxRumsey.PluginUpdater.IO;
using vatsys.Plugin;

namespace MaxRumsey.PluginUpdater
{
    /// <summary>
    /// Updates one vatSys plugin in place. Create one per plugin with <see cref="Initialise(UpdaterOptions)"/>,
    /// typically from the plugin's constructor, then:
    /// <c>CheckForUpdateAsync</c> → <c>DownloadAndExtractAsync</c> → <see cref="VerifyIntegrityAsync"/> → <c>TryHotswapAsync</c>.
    /// Public API is additive-only (see UpdaterTracker for why).
    /// </summary>
    public sealed partial class Updater
    {
        /// <summary>UTC, no colons: renamed-aside files are <c>&lt;file&gt;.&lt;yyyyMMddHHmmss&gt;.old</c>.</summary>
        public const string OldFileTimestampFormat = "yyyyMMddHHmmss";

        private static readonly Regex OldFilePattern = new(@"\.\d{14}\.old$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private readonly UpdaterOptions _options;
        private readonly StateStore _state;
        private readonly object _gate = new();

        private string? _stagingDirectory;
        private bool _stagingIsPrivate;
        private Manifest? _verifiedManifest;

        private Updater(UpdaterOptions options, IPlugin plugin, string name, string pluginDirectory)
        {
            _options = options;
            Plugin = plugin;
            Name = name;
            PluginDirectory = pluginDirectory;
            _state = new StateStore(options.StateDirectory);
        }

        /// <summary>The registered plugin instance.</summary>
        public IPlugin Plugin { get; }

        /// <summary>The plugin name used for tracking and manifest matching.</summary>
        public string Name { get; }

        /// <summary>Directory containing the plugin's DLLs; the directory that gets updated.</summary>
        public string PluginDirectory { get; }

        /// <summary>
        /// True when this plugin instance was itself loaded by a hot-swap earlier this session. A further swap is
        /// refused, and an update loop (new build still older than the remote claims) is detected and stopped.
        /// </summary>
        public bool IsRecursiveUpdate { get; private set; }

        /// <summary>Manifest version of the currently installed release, or -1 if no manifest is installed.</summary>
        public long InstalledManifestVersion { get; private set; } = -1;

        /// <summary>Lowest manifest version that will be accepted (anti-rollback floor).</summary>
        public long MinimumManifestVersion { get; private set; } = -1;

        /// <summary>Files from the previous release that are currently locked and could not be deleted.</summary>
        public int OldFilesRemaining { get; private set; }

        /// <summary>The staged update directory, once downloaded or registered.</summary>
        public string? StagingDirectory { get { lock (_gate) return _stagingDirectory; } }

        /// <summary>True once <see cref="VerifyIntegrityAsync"/> has passed for the current staging directory.</summary>
        public bool IsVerified { get { lock (_gate) return _verifiedManifest != null; } }

        /// <summary>Design-doc signature; equivalent to the options overload.</summary>
        public static Updater Initialise(IPlugin plugin, string name, string dllLoc) =>
            Initialise(new UpdaterOptions { Plugin = plugin, Name = name, PluginDllPath = dllLoc });

        /// <summary>
        /// Registers a plugin: deletes leftover <c>*.&lt;timestamp&gt;.old</c> files from the previous update (locked files
        /// are skipped, which is normal), registers with <see cref="UpdaterTracker"/>, and records whether this
        /// instance came from a hot-swap. Never touches the network. Call it from the plugin's constructor.
        /// </summary>
        public static Updater Initialise(UpdaterOptions options)
        {
            if (options is null) throw new ArgumentNullException(nameof(options));
            var plugin = options.Plugin ?? throw new ArgumentException("Plugin is required.", nameof(options));
            var name = options.Name;
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Name is required.", nameof(options));
            if (string.IsNullOrWhiteSpace(options.PluginDllPath)) throw new ArgumentException("PluginDllPath is required.", nameof(options));
            if (string.IsNullOrWhiteSpace(options.StateDirectory)) throw new ArgumentException("StateDirectory is required.", nameof(options));

            // A hot-swapped plugin's Assembly.Location is its private copy: map it back to the installed DLL.
            var pluginDirectory = Path.GetDirectoryName(ShadowCopies.ToOriginal(Path.GetFullPath(options.PluginDllPath)))!;
            var stateDirectory = Path.GetFullPath(options.StateDirectory);
            if (IsUnder(stateDirectory, pluginDirectory))
                throw new ArgumentException("StateDirectory must not be inside the plugin directory (vatSys would load staged DLLs).", nameof(options));

            var updater = new Updater(options, plugin, name!, pluginDirectory);

            // During a swap, the new plugin's constructor runs Initialise while the transaction still needs its .old
            // files for rollback. Leave them; the next session cleans up.
            var cleanupSkipped = UpdaterTracker.IsUpdateInProgress;
            if (!cleanupSkipped)
            {
                updater.OldFilesRemaining = DeleteOldFiles(pluginDirectory, name);
                ShadowCopies.DeleteStale(stateDirectory, name!);
            }

            updater._uiContext = SynchronizationContext.Current;

            var snapshot = UpdaterTracker.Register(name!);
            updater.IsRecursiveUpdate = snapshot.IsPostSwap;

            var installed = Manifest.TryLoadUnverified(pluginDirectory);
            updater.InstalledManifestVersion = installed?.Version ?? -1;
            long persisted;
            try { persisted = updater._state.GetHighestVersion(name!); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
            {
                UpdaterLog.Warn(name, "state.read_failed", ex, "Could not read updater state; using the installed manifest as the rollback floor");
                persisted = -1;
            }
            updater.MinimumManifestVersion = Math.Max(persisted, updater.InstalledManifestVersion);

            UpdaterLog.Info(name, "initialise",
                "Registered {Plugin}: installed manifest {InstalledVersion}, rollback floor {MinimumVersion}, post-swap {IsRecursiveUpdate}",
                ("Plugin", name), ("InstalledVersion", updater.InstalledManifestVersion), ("MinimumVersion", updater.MinimumManifestVersion),
                ("IsRecursiveUpdate", updater.IsRecursiveUpdate), ("OldFilesRemaining", updater.OldFilesRemaining), ("OldFileCleanupSkipped", cleanupSkipped),
                ("PluginAssembly", SafeAssemblyVersion(plugin)));

            return updater;
        }

        /// <summary>
        /// Where <paramref name="assembly"/> is installed. Use this instead of <c>Assembly.Location</c> to find files
        /// shipped next to the plugin: after a hot-swap, <c>Location</c> points at the updater's private copy of the DLL
        /// (outside the plugin directory), because .NET Framework can't load a new assembly from a path it already loaded.
        /// For an assembly that wasn't hot-swapped this is just its <c>Location</c>.
        /// </summary>
        public static string GetInstalledLocation(System.Reflection.Assembly assembly)
        {
            if (assembly is null) throw new ArgumentNullException(nameof(assembly));
            string location;
            try { location = assembly.IsDynamic ? "" : assembly.Location; }
            catch (NotSupportedException) { location = ""; }
            return ShadowCopies.ToOriginal(location);
        }

        /// <summary>Remote version from the last successful <see cref="CheckForUpdateAsync"/>, if any.</summary>
        public Version? LatestVersion { get { lock (_gate) return _latestVersion; } }

        /// <summary>Download URL from the last <see cref="CheckForUpdateAsync"/>, if the server supplied one.</summary>
        public string? DownloadUrl { get { lock (_gate) return _downloadUrl; } }

        /// <summary>Largest version-check response accepted.</summary>
        internal const int MaxVersionResponseBytes = 4096;

        private Version? _latestVersion;
        private string? _downloadUrl;

        /// <summary>
        /// Polls <paramref name="url"/> (HTTPS only), which must return <c>VERSION</c> or <c>VERSION#DOWNLOAD_URL</c>,
        /// and returns true when an update should be installed. Returns false when the remote is not newer, when the
        /// remote version previously failed to install, when this session's attempt cap is reached, when an update
        /// loop is detected (we already hot-swapped to a build claiming that version, yet it reports an older one), or
        /// when the plugin directory is not writable (e.g. under Program Files without elevation), so nothing is downloaded.
        /// Network and HTTP errors are thrown (<see cref="System.Net.Http.HttpRequestException"/>, <see cref="OperationCanceledException"/>).
        /// </summary>
        public async Task<bool> CheckForUpdateAsync(string url, Version currentVersion, CancellationToken cancellationToken = default)
        {
            if (currentVersion is null) throw new ArgumentNullException(nameof(currentVersion));

            using var op = UpdaterLog.StartOperation("updater.check_for_update", Name,
                ("url", UpdaterLog.SafeUrl(url)), ("version.current", currentVersion.ToString()));
            try
            {
                var uri = SafeHttp.RequireHttps(url, "Version check URL");

                string body;
                using (var cts = SafeHttp.WithTimeout(_options.HttpTimeout, cancellationToken))
                {
                    body = await SafeHttp.GetStringAsync(uri, MaxVersionResponseBytes, cts.Token).ConfigureAwait(false);
                }

                if (!TryParseVersionResponse(body, out var remote, out var downloadUrl))
                    throw new FormatException("Version check response must be 'VERSION' or 'VERSION#HTTPS_URL'.");

                lock (_gate)
                {
                    _latestVersion = remote;
                    _downloadUrl = downloadUrl;
                }

                var update = ShouldUpdate(currentVersion, remote, out var reason);
                op.SetTag("version.remote", remote.ToString()).SetTag("update.available", update).SetTag("update.reason", reason)
                  .SetTag("download_url.supplied", downloadUrl != null);
                UpdaterLog.Write(reason is "loop_detected" or "not_writable" ? UpdaterLogLevel.Warning : UpdaterLogLevel.Information, Name, "check." + reason,
                    "Version check: current {Current}, remote {Remote}: {Decision}", null,
                    new (string, object?)[] { ("Current", currentVersion.ToString()), ("Remote", remote.ToString()), ("Decision", reason), ("UpdateAvailable", update) });
                return update;
            }
            catch (Exception ex)
            {
                op.Fail(ex);
                UpdaterLog.Warn(Name, "check.failed", ex, "Version check against {Url} failed", ("Url", UpdaterLog.SafeUrl(url)));
                throw;
            }
        }

        /// <summary>The decision part of <see cref="CheckForUpdateAsync"/>. <paramref name="reason"/> is a stable identifier for telemetry.</summary>
        internal bool ShouldUpdate(Version current, Version remote, out string reason)
        {
            if (remote <= current) { reason = "not_newer"; return false; }

            var snapshot = UpdaterTracker.GetSnapshot(Name);

            // Update loop: we already swapped to a build the server called `LastSwappedTo`, but that build
            // reports itself as older than the remote still claims. Installing again would loop forever.
            if (snapshot.LastSwappedTo is { } swappedTo && swappedTo >= remote)
            {
                UpdaterLog.Warn(Name, "check.loop_detected",
                    "Update loop: already hot-swapped to {SwappedTo}, but the running build reports {Current} and the remote still claims {Remote}. Stopping.",
                    ("SwappedTo", swappedTo.ToString()), ("Current", current.ToString()), ("Remote", remote.ToString()));
                RecordFailure(remote);
                reason = "loop_detected";
                return false;
            }

            if (UpdaterTracker.IsFailed(Name, remote)) { reason = "failed_this_session"; return false; }
            try
            {
                if (_state.IsFailed(Name, remote)) { reason = "failed_previously"; return false; }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
            {
                UpdaterLog.Warn(Name, "state.read_failed", ex, "Could not read updater state");
            }

            if (snapshot.AttemptsThisSession >= _options.MaxAttemptsPerSession) { reason = "attempt_limit"; return false; }

            // Installing would be refused anyway, so don't download (again, on every start).
            if (!FileTransaction.IsWritable(PluginDirectory, out var notWritable))
            {
                UpdaterLog.Warn(Name, "check.not_writable", "Plugin directory {Directory} is not writable, so {Remote} can't be installed: {Reason}",
                    ("Directory", PluginDirectory), ("Remote", remote.ToString()), ("Reason", notWritable));
                reason = "not_writable";
                return false;
            }

            reason = "newer";
            return true;
        }

        private static string SafeAssemblyVersion(IPlugin plugin)
        {
            try { return plugin.GetType().Assembly.GetName().Version?.ToString() ?? ""; }
            catch (Exception ex) when (ex is NotSupportedException or System.Security.SecurityException) { return ""; }
        }

        internal static bool TryParseVersionResponse(string body, out Version version, out string? downloadUrl)
        {
            version = new Version();
            downloadUrl = null;
            var text = (body ?? "").Trim().TrimStart('﻿');
            var hash = text.IndexOf('#');
            var versionText = (hash < 0 ? text : text.Substring(0, hash)).Trim();
            if (!Version.TryParse(versionText, out var parsed)) return false;
            version = parsed;

            if (hash >= 0)
            {
                var urlText = text.Substring(hash + 1).Trim();
                if (urlText.Length > 0)
                {
                    if (!Uri.TryCreate(urlText, UriKind.Absolute, out var uri) || !SafeHttp.IsHttps(uri))
                        return false; // a non-HTTPS download URL is an error, not something to silently drop
                    downloadUrl = uri.AbsoluteUri;
                }
            }
            return true;
        }

        /// <summary>
        /// Downloads the update zip (HTTPS only, size-capped) and extracts it into a fresh staging directory that only
        /// this updater writes to, outside any vatSys Plugins directory. If <paramref name="url"/> is null, the URL from
        /// <see cref="CheckForUpdateAsync"/> is used. Counts toward the per-session attempt cap. Replaces any previous
        /// staged update and clears <see cref="IsVerified"/>.
        /// </summary>
        public async Task DownloadAndExtractAsync(string? url = null, CancellationToken cancellationToken = default)
        {
            var effectiveUrl = url ?? DownloadUrl;
            using var op = UpdaterLog.StartOperation("updater.download", Name, ("url", UpdaterLog.SafeUrl(effectiveUrl)));
            try
            {
                await DownloadAndExtractCoreAsync(effectiveUrl, op, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                op.Fail(ex).SetTag("failure.kind", ex switch
                {
                    InvalidDataException => "invalid_archive_or_size",
                    System.Net.Http.HttpRequestException => "http",
                    OperationCanceledException => "cancelled",
                    InvalidOperationException => "precondition",
                    ArgumentException => "bad_url",
                    _ => "io",
                });
                UpdaterLog.Warn(Name, "download.failed", ex, "Download of {Url} failed", ("Url", UpdaterLog.SafeUrl(effectiveUrl)));
                throw;
            }
        }

        private async Task DownloadAndExtractCoreAsync(string? effectiveUrl, UpdaterLog.Operation op, CancellationToken cancellationToken)
        {
            var uri = SafeHttp.RequireHttps(effectiveUrl
                ?? throw new InvalidOperationException("No download URL: pass one, or call CheckForUpdateAsync against a server that supplies one."),
                "Download URL");

            var attempt = UpdaterTracker.RecordAttempt(Name);
            op.SetTag("attempt", attempt).SetTag("attempt.limit", _options.MaxAttemptsPerSession);
            if (attempt > _options.MaxAttemptsPerSession)
                throw new InvalidOperationException($"Update attempt limit ({_options.MaxAttemptsPerSession}) reached for {Name} this session.");

            var pluginStagingRoot = Path.Combine(Path.GetFullPath(_options.StateDirectory), "staging", SafeDirectoryName(Name));
            Directory.CreateDirectory(pluginStagingRoot);
            DeleteStaleStaging(pluginStagingRoot);

            var id = Guid.NewGuid().ToString("N");
            var zipPath = Path.Combine(pluginStagingRoot, id + ".zip");
            var extractDir = Path.Combine(pluginStagingRoot, id);

            try
            {
                using (var cts = SafeHttp.WithTimeout(_options.HttpTimeout, cancellationToken))
                {
                    await SafeHttp.DownloadToFileAsync(uri, zipPath, _options.MaxDownloadBytes, cts.Token).ConfigureAwait(false);
                }
                op.SetTag("download.bytes", new FileInfo(zipPath).Length);

                await Task.Run(() => SafeZip.Extract(zipPath, extractDir, _options.MaxExtractedBytes, cancellationToken: cancellationToken), cancellationToken)
                    .ConfigureAwait(false);

                var files = Directory.GetFiles(extractDir, "*", SearchOption.AllDirectories);
                op.SetTag("extract.files", files.Length).SetTag("extract.bytes", files.Sum(f => new FileInfo(f).Length));
                UpdaterLog.Info(Name, "download.completed", "Downloaded and extracted {Files} file(s) from {Url} (attempt {Attempt})",
                    ("Files", files.Length), ("Url", UpdaterLog.SafeUrl(uri)), ("Attempt", attempt));
            }
            catch
            {
                TryDeleteDirectory(extractDir);
                throw;
            }
            finally
            {
                TryDeleteFile(zipPath);
            }

            string? previous;
            lock (_gate)
            {
                previous = _stagingIsPrivate ? _stagingDirectory : null;
                _stagingDirectory = extractDir;
                _stagingIsPrivate = true;
                _verifiedManifest = null;
            }
            if (previous != null) TryDeleteDirectory(previous);
        }

        /// <summary>Removes this plugin's staged update, if it was downloaded by the updater (registered folders are left alone).</summary>
        public void DiscardStaged()
        {
            string? dir;
            lock (_gate)
            {
                dir = _stagingIsPrivate ? _stagingDirectory : null;
                _stagingDirectory = null;
                _stagingIsPrivate = false;
                _verifiedManifest = null;
            }
            if (dir != null) TryDeleteDirectory(dir);
        }

        private void RecordFailure(Version remote)
        {
            UpdaterTracker.RecordFailure(Name, remote);
            try { _state.RecordFailure(Name, remote); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
            {
                UpdaterLog.Warn(Name, "state.write_failed", ex, "Could not persist the failure of {Remote}", ("Remote", remote.ToString()));
                return;
            }
            UpdaterLog.Info(Name, "update.version_marked_failed", "Version {Remote} marked as failed; it won't be offered again",
                ("Remote", remote.ToString()));
        }

        /// <summary>Leftovers from crashed or abandoned sessions. Age-gated so a concurrent vatSys instance isn't disturbed.</summary>
        private static void DeleteStaleStaging(string pluginStagingRoot)
        {
            try
            {
                var cutoff = DateTime.UtcNow - TimeSpan.FromHours(1);
                foreach (var d in Directory.GetDirectories(pluginStagingRoot))
                    if (Directory.GetCreationTimeUtc(d) < cutoff) TryDeleteDirectory(d);
                foreach (var f in Directory.GetFiles(pluginStagingRoot, "*.zip"))
                    if (File.GetCreationTimeUtc(f) < cutoff) TryDeleteFile(f);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        internal static string SafeDirectoryName(string name)
        {
            var chars = name.ToCharArray();
            var invalid = Path.GetInvalidFileNameChars();
            for (var i = 0; i < chars.Length; i++)
                if (Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '_';
            var result = new string(chars).TrimEnd('.', ' ');
            return result.Length == 0 || result == "." || result == ".." ? "_" : result;
        }

        private static void TryDeleteDirectory(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void TryDeleteFile(string file)
        {
            try { if (File.Exists(file)) File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>
        /// Dev only: use an already-extracted folder (e.g. a local build output) as the staged update.
        /// The folder is not private to the updater, so files are re-hashed while being copied in, and
        /// TryHotswap will still require either <see cref="VerifyIntegrityAsync"/> or its explicit dev override.
        /// </summary>
        public void RegisterFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) throw new ArgumentException("Folder is required.", nameof(folder));
            var full = Path.GetFullPath(folder);
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException(full);
            if (IsUnder(full, PluginDirectory) || IsUnder(PluginDirectory, full))
                throw new ArgumentException("The staged folder must not overlap the plugin directory.", nameof(folder));

            lock (_gate)
            {
                _stagingDirectory = full;
                _stagingIsPrivate = false;
                _verifiedManifest = null;
            }
        }

        /// <summary>
        /// Verifies the staged update: the detached ECDSA P-256 signature over manifest.json, the plugin name,
        /// anti-rollback (version ≥ highest seen), that every staged file is listed, and every file hash.
        /// Throws <see cref="IntegrityException"/> on failure; the update must then be discarded.
        /// </summary>
        /// <param name="publicKey">Base64 raw P-256 point (X||Y, 64 bytes), as printed by the signing tool.</param>
        public async Task VerifyIntegrityAsync(string publicKey, CancellationToken cancellationToken = default)
        {
            string staging;
            bool isPrivate;
            lock (_gate)
            {
                staging = _stagingDirectory ?? throw new InvalidOperationException("Nothing is staged: call DownloadAndExtractAsync or RegisterFolder first.");
                isPrivate = _stagingIsPrivate;
                _verifiedManifest = null;
            }

            using var op = UpdaterLog.StartOperation("updater.verify", Name,
                ("staging.kind", isPrivate ? "downloaded" : "registered_folder"), ("version.minimum", MinimumManifestVersion));
            try
            {
                var manifest = await Task.Run(() =>
                {
                    using var key = PublicKey.Import(publicKey);
                    return ManifestVerifier.Verify(staging, key, Name, MinimumManifestVersion, cancellationToken);
                }, cancellationToken).ConfigureAwait(false);

                lock (_gate)
                {
                    // Only mark verified if the staging directory hasn't been swapped out meanwhile.
                    if (string.Equals(_stagingDirectory, staging, StringComparison.OrdinalIgnoreCase))
                        _verifiedManifest = manifest;
                }

                op.SetTag("manifest.version", manifest.Version).SetTag("manifest.files", manifest.Files.Count);
                UpdaterLog.Info(Name, "verify.passed", "Update verified: manifest version {ManifestVersion}, {Files} file(s)",
                    ("ManifestVersion", manifest.Version), ("Files", manifest.Files.Count));
            }
            catch (IntegrityException ex)
            {
                op.Fail(ex).SetTag("integrity.failure", ex.Failure.ToString());
                UpdaterLog.Error(Name, "verify.failed", ex, "Update REJECTED by integrity check ({Failure}): {Reason}",
                    ("Failure", ex.Failure.ToString()), ("Reason", ex.Message));
                throw;
            }
            catch (Exception ex)
            {
                op.Fail(ex);
                UpdaterLog.Warn(Name, "verify.error", ex, "Integrity check could not run");
                throw;
            }
        }

        /// <summary>
        /// Deletes every <c>*.&lt;14 digits&gt;.old</c> file under <paramref name="pluginDirectory"/>.
        /// Each delete is attempted separately; locked files (e.g. a DLL still mapped by this or another vatSys) are
        /// skipped and retried next session. Returns how many could not be deleted.
        /// </summary>
        internal static int DeleteOldFiles(string pluginDirectory, string? plugin = null)
        {
            var remaining = 0;
            var deleted = 0;
            string[] candidates;
            try
            {
                candidates = Directory.GetFiles(pluginDirectory, "*.old", SearchOption.AllDirectories);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                UpdaterLog.Warn(plugin, "cleanup.scan_failed", ex, "Could not scan for old files");
                return 0;
            }

            foreach (var file in candidates)
            {
                if (!OldFilePattern.IsMatch(Path.GetFileName(file))) continue;
                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    remaining++; // locked or in use: normal
                }
            }

            if (deleted + remaining > 0)
                UpdaterLog.Debug(plugin, "cleanup.old_files", "Deleted {Deleted} old file(s); {Remaining} still locked",
                    ("Deleted", deleted), ("Remaining", remaining));
            return remaining;
        }

        /// <summary>Name for a file renamed aside during a swap, e.g. <c>GUI.dll.20261130093000.old</c>.</summary>
        internal static string OldFileName(string path, DateTime utcNow) =>
            path + "." + utcNow.ToUniversalTime().ToString(OldFileTimestampFormat, System.Globalization.CultureInfo.InvariantCulture) + ".old";

        internal Manifest? VerifiedManifest { get { lock (_gate) return _verifiedManifest; } }

        internal bool StagingIsPrivate { get { lock (_gate) return _stagingIsPrivate; } }

        internal UpdaterOptions Options => _options;

        internal StateStore State => _state;

        private static bool IsUnder(string path, string directory)
        {
            var dir = Path.GetFullPath(directory).TrimEnd('\\', '/') + "\\";
            var full = Path.GetFullPath(path).TrimEnd('\\', '/') + "\\";
            return full.StartsWith(dir, StringComparison.OrdinalIgnoreCase);
        }
    }
}
