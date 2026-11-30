using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using MaxRumsey.PluginUpdater.Integrity;

namespace MaxRumsey.PluginUpdater.Tool
{
    internal static class Program
    {
        private const string Usage = """
            plugin-sign: offline manifest signing for MaxRumsey.PluginUpdater

              keygen  --out <dir>
                  Creates <dir>/private.pem (keep offline!) and <dir>/public.txt (embed in the plugin).

              pubkey  --key <private.pem>
                  Prints the embeddable public key for an existing private key.

              sign    <release-dir> --name <plugin> --version <int> --key <private.pem>
                  Hashes every file in <release-dir>, writes manifest.json and manifest.sig into it,
                  then re-verifies the result. Zip the directory contents afterwards.

              verify  <release-dir> --name <plugin> --pub <base64> [--min-version <int>]
                  Runs the same verification the plugin runs.
            """;

        private static int Main(string[] args)
        {
            try
            {
                if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
                {
                    Console.WriteLine(Usage);
                    return args.Length == 0 ? 1 : 0;
                }

                var (positional, flags) = Parse(args[1..]);
                switch (args[0])
                {
                    case "keygen": return KeyGen(Require(flags, "out"));
                    case "pubkey": return PubKey(Require(flags, "key"));
                    case "sign":
                        return Sign(Single(positional), Require(flags, "name"), ParseLong(Require(flags, "version")), Require(flags, "key"));
                    case "verify":
                        return Verify(Single(positional), Require(flags, "name"), Require(flags, "pub"),
                            flags.TryGetValue("min-version", out var mv) ? ParseLong(mv) : -1);
                    default:
                        Console.Error.WriteLine($"Unknown command '{args[0]}'.\n\n{Usage}");
                        return 1;
                }
            }
            catch (UsageException ex)
            {
                Console.Error.WriteLine(ex.Message + "\n\n" + Usage);
                return 1;
            }
            catch (IntegrityException ex)
            {
                Console.Error.WriteLine($"FAILED ({ex.Failure}): {ex.Message}");
                return 2;
            }
        }

        private static int KeyGen(string outDir)
        {
            Directory.CreateDirectory(outDir);
            var privatePath = Path.Combine(outDir, "private.pem");
            var publicPath = Path.Combine(outDir, "public.txt");
            if (File.Exists(privatePath) || File.Exists(publicPath))
            {
                Console.Error.WriteLine($"Refusing to overwrite existing keys in {Path.GetFullPath(outDir)}.");
                return 1;
            }

            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            File.WriteAllText(privatePath, key.ExportPkcs8PrivateKeyPem());
            var pub = PublicKey.Export(key);
            File.WriteAllText(publicPath, pub + Environment.NewLine);

            Console.WriteLine($"Private key: {Path.GetFullPath(privatePath)}  (keep OFFLINE, never commit)");
            Console.WriteLine($"Public key:  {pub}");
            return 0;
        }

        private static int PubKey(string keyPath)
        {
            using var key = LoadPrivateKey(keyPath);
            Console.WriteLine(PublicKey.Export(key));
            return 0;
        }

        private static int Sign(string dir, string name, long version, string keyPath)
        {
            if (!Directory.Exists(dir)) throw new UsageException($"Directory not found: {dir}");
            using var key = LoadPrivateKey(keyPath);

            var manifest = Manifest.Build(dir, name, version);
            var json = manifest.ToJsonBytes();
            var sig = ManifestVerifier.Sign(json, key);

            File.WriteAllBytes(Path.Combine(dir, Manifest.FileName), json);
            File.WriteAllText(Path.Combine(dir, Manifest.SignatureFileName), sig);

            // Prove the output verifies exactly as the plugin will check it.
            using var pub = PublicKey.Import(PublicKey.Export(key));
            ManifestVerifier.Verify(dir, pub, name, version);

            Console.WriteLine($"Signed '{name}' v{version}: {manifest.Files.Count} file(s).");
            foreach (var f in manifest.Files.Keys) Console.WriteLine("  " + f);
            return 0;
        }

        private static int Verify(string dir, string name, string pub, long minVersion)
        {
            using var key = PublicKey.Import(pub);
            var manifest = ManifestVerifier.Verify(dir, key, name, minVersion);
            Console.WriteLine($"OK: '{manifest.Name}' v{manifest.Version}, {manifest.Files.Count} file(s).");
            return 0;
        }

        private static ECDsa LoadPrivateKey(string path)
        {
            if (!File.Exists(path)) throw new UsageException($"Key not found: {path}");
            var key = ECDsa.Create();
            key.ImportFromPem(File.ReadAllText(path));
            if (key.KeySize != 256)
            {
                key.Dispose();
                throw new UsageException("Key must be ECDSA P-256.");
            }
            return key;
        }

        private static (List<string> Positional, Dictionary<string, string> Flags) Parse(string[] args)
        {
            var positional = new List<string>();
            var flags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i].StartsWith("--", StringComparison.Ordinal))
                {
                    if (i + 1 >= args.Length) throw new UsageException($"Missing value for {args[i]}.");
                    flags[args[i][2..]] = args[++i];
                }
                else positional.Add(args[i]);
            }
            return (positional, flags);
        }

        private static string Require(Dictionary<string, string> flags, string name) =>
            flags.TryGetValue(name, out var v) ? v : throw new UsageException($"--{name} is required.");

        private static string Single(List<string> positional) =>
            positional.Count == 1 ? positional[0] : throw new UsageException("Expected exactly one directory argument.");

        private static long ParseLong(string s) =>
            long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : throw new UsageException($"'{s}' is not a non-negative integer.");

        private sealed class UsageException(string message) : Exception(message);
    }
}
