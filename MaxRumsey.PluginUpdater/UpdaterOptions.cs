using System;
using System.IO;
using vatsys.Plugin;

namespace MaxRumsey.PluginUpdater
{
    /// <summary>Settings for <see cref="Updater.Initialise(UpdaterOptions)"/>. Additive-only: add properties, never remove.</summary>
    public sealed class UpdaterOptions
    {
        /// <summary>The plugin instance being registered (normally <c>this</c> from the plugin's constructor).</summary>
        public IPlugin? Plugin { get; set; }

        /// <summary>Unique plugin name. Must match the <c>name</c> in every signed manifest for this plugin.</summary>
        public string? Name { get; set; }

        /// <summary>Full path to the plugin's main DLL. Its directory is the plugin directory that gets updated.</summary>
        public string? PluginDllPath { get; set; }

        /// <summary>Largest download accepted, in bytes. Default 100 MB.</summary>
        public long MaxDownloadBytes { get; set; } = 100L * 1024 * 1024;

        /// <summary>Largest total extracted size accepted, in bytes. Default 500 MB.</summary>
        public long MaxExtractedBytes { get; set; } = 500L * 1024 * 1024;

        /// <summary>Most update attempts allowed per plugin per vatSys session. Default 2.</summary>
        public int MaxAttemptsPerSession { get; set; } = 2;

        /// <summary>HTTP timeout for version checks and downloads. Default 2 minutes.</summary>
        public TimeSpan HttpTimeout { get; set; } = TimeSpan.FromMinutes(2);

        /// <summary>
        /// Where persistent state and private staging directories live.
        /// Default <c>%LOCALAPPDATA%\MaxRumsey.PluginUpdater</c>. Must not be under a vatSys Plugins directory,
        /// because vatSys loads every DLL found there recursively.
        /// </summary>
        public string StateDirectory { get; set; } = DefaultStateDirectory;

        public static string DefaultStateDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MaxRumsey.PluginUpdater");
    }
}
