using System;
using System.Collections.Generic;
using vatsys.Plugin;

namespace MaxRumsey.PluginUpdater
{
    /// <summary>Outcome of a hot-swap. Additive-only: never renumber or remove members.</summary>
    public enum HotswapStatus
    {
        /// <summary>The new plugin is loaded and registered with vatSys.</summary>
        Success = 1,

        /// <summary>
        /// The update can't be applied live (a native DLL or shared dependency changed, the plugin isn't IDisposable,
        /// vatSys internals weren't recognised, or this plugin was already swapped this session). Nothing was changed
        /// unless <see cref="HotswapResult.InstalledForRestart"/> is true.
        /// </summary>
        RestartRequired = 2,

        /// <summary>Preconditions not met (nothing staged, not verified, plugin directory not writable). Nothing was changed.</summary>
        Refused = 3,

        /// <summary>Another plugin's update is running. Nothing was changed; try again later.</summary>
        Busy = 4,

        /// <summary>The swap failed and was rolled back: the old files and the old plugin are back in place.</summary>
        RolledBack = 5,

        /// <summary>The swap failed and rollback was incomplete. vatSys should be restarted. See <see cref="HotswapResult.Message"/>.</summary>
        Failed = 6,
    }

    /// <summary>Result of <see cref="Updater.TryHotswapAsync"/> or <see cref="Updater.InstallForRestartAsync"/>.</summary>
    public sealed class HotswapResult
    {
        internal HotswapResult(HotswapStatus status, string message, Exception? error = null,
            IReadOnlyList<IPlugin>? newPlugins = null, bool installedForRestart = false)
        {
            Status = status;
            Message = message;
            Error = error;
            NewPlugins = newPlugins ?? Array.Empty<IPlugin>();
            InstalledForRestart = installedForRestart;
        }

        public HotswapStatus Status { get; }

        /// <summary>Human-readable explanation, suitable for logs or a status message.</summary>
        public string Message { get; }

        /// <summary>The exception that caused a RolledBack/Failed result, if any.</summary>
        public Exception? Error { get; }

        /// <summary>Plugin instances created by a successful swap.</summary>
        public IReadOnlyList<IPlugin> NewPlugins { get; }

        /// <summary>The new files are on disk and will be used the next time vatSys starts.</summary>
        public bool InstalledForRestart { get; }

        public bool Succeeded => Status == HotswapStatus.Success;

        public override string ToString() => $"{Status}: {Message}";
    }
}
