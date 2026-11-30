using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using MaxRumsey.PluginUpdater.Integrity;

namespace MaxRumsey.PluginUpdater.IO
{
    /// <summary>
    /// State persisted across sessions: the highest manifest version installed (anti-rollback) and remote
    /// versions that failed to install (so we don't retry them every session).
    /// Read-modify-write is serialised across processes with a named mutex, and writes are atomic (temp + replace).
    /// </summary>
    internal sealed class StateStore
    {
        public const string FileName = "state.json";

        private readonly string _path;
        private readonly string _mutexName;

        public StateStore(string directory)
        {
            _path = Path.Combine(Path.GetFullPath(directory), FileName);
            using var sha = SHA256.Create();
            var id = Hashing.ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(_path.ToUpperInvariant()))).Substring(0, 16);
            _mutexName = @"Local\MaxRumsey.PluginUpdater.State." + id;
        }

        public string FilePath => _path;

        public long GetHighestVersion(string plugin) =>
            Locked(write: false, s => s.Plugins.TryGetValue(plugin, out var p) ? p.HighestManifestVersion : -1L);

        /// <summary>Raises the stored floor to <paramref name="version"/>; never lowers it.</summary>
        public void RecordHighestVersion(string plugin, long version) =>
            Locked(write: true, s =>
            {
                var p = Get(s, plugin);
                if (version > p.HighestManifestVersion) p.HighestManifestVersion = version;
                return 0;
            });

        public bool IsFailed(string plugin, Version remoteVersion) =>
            Locked(write: false, s => s.Plugins.TryGetValue(plugin, out var p) && p.FailedVersions.Contains(remoteVersion.ToString()));

        public void RecordFailure(string plugin, Version remoteVersion) =>
            Locked(write: true, s =>
            {
                var p = Get(s, plugin);
                var v = remoteVersion.ToString();
                if (!p.FailedVersions.Contains(v)) p.FailedVersions.Add(v);
                return 0;
            });

        private static PluginState Get(StateFile s, string plugin)
        {
            if (!s.Plugins.TryGetValue(plugin, out var p))
            {
                p = new PluginState();
                s.Plugins[plugin] = p;
            }
            return p;
        }

        private T Locked<T>(bool write, Func<StateFile, T> action)
        {
            using var mutex = new Mutex(false, _mutexName);
            var owned = false;
            try
            {
                try { owned = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
                catch (AbandonedMutexException) { owned = true; } // previous owner died; we now hold it
                if (!owned) throw new TimeoutException("Timed out waiting for the updater state lock.");

                var state = Load();
                var result = action(state);
                if (write) Save(state);
                return result;
            }
            finally
            {
                if (owned) mutex.ReleaseMutex();
            }
        }

        private static DataContractJsonSerializer Serializer() =>
            new(typeof(StateFile), new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });

        private StateFile Load()
        {
            StateFile? state = null;
            try
            {
                if (File.Exists(_path))
                {
                    using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    state = Serializer().ReadObject(fs) as StateFile;
                }
            }
            catch (Exception ex) when (ex is SerializationException or IOException or UnauthorizedAccessException)
            {
                // A corrupt state file only loses the failure list; the anti-rollback floor is also seeded
                // from the installed manifest, so carry on with empty state.
                MaxRumsey.PluginUpdater.Diagnostics.UpdaterLog.Warn(null, "state.unreadable", ex, "Ignoring unreadable updater state file");
            }

            state ??= new StateFile();
            // Deserialisation skips initialisers; normalise.
            var plugins = new Dictionary<string, PluginState>(StringComparer.OrdinalIgnoreCase);
            if (state.Plugins != null)
            {
                foreach (var kv in state.Plugins)
                {
                    var p = kv.Value ?? new PluginState();
                    p.FailedVersions ??= new List<string>();
                    plugins[kv.Key] = p;
                }
            }
            state.Plugins = plugins;
            return state;
        }

        private void Save(StateFile state)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = JsonReaderWriterFactory.CreateJsonWriter(fs, new UTF8Encoding(false), ownsStream: false, indent: true))
                {
                    Serializer().WriteObject(writer, state);
                }

                if (File.Exists(_path)) File.Replace(temp, _path, null);
                else File.Move(temp, _path);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        [DataContract]
        private sealed class StateFile
        {
            [DataMember(Name = "plugins")]
            public Dictionary<string, PluginState> Plugins { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        }

        [DataContract]
        private sealed class PluginState
        {
            [DataMember(Name = "highestManifestVersion")]
            public long HighestManifestVersion { get; set; } = -1;

            [DataMember(Name = "failedVersions")]
            public List<string> FailedVersions { get; set; } = new();
        }
    }
}
