using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using MaxRumsey.PluginUpdater.Integrity;

namespace MaxRumsey.PluginUpdater.Hotswap
{
    internal enum FileKind { Other, Managed, Native }

    internal sealed class FileChange
    {
        public string RelativePath = "";
        public string StagedPath = "";
        public string Hash = "";
        public FileKind Kind;
        public AssemblyName? AssemblyName;

        /// <summary>Managed DLL to LoadFile after copying (false for Updater.dll and unchanged files).</summary>
        public bool Load;
    }

    /// <summary>What a loaded assembly looks like, decoupled from <see cref="Assembly"/> for testing.</summary>
    internal readonly struct LoadedAssembly(string name, string fullName, string location, IReadOnlyList<string> references, bool fromGac = false)
    {
        public string Name { get; } = name;
        public string FullName { get; } = fullName;
        public string Location { get; } = location;
        public IReadOnlyList<string> ReferenceNames { get; } = references;

        /// <summary>Loaded from the Global Assembly Cache (framework assemblies such as System.ValueTuple).</summary>
        public bool FromGac { get; } = fromGac;

        public static LoadedAssembly From(Assembly a)
        {
            string location;
            try { location = a.IsDynamic ? "" : a.Location; }
            catch (NotSupportedException) { location = ""; }

            // A hot-swapped assembly counts as loaded from the plugin directory, not from its private copy.
            location = ShadowCopies.ToOriginal(location);

            IReadOnlyList<string> refs;
            try { refs = a.GetReferencedAssemblies().Select(r => r.Name ?? "").ToList(); }
            catch (Exception ex) when (ex is NotSupportedException or FileNotFoundException) { refs = Array.Empty<string>(); }

            bool gac;
            try { gac = !a.IsDynamic && a.GlobalAssemblyCache; }
            catch (NotSupportedException) { gac = false; }

            return new LoadedAssembly(a.GetName().Name ?? "", a.FullName ?? "", location, refs, gac);
        }
    }

    /// <summary>
    /// Decides what a swap does, before anything is touched: which files change, which are removed, which assemblies get
    /// loaded, and whether the update can be applied live at all (<see cref="RestartReasons"/>).
    /// </summary>
    internal sealed class SwapPlan
    {
        public const string UpdaterAssemblyName = "MaxRumsey.PluginUpdater";
        public const string TelemetryAssemblyName = "MaxRumsey.PluginUpdater.OpenTelemetry";

        /// <summary>Fixed-version, process-wide assemblies: copied for the next start, never loaded live (the first copy loaded serves every plugin).</summary>
        public static bool IsNeverLoaded(string? assemblyName) =>
            string.Equals(assemblyName, UpdaterAssemblyName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(assemblyName, TelemetryAssemblyName, StringComparison.OrdinalIgnoreCase);

        public List<FileChange> Changes { get; } = new();

        /// <summary>Files from the installed release that the new release no longer ships.</summary>
        public List<string> Removals { get; } = new();

        /// <summary>Non-empty means the swap can't be done live; files may still be installed for the next start.</summary>
        public List<string> RestartReasons { get; } = new();

        public bool HasManagedChanges => Changes.Any(c => c.Load);

        public static SwapPlan Create(
            string pluginDirectory,
            string stagingDirectory,
            Manifest newManifest,
            Manifest? installedManifest,
            string pluginAssemblyLocation,
            IReadOnlyList<LoadedAssembly> loadedAssemblies,
            ISet<string> loadedNativeModuleFileNames)
        {
            var plan = new SwapPlan();
            var pluginDir = Path.GetFullPath(pluginDirectory);

            foreach (var kv in newManifest.Files.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                var target = Manifest.ToFullPath(pluginDir, kv.Key);
                if (File.Exists(target) && string.Equals(Hashing.Sha256HexFile(target), kv.Value, StringComparison.Ordinal))
                    continue; // unchanged on disk

                var change = new FileChange
                {
                    RelativePath = kv.Key,
                    StagedPath = Manifest.ToFullPath(stagingDirectory, kv.Key),
                    Hash = kv.Value,
                    Kind = FileKind.Other,
                };

                var ext = Path.GetExtension(kv.Key);
                if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        change.AssemblyName = AssemblyName.GetAssemblyName(change.StagedPath);
                        change.Kind = FileKind.Managed;
                    }
                    catch (BadImageFormatException)
                    {
                        change.Kind = FileKind.Native;
                    }
                }

                switch (change.Kind)
                {
                    case FileKind.Native:
                        if (loadedNativeModuleFileNames.Contains(Path.GetFileName(kv.Key)))
                            plan.RestartReasons.Add($"Native library '{kv.Key}' changed and is already loaded.");
                        break;

                    case FileKind.Managed:
                        ClassifyManaged(plan, change, pluginDir, loadedAssemblies);
                        break;
                }

                plan.Changes.Add(change);
            }

            if (installedManifest != null)
            {
                foreach (var old in installedManifest.Files.Keys)
                {
                    if (!newManifest.Files.ContainsKey(old) && File.Exists(Manifest.ToFullPath(pluginDir, old)))
                        plan.Removals.Add(old);
                }
            }

            // Assemblies are only reloadable as a set: an unchanged assembly loaded from the plugin dir that references a
            // changed one would stay bound to the old copy, and it can't be reloaded itself (same identity).
            var changedNames = new HashSet<string>(plan.Changes.Where(c => c.Load).Select(c => c.AssemblyName!.Name!), StringComparer.OrdinalIgnoreCase);
            if (changedNames.Count > 0)
            {
                foreach (var a in loadedAssemblies.Where(a => IsUnder(a.Location, pluginDir) && !changedNames.Contains(a.Name)))
                {
                    var stale = a.ReferenceNames.FirstOrDefault(changedNames.Contains);
                    if (stale != null)
                        plan.RestartReasons.Add($"'{a.Name}' is unchanged but references changed '{stale}'; give it a new AssemblyVersion too.");
                }

                // The plugin's own assembly must be among those reloaded, or the new code never runs.
                var pluginTarget = Path.GetFullPath(pluginAssemblyLocation);
                if (!plan.Changes.Any(c => c.Load && string.Equals(Manifest.ToFullPath(pluginDir, c.RelativePath), pluginTarget, StringComparison.OrdinalIgnoreCase)))
                    plan.RestartReasons.Add($"Dependencies changed but the plugin assembly '{Path.GetFileName(pluginTarget)}' did not get a new AssemblyVersion.");
            }

            return plan;
        }

        private static void ClassifyManaged(SwapPlan plan, FileChange change, string pluginDir, IReadOnlyList<LoadedAssembly> loaded)
        {
            var name = change.AssemblyName!;
            if (IsNeverLoaded(name.Name))
                return; // copied, never loaded: the first-loaded copy serves every plugin this session

            var sameName = loaded.Where(a => string.Equals(a.Name, name.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            var ours = sameName.Where(a => IsUnder(a.Location, pluginDir)).ToList();
            var outside = sameName.Where(a => !IsUnder(a.Location, pluginDir)).ToList();
            bool SameIdentity(LoadedAssembly a) => string.Equals(a.FullName, name.FullName, StringComparison.OrdinalIgnoreCase);

            // 1. Our own copy with this exact identity is in use: .NET would hand back the old code.
            if (ours.Any(SameIdentity))
            {
                plan.RestartReasons.Add($"'{change.RelativePath}' changed but kept AssemblyVersion {name.Version}; .NET would return the old assembly. Bump AssemblyVersion.");
                return;
            }

            // 2. This exact identity is already served from elsewhere (vatSys bin, another plugin): that copy keeps
            //    serving it now and after a restart, so the file only needs to be installed.
            if (outside.Any(SameIdentity))
                return;

            // 3. Framework unification: the plugin's copy isn't in use because the runtime binds the GAC copy instead
            //    (e.g. System.ValueTuple 4.0.3.0 → GAC 4.0.0.0 on .NET 4.7+). It never wins, so just install it.
            if (ours.Count == 0 && outside.Any(a => a.FromGac && SameToken(a.FullName, name)))
                return;

            // 4. A new identity: LoadFile it side by side; PluginBridge's resolver serves it by exact full name.
            change.Load = true;
        }

        private static bool SameToken(string loadedFullName, AssemblyName candidate)
        {
            byte[]? a;
            try { a = new AssemblyName(loadedFullName).GetPublicKeyToken(); }
            catch (Exception ex) when (ex is ArgumentException or FileLoadException) { return false; }
            var b = candidate.GetPublicKeyToken();
            return a is { Length: > 0 } && b is { Length: > 0 } && a.SequenceEqual(b);
        }

        private static bool IsUnder(string path, string directory)
        {
            if (string.IsNullOrEmpty(path)) return false;
            var dir = directory.TrimEnd('\\', '/') + "\\";
            return Path.GetFullPath(path).StartsWith(dir, StringComparison.OrdinalIgnoreCase);
        }
    }
}
