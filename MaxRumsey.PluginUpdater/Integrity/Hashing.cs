using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MaxRumsey.PluginUpdater.Integrity
{
    // Shared with MaxRumsey.PluginUpdater.Tool (linked source): keep it compatible with both net481 and net8.
    internal static class Hashing
    {
        public static string Sha256Hex(Stream stream)
        {
            using var sha = SHA256.Create();
            return ToHex(sha.ComputeHash(stream));
        }

        public static string Sha256HexFile(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
            return Sha256Hex(fs);
        }

        public static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        public static bool IsSha256Hex(string? value)
        {
            if (value is null || value.Length != 64) return false;
            foreach (var c in value)
            {
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            return true;
        }
    }
}
