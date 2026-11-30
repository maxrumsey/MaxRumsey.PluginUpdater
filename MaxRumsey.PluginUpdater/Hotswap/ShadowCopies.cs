using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using MaxRumsey.PluginUpdater.Integrity;

namespace MaxRumsey.PluginUpdater.Hotswap
{
    /// <summary>
    /// Private copies of the assemblies a hot-swap loads, one fresh directory per swap.
    /// <para>
    /// .NET Framework caches loaded images by path for the life of the process, and an assembly can never be unloaded.
    /// So <c>Assembly.LoadFile</c> on a plugin-directory path that vatSys already loaded returns the OLD assembly, even
    /// after the file on disk was replaced. Loading each swap from a path the process has never seen avoids that.
    /// </para>
    /// <para>
    /// The copies live under <see cref="UpdaterOptions.StateDirectory"/>, never under the vatSys profile, because vatSys
    /// loads every *.dll it finds there recursively. The plugin directory still gets the new files, so the next start
    /// loads them from there as usual. A hot-swapped assembly's <c>Location</c> points at its copy:
    /// <see cref="ToOriginal"/> (public as <see cref="Updater.GetInstalledLocation"/>) maps it back.
    /// </para>
    /// </summary>
    internal static class ShadowCopies
    {
        /// <summary>Subdirectory of the state directory that holds the copies.</summary>
        public const string DirectoryName = "loaded";

        // Copies made this session must not be deleted by another updater instance's cleanup while in use.
        private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(1);

        // Copy path → installed path. Process-wide (one Updater.dll per process, see UpdaterTracker).
        private static readonly ConcurrentDictionary<string, string> Originals = new(StringComparer.OrdinalIgnoreCase);

        public static string RootFor(string stateDirectory, string pluginName) =>
            Path.Combine(Path.GetFullPath(stateDirectory), DirectoryName, Updater.SafeDirectoryName(pluginName));

        /// <summary>
        /// Copies each installed file into a new directory (keeping relative paths), re-hashing the bytes against
        /// <c>Hash</c>, and records the mapping back to the installed path. Returns the copies' paths, in order.
        /// On failure nothing is recorded and the new directory is removed.
        /// </summary>
        public static List<string> Create(string stateDirectory, string pluginName,
            IEnumerable<(string InstalledPath, string RelativePath, string Hash)> files)
        {
            var dir = Path.Combine(RootFor(stateDirectory, pluginName),
                DateTime.UtcNow.ToString(Updater.OldFileTimestampFormat, System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));

            var result = new List<(string Copy, string Installed)>();
            try
            {
                foreach (var (installed, relative, hash) in files)
                {
                    var copy = Manifest.ToFullPath(dir, relative);
                    CopyVerified(installed, copy, hash, relative);
                    result.Add((copy, Path.GetFullPath(installed)));
                }
            }
            catch
            {
                TryDeleteDirectory(dir);
                throw;
            }

            foreach (var (copy, installed) in result) Originals[copy] = installed;
            return result.Select(r => r.Copy).ToList();
        }

        /// <summary>The installed path for a hot-swapped assembly's copy; any other path is returned unchanged.</summary>
        public static string ToOriginal(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
            return Originals.TryGetValue(full, out var original) ? original : path;
        }

        /// <summary>Directories that copies were made from: where a copy's not-yet-loaded dependencies live.</summary>
        public static IReadOnlyList<string> OriginalDirectories() =>
            Originals.Values.Select(Path.GetDirectoryName).Where(d => d != null).Distinct(StringComparer.OrdinalIgnoreCase).ToList()!;

        /// <summary>
        /// Deletes copies left by earlier sessions. Copies still loaded (this process or another vatSys) are locked and
        /// skipped; recent ones are left alone so a concurrent swap between copying and loading isn't disturbed.
        /// </summary>
        public static void DeleteStale(string stateDirectory, string pluginName)
        {
            var root = RootFor(stateDirectory, pluginName);
            try
            {
                if (!Directory.Exists(root)) return;
                var cutoff = DateTime.UtcNow - StaleAfter;
                var inUse = new HashSet<string>(Originals.Keys.Select(k => Path.GetDirectoryName(k)!), StringComparer.OrdinalIgnoreCase);
                foreach (var d in Directory.GetDirectories(root))
                {
                    if (inUse.Any(u => IsUnder(u, d))) continue;
                    if (Directory.GetCreationTimeUtc(d) < cutoff) TryDeleteDirectory(d);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        private static void CopyVerified(string source, string target, string expectedSha256, string relativePath)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string actual;
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan))
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920))
            using (var sha = SHA256.Create())
            {
                var buffer = new byte[81920];
                int n;
                while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    sha.TransformBlock(buffer, 0, n, null, 0);
                    output.Write(buffer, 0, n);
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                actual = Hashing.ToHex(sha.Hash!);
            }

            if (!string.Equals(actual, expectedSha256, StringComparison.Ordinal))
                throw new IntegrityException(IntegrityFailure.HashMismatch, $"'{relativePath}' changed between install and load.");
        }

        private static bool IsUnder(string path, string directory)
        {
            var dir = Path.GetFullPath(directory).TrimEnd('\\', '/') + "\\";
            var full = Path.GetFullPath(path).TrimEnd('\\', '/') + "\\";
            return full.StartsWith(dir, StringComparison.OrdinalIgnoreCase);
        }

        private static void TryDeleteDirectory(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
