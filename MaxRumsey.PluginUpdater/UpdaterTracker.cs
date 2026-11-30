using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace MaxRumsey.PluginUpdater
{
    /// <summary>
    /// Process-wide record of plugin updates, keyed by plugin name (case-insensitive), and the global lock that
    /// ensures only one hot-swap runs at a time.
    /// <para>
    /// Holds only plain data, never plugin instances, so it cannot root old (unloadable) assemblies.
    /// Because Updater.dll's AssemblyVersion is fixed, every plugin's copy of this library binds to the first one
    /// loaded, so there is exactly one tracker per vatSys process. Keep this API additive-only.
    /// </para>
    /// </summary>
    public static class UpdaterTracker
    {
        private static readonly ConcurrentDictionary<string, PluginRecord> Records = new(StringComparer.OrdinalIgnoreCase);
        private static readonly SemaphoreSlim SwapLock = new(1, 1);
        private static string? _swapOwner;

        /// <summary>True while any plugin is hot-swapping.</summary>
        public static bool IsUpdateInProgress => SwapLock.CurrentCount == 0;

        /// <summary>The plugin currently hot-swapping, if any.</summary>
        public static string? UpdateInProgressFor => Volatile.Read(ref _swapOwner);

        /// <summary>Number of successful hot-swaps of <paramref name="name"/> this session.</summary>
        public static int GetSwapCount(string name) => Records.TryGetValue(name, out var r) ? r.Snapshot().SwapCount : 0;

        /// <summary>The remote version <paramref name="name"/> was last hot-swapped to this session, if any.</summary>
        public static Version? GetLastSwappedToVersion(string name) => Records.TryGetValue(name, out var r) ? r.Snapshot().LastSwappedTo : null;

        /// <summary>Names of every plugin that has registered this session.</summary>
        public static IReadOnlyCollection<string> RegisteredPlugins => new List<string>(Records.Keys);

        // ---- internal mutators ----

        internal static PluginSnapshot Register(string name) => Get(name).Register();

        internal static PluginSnapshot GetSnapshot(string name) => Get(name).Snapshot();

        /// <summary>Counts an update attempt and returns the new total for this session.</summary>
        internal static int RecordAttempt(string name) => Get(name).RecordAttempt();

        internal static void RecordSwap(string name, Version swappedTo) => Get(name).RecordSwap(swappedTo);

        internal static void RecordFailure(string name, Version version) => Get(name).RecordFailure(version);

        internal static bool IsFailed(string name, Version version) => Get(name).IsFailed(version);

        /// <summary>Non-blocking: returns false if another swap is already running.</summary>
        internal static bool TryAcquireSwapLock(string owner)
        {
            if (!SwapLock.Wait(0)) return false;
            Volatile.Write(ref _swapOwner, owner);
            return true;
        }

        internal static void ReleaseSwapLock()
        {
            Volatile.Write(ref _swapOwner, null);
            SwapLock.Release();
        }

        /// <summary>Test hook only.</summary>
        internal static void ResetForTests()
        {
            Records.Clear();
            Volatile.Write(ref _swapOwner, null);
            while (SwapLock.CurrentCount == 0) SwapLock.Release();
        }

        private static PluginRecord Get(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Plugin name is required.", nameof(name));
            return Records.GetOrAdd(name, _ => new PluginRecord());
        }

        internal readonly struct PluginSnapshot(int registrations, int swapCount, Version? lastSwappedTo, int attempts)
        {
            public int Registrations { get; } = registrations;
            public int SwapCount { get; } = swapCount;
            public Version? LastSwappedTo { get; } = lastSwappedTo;
            public int AttemptsThisSession { get; } = attempts;

            /// <summary>The plugin instance registering now was loaded by a hot-swap earlier this session.</summary>
            public bool IsPostSwap => SwapCount > 0;
        }

        private sealed class PluginRecord
        {
            private readonly object _gate = new();
            private readonly HashSet<Version> _failed = new();
            private int _registrations;
            private int _swapCount;
            private Version? _lastSwappedTo;
            private int _attempts;

            public PluginSnapshot Register()
            {
                lock (_gate)
                {
                    _registrations++;
                    return SnapshotLocked();
                }
            }

            public PluginSnapshot Snapshot()
            {
                lock (_gate) return SnapshotLocked();
            }

            public int RecordAttempt()
            {
                lock (_gate) return ++_attempts;
            }

            public void RecordSwap(Version to)
            {
                lock (_gate)
                {
                    _swapCount++;
                    _lastSwappedTo = to;
                }
            }

            public void RecordFailure(Version v)
            {
                lock (_gate) _failed.Add(v);
            }

            public bool IsFailed(Version v)
            {
                lock (_gate) return _failed.Contains(v);
            }

            private PluginSnapshot SnapshotLocked() => new(_registrations, _swapCount, _lastSwappedTo, _attempts);
        }
    }
}
