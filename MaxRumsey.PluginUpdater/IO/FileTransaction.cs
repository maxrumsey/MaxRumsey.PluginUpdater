using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using MaxRumsey.PluginUpdater.Diagnostics;
using MaxRumsey.PluginUpdater.Integrity;

namespace MaxRumsey.PluginUpdater.IO
{
    /// <summary>
    /// Journalled file replacement inside the plugin directory. Existing files are renamed aside to
    /// <c>&lt;file&gt;.&lt;yyyyMMddHHmmss&gt;.old</c> (renaming works even for loaded DLLs), then new files are copied in
    /// and re-hashed while copying, which closes the gap between verifying and copying.
    /// <see cref="Rollback"/> deletes what was copied in and renames everything back, in reverse order.
    /// </summary>
    internal sealed class FileTransaction
    {
        private readonly string _root;
        private readonly DateTime _stampUtc;
        private readonly string? _plugin;
        private readonly List<(string Original, string Aside)> _renamed = new();
        private readonly List<string> _created = new();

        public FileTransaction(string root, DateTime stampUtc, string? plugin = null)
        {
            _root = Path.GetFullPath(root);
            _stampUtc = stampUtc;
            _plugin = plugin;
        }

        public IReadOnlyList<(string Original, string Aside)> Renamed => _renamed;

        public IReadOnlyList<string> Created => _created;

        /// <summary>Renames <paramref name="relativePath"/> aside if it exists. Returns true if it was renamed.</summary>
        public bool RenameAside(string relativePath)
        {
            var original = Manifest.ToFullPath(_root, relativePath);
            if (!File.Exists(original)) return false;

            var aside = Updater.OldFileName(original, _stampUtc);
            for (var i = 1; File.Exists(aside); i++)
                aside = Updater.OldFileName(original, _stampUtc.AddSeconds(i)); // two swaps in one second

            File.Move(original, aside);
            _renamed.Add((original, aside));
            return true;
        }

        /// <summary>
        /// Copies <paramref name="source"/> to <paramref name="relativePath"/> (which must not exist: rename it aside first),
        /// hashing the bytes as they are written. Throws <see cref="IntegrityException"/> if they don't match.
        /// </summary>
        public void CopyIn(string source, string relativePath, string expectedSha256)
        {
            var target = Manifest.ToFullPath(_root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
            FileStream output;
            output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920);
            _created.Add(target);

            string actual;
            using (output)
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
                throw new IntegrityException(IntegrityFailure.HashMismatch, $"'{relativePath}' changed between verification and install.");
        }

        /// <summary>Best effort: undoes everything. Returns the problems it could not fix (empty = fully rolled back).</summary>
        public List<string> Rollback()
        {
            var problems = new List<string>();
            int createdCount = _created.Count, renamedCount = _renamed.Count;
            for (var i = _created.Count - 1; i >= 0; i--)
            {
                try { if (File.Exists(_created[i])) File.Delete(_created[i]); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    problems.Add($"Could not remove new file '{_created[i]}': {ex.Message}");
                }
            }
            _created.Clear();

            for (var i = _renamed.Count - 1; i >= 0; i--)
            {
                var (original, aside) = _renamed[i];
                try
                {
                    if (File.Exists(original)) File.Delete(original);
                    File.Move(aside, original);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    problems.Add($"Could not restore '{original}' from '{aside}': {ex.Message}");
                }
            }
            _renamed.Clear();

            if (problems.Count == 0)
                UpdaterLog.Info(_plugin, "rollback.completed", "Rolled back: removed {Created} new file(s), restored {Renamed} file(s)",
                    ("Created", createdCount), ("Renamed", renamedCount));
            else
                UpdaterLog.Error(_plugin, "rollback.incomplete", null, "Rollback INCOMPLETE: {ProblemCount} problem(s)",
                    ("ProblemCount", problems.Count), ("Problems", ToSafe(problems)));
            return problems;
        }

        /// <summary>Problems name absolute paths (they contain the Windows user name); strip the plugin root for telemetry.</summary>
        private string[] ToSafe(List<string> problems)
        {
            var prefix = _root.TrimEnd('\\', '/') + "\\";
            var result = new string[problems.Count];
            for (var i = 0; i < problems.Count; i++) result[i] = problems[i].Replace(prefix, "");
            return result;
        }

        /// <summary>Checks the directory accepts new files (it may be under Program Files).</summary>
        public static bool IsWritable(string directory, out string? reason)
        {
            reason = null;
            try
            {
                var probe = Path.Combine(directory, ".updater-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                reason = ex.Message;
                return false;
            }
        }
    }
}
