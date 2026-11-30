using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace MaxRumsey.PluginUpdater.Integrity
{
    /// <summary>
    /// The signed description of one plugin release:
    /// <c>{ "name": "GUI", "version": 42, "files": { "GUI.dll": "&lt;sha256 hex&gt;", "sub/x.dat": "..." } }</c>.
    /// <para>
    /// The signature (<see cref="SignatureFileName"/>) covers the raw bytes of <see cref="FileName"/>, so the JSON is
    /// never re-serialised for verification and no canonical form is needed.
    /// </para>
    /// Shared with MaxRumsey.PluginUpdater.Tool (linked source): keep it compatible with both net481 and net8.
    /// </summary>
    [DataContract]
    internal sealed class Manifest
    {
        public const string FileName = "manifest.json";
        public const string SignatureFileName = "manifest.sig";

        /// <summary>Manifests are small; anything larger is rejected before it is read.</summary>
        public const int MaxManifestBytes = 4 * 1024 * 1024;

        /// <summary>Plugin name. Must match the name the plugin registered with.</summary>
        [DataMember(Name = "name", Order = 0, IsRequired = true)]
        public string Name { get; set; } = "";

        /// <summary>Monotonic release number, used for anti-rollback. Independent of the assembly version.</summary>
        [DataMember(Name = "version", Order = 1, IsRequired = true)]
        public long Version { get; set; }

        /// <summary>Relative path ('/' separated) to lowercase SHA-256 hex, for every file in the release.</summary>
        [DataMember(Name = "files", Order = 2, IsRequired = true)]
        public Dictionary<string, string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Set by the verifier: SHA-256 of the exact manifest.json bytes that were verified (not serialised).</summary>
        public string? VerifiedJsonSha256 { get; set; }

        /// <summary>Set by the verifier: SHA-256 of the manifest.sig file that was verified (not serialised).</summary>
        public string? VerifiedSignatureSha256 { get; set; }

        private static DataContractJsonSerializer CreateSerializer() =>
            new(typeof(Manifest), new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });

        public byte[] ToJsonBytes()
        {
            Validate();
            using var ms = new MemoryStream();
            using (var writer = JsonReaderWriterFactory.CreateJsonWriter(ms, new UTF8Encoding(false), ownsStream: false, indent: true))
            {
                // Sort for stable, diff-friendly output.
                var sorted = new Manifest
                {
                    Name = Name,
                    Version = Version,
                    Files = Files.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value),
                };
                CreateSerializer().WriteObject(writer, sorted);
            }
            return ms.ToArray();
        }

        /// <summary>Parses and validates. Throws <see cref="IntegrityException"/> (MalformedManifest) on any problem.</summary>
        public static Manifest Parse(byte[] json)
        {
            Manifest? parsed;
            try
            {
                using var ms = new MemoryStream(json, writable: false);
                parsed = CreateSerializer().ReadObject(ms) as Manifest;
            }
            catch (Exception ex) when (ex is SerializationException or InvalidCastException or ArgumentException or FormatException or OverflowException)
            {
                throw new IntegrityException(IntegrityFailure.MalformedManifest, "manifest.json could not be parsed: " + ex.Message, ex);
            }

            if (parsed is null || parsed.Files is null)
                throw new IntegrityException(IntegrityFailure.MalformedManifest, "manifest.json is empty or has no 'files' map.");

            // The deserialiser bypasses constructors/initialisers, so rebuild with the case-insensitive comparer.
            // Windows paths are case-insensitive: two keys differing only by case would alias one file.
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in parsed.Files)
            {
                if (files.ContainsKey(kv.Key))
                    throw new IntegrityException(IntegrityFailure.MalformedManifest, $"Duplicate file entry (case-insensitive): '{kv.Key}'.");
                files.Add(kv.Key, kv.Value);
            }
            parsed.Files = files;
            parsed.Validate();
            return parsed;
        }

        public static Manifest? TryLoadUnverified(string directory)
        {
            // Used only for the *installed* manifest (which files we own, anti-rollback floor). It was verified at install time.
            try
            {
                var path = Path.Combine(directory, FileName);
                if (!File.Exists(path) || new FileInfo(path).Length > MaxManifestBytes) return null;
                return Parse(File.ReadAllBytes(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or IntegrityException)
            {
                return null;
            }
        }

        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(Name))
                throw new IntegrityException(IntegrityFailure.MalformedManifest, "Manifest 'name' is empty.");
            if (Version < 0)
                throw new IntegrityException(IntegrityFailure.MalformedManifest, "Manifest 'version' must be non-negative.");
            if (Files is null)
                throw new IntegrityException(IntegrityFailure.MalformedManifest, "Manifest has no 'files' map.");

            foreach (var kv in Files)
            {
                if (!IsSafeRelativePath(kv.Key, out var why))
                    throw new IntegrityException(IntegrityFailure.MalformedManifest, $"Unsafe file path '{kv.Key}': {why}.");
                if (IsReservedName(kv.Key))
                    throw new IntegrityException(IntegrityFailure.MalformedManifest, $"'{kv.Key}' must not be listed in the manifest.");
                if (!Hashing.IsSha256Hex(kv.Value))
                    throw new IntegrityException(IntegrityFailure.MalformedManifest, $"Hash for '{kv.Key}' is not lowercase SHA-256 hex.");
            }
        }

        /// <summary>manifest.json / manifest.sig at the root are never part of the file map.</summary>
        public static bool IsReservedName(string relativePath) =>
            string.Equals(relativePath, FileName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(relativePath, SignatureFileName, StringComparison.OrdinalIgnoreCase);

        private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

        /// <summary>
        /// A path is safe when it is relative, '/' separated, and every segment is a plain Windows file name
        /// (no '..', no ':', no trailing dot or space, which Windows silently strips and would let two names alias).
        /// </summary>
        public static bool IsSafeRelativePath(string? path, out string reason)
        {
            reason = "";
            if (string.IsNullOrEmpty(path)) { reason = "empty"; return false; }
            if (path!.IndexOf('\\') >= 0) { reason = "use '/' as the separator"; return false; }
            if (path.StartsWith("/", StringComparison.Ordinal)) { reason = "must be relative"; return false; }

            foreach (var segment in path.Split('/'))
            {
                if (segment.Length == 0) { reason = "empty path segment"; return false; }
                if (segment == "." || segment == "..") { reason = "'.' and '..' are not allowed"; return false; }
                if (segment.IndexOfAny(InvalidChars) >= 0) { reason = "invalid character"; return false; }
                if (segment.EndsWith(".", StringComparison.Ordinal) || segment.EndsWith(" ", StringComparison.Ordinal))
                {
                    reason = "segments must not end with '.' or ' '"; return false;
                }
            }
            return true;
        }

        /// <summary>Converts a full path under <paramref name="root"/> to the manifest's relative '/' form.</summary>
        public static string ToRelativePath(string root, string fullPath)
        {
            var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(fullPath);
            if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"'{fullPath}' is not under '{root}'.", nameof(fullPath));
            return full.Substring(rootFull.Length).Replace(Path.DirectorySeparatorChar, '/');
        }

        /// <summary>Converts a validated manifest path to a full path under <paramref name="root"/>.</summary>
        public static string ToFullPath(string root, string relativePath)
        {
            if (!IsSafeRelativePath(relativePath, out var why))
                throw new ArgumentException($"Unsafe path '{relativePath}': {why}.", nameof(relativePath));
            return Path.Combine(Path.GetFullPath(root), relativePath.Replace('/', Path.DirectorySeparatorChar));
        }

        /// <summary>Hashes every file under <paramref name="directory"/> (except manifest.json/.sig at the root).</summary>
        public static Manifest Build(string directory, string name, long version)
        {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                var rel = ToRelativePath(directory, file);
                if (IsReservedName(rel)) continue;
                files.Add(rel, Hashing.Sha256HexFile(file));
            }
            var manifest = new Manifest { Name = name, Version = version, Files = files };
            manifest.Validate();
            return manifest;
        }
    }
}
