using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using MaxRumsey.PluginUpdater.Integrity;

namespace MaxRumsey.PluginUpdater.IO
{
    /// <summary>
    /// Zip extraction that cannot write outside its destination (Zip Slip), and caps entry count and the
    /// actual number of bytes written (zip bombs: the declared entry sizes are not trusted).
    /// </summary>
    internal static class SafeZip
    {
        public const int DefaultMaxEntries = 10_000;

        public static void Extract(string zipPath, string destination, long maxTotalBytes, int maxEntries = DefaultMaxEntries, CancellationToken cancellationToken = default)
        {
            var root = Path.GetFullPath(destination).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(root);

            using var archive = ZipFile.OpenRead(zipPath);
            if (archive.Entries.Count > maxEntries)
                throw new InvalidDataException($"Update archive has {archive.Entries.Count} entries (limit {maxEntries}).");

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            var buffer = new byte[81920];

            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Windows-made zips sometimes use '\'; normalise, then apply the same rules as manifest paths.
                var name = entry.FullName.Replace('\\', '/');
                var isDirectory = name.EndsWith("/", StringComparison.Ordinal);
                name = name.TrimEnd('/');
                if (name.Length == 0) continue;

                if (!Manifest.IsSafeRelativePath(name, out var why))
                    throw new InvalidDataException($"Unsafe path in update archive '{entry.FullName}': {why}.");

                string target;
                try { target = Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar))); }
                catch (Exception ex) when (ex is NotSupportedException or ArgumentException or PathTooLongException)
                {
                    throw new InvalidDataException($"Unsafe path in update archive '{entry.FullName}'.", ex);
                }
                // Belt and braces: the resolved path must still be inside the destination.
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Update archive entry escapes the destination: '{entry.FullName}'.");

                if (isDirectory)
                {
                    Directory.CreateDirectory(target);
                    continue;
                }

                if (!seen.Add(name))
                    throw new InvalidDataException($"Duplicate entry in update archive: '{entry.FullName}'.");

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var input = entry.Open();
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                int n;
                while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += n;
                    if (total > maxTotalBytes)
                        throw new InvalidDataException($"Update archive expands beyond {maxTotalBytes} bytes.");
                    output.Write(buffer, 0, n);
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
        }
    }
}
