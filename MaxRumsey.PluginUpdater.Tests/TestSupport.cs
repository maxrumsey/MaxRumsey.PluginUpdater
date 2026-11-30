using System;
using System.IO;
using System.Security.Cryptography;
using MaxRumsey.PluginUpdater.Integrity;
using vatsys;
using vatsys.Plugin;
using Xunit;

// UpdaterTracker is process-wide static state.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace MaxRumsey.PluginUpdater.Tests
{
    internal sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PluginUpdaterTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string Sub(string name)
        {
            var p = System.IO.Path.Combine(Path, name);
            Directory.CreateDirectory(p);
            return p;
        }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static class Release
    {
        /// <summary>Writes a small release into <paramref name="dir"/> and signs it with <paramref name="key"/>.</summary>
        public static Manifest CreateSigned(string dir, ECDsa key, string name = "GUI", long version = 1)
        {
            File.WriteAllText(System.IO.Path.Combine(dir, "GUI.dll"), "not really a dll v" + version);
            File.WriteAllText(System.IO.Path.Combine(dir, "GUI.Shared.dll"), "shared v" + version);
            Directory.CreateDirectory(System.IO.Path.Combine(dir, "assets"));
            File.WriteAllText(System.IO.Path.Combine(dir, "assets", "icon.dat"), "icon");
            return Sign(dir, key, name, version);
        }

        public static Manifest Sign(string dir, ECDsa key, string name, long version)
        {
            var manifest = Manifest.Build(dir, name, version);
            var json = manifest.ToJsonBytes();
            File.WriteAllBytes(System.IO.Path.Combine(dir, Manifest.FileName), json);
            File.WriteAllText(System.IO.Path.Combine(dir, Manifest.SignatureFileName), ManifestVerifier.Sign(json, key));
            return manifest;
        }

        public static ECDsa NewKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);
    }

    internal sealed class FakePlugin : IPlugin
    {
        public string Name => "Fake";
        public void OnFDRUpdate(FDP2.FDR updated) { }
        public void OnRadarTrackUpdate(RDP.RadarTrack updated) { }
    }
}
