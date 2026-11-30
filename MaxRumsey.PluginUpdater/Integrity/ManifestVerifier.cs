using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace MaxRumsey.PluginUpdater.Integrity
{
    /// <summary>
    /// Verifies a staged update directory against its detached-signed manifest.
    /// Shared with MaxRumsey.PluginUpdater.Tool (linked source).
    /// </summary>
    internal static class ManifestVerifier
    {
        public const int SignatureSize = 64; // IEEE P1363 r||s for P-256

        /// <summary>
        /// Rejects: missing/bad signature, a malformed manifest, a name mismatch, a version below
        /// <paramref name="minimumVersion"/>, any staged file not in the manifest, any listed file missing, any hash mismatch.
        /// The signature is checked before the JSON is parsed, so no unauthenticated input reaches the parser.
        /// </summary>
        public static Manifest Verify(string stagingDirectory, ECDsa publicKey, string expectedName, long minimumVersion, CancellationToken cancellationToken = default)
        {
            var root = Path.GetFullPath(stagingDirectory);
            var manifestPath = Path.Combine(root, Manifest.FileName);
            var signaturePath = Path.Combine(root, Manifest.SignatureFileName);

            if (!File.Exists(manifestPath) || !File.Exists(signaturePath))
                throw new IntegrityException(IntegrityFailure.MissingManifest, $"{Manifest.FileName} and {Manifest.SignatureFileName} are both required.");

            // 1. Authenticate the raw bytes.
            var json = ReadCapped(manifestPath, Manifest.MaxManifestBytes);
            var signatureFile = ReadCapped(signaturePath, 1024);
            var signature = DecodeSignature(signatureFile);
            if (!publicKey.VerifyData(json, signature, HashAlgorithmName.SHA256))
                throw new IntegrityException(IntegrityFailure.BadSignature, "Manifest signature is invalid.");

            // 2. Parse and check identity / anti-rollback.
            var manifest = Manifest.Parse(json);
            using (var sha = SHA256.Create())
            {
                manifest.VerifiedJsonSha256 = Hashing.ToHex(sha.ComputeHash(json));
                manifest.VerifiedSignatureSha256 = Hashing.ToHex(sha.ComputeHash(signatureFile));
            }
            if (!string.Equals(manifest.Name, expectedName, StringComparison.Ordinal))
                throw new IntegrityException(IntegrityFailure.NameMismatch, $"Manifest is for '{manifest.Name}', expected '{expectedName}'.");
            if (manifest.Version < minimumVersion)
                throw new IntegrityException(IntegrityFailure.Rollback, $"Manifest version {manifest.Version} is lower than the highest seen ({minimumVersion}).");

            // 3. Nothing unlisted may be staged.
            foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IntegrityException(IntegrityFailure.UnlistedFile, $"Links are not allowed in an update: '{path}'.");
                if ((attributes & FileAttributes.Directory) != 0) continue;

                var rel = Manifest.ToRelativePath(root, path);
                if (Manifest.IsReservedName(rel)) continue;
                if (!manifest.Files.ContainsKey(rel))
                    throw new IntegrityException(IntegrityFailure.UnlistedFile, $"'{rel}' is not listed in the manifest.");
            }

            // 4. Everything listed must be present with the right hash.
            foreach (var kv in manifest.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var full = Manifest.ToFullPath(root, kv.Key);
                if (!File.Exists(full))
                    throw new IntegrityException(IntegrityFailure.MissingFile, $"'{kv.Key}' is listed in the manifest but missing.");
                var actual = Hashing.Sha256HexFile(full);
                if (!string.Equals(actual, kv.Value, StringComparison.Ordinal))
                    throw new IntegrityException(IntegrityFailure.HashMismatch, $"Hash mismatch for '{kv.Key}'.");
            }

            return manifest;
        }

        /// <summary>Signs raw manifest bytes; the result is what goes in manifest.sig.</summary>
        public static string Sign(byte[] manifestJson, ECDsa privateKey) =>
            Convert.ToBase64String(privateKey.SignData(manifestJson, HashAlgorithmName.SHA256));

        private static byte[] DecodeSignature(byte[] file)
        {
            var text = System.Text.Encoding.ASCII.GetString(file).Trim().TrimStart('﻿');
            byte[] sig;
            try { sig = Convert.FromBase64String(text); }
            catch (FormatException ex) { throw new IntegrityException(IntegrityFailure.BadSignature, "manifest.sig is not valid base64.", ex); }
            if (sig.Length != SignatureSize)
                throw new IntegrityException(IntegrityFailure.BadSignature, $"manifest.sig must be a {SignatureSize}-byte P1363 signature.");
            return sig;
        }

        private static byte[] ReadCapped(string path, int maxBytes)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length > maxBytes)
                throw new IntegrityException(IntegrityFailure.MalformedManifest, $"{Path.GetFileName(path)} exceeds {maxBytes} bytes.");
            var buffer = new byte[fs.Length];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = fs.Read(buffer, read, buffer.Length - read);
                if (n == 0) break;
                read += n;
            }
            if (read != buffer.Length) throw new IOException($"Short read on {path}.");
            return buffer;
        }
    }
}
