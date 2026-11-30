using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace MaxRumsey.PluginUpdater.OpenTelemetry.Internal
{
    /// <summary>
    /// Lets the add-on find its own dependencies inside vatSys.
    /// <para>
    /// vatSys.exe.config redirects e.g. System.Diagnostics.DiagnosticSource 0.0.0.0–5.0.0.1 → 5.0.0.1 and ships those
    /// older copies in its bin. OpenTelemetry asks for 10.0.0.0, which is outside the redirect range, so the normal bind
    /// fails and lands here. We then serve the copy that ships next to this DLL.
    /// </para>
    /// Only names that exist as a DLL in this add-on's folder are handled, so other assemblies' load failures in the
    /// vatSys process are left alone. A same-named, same-key assembly with an equal or higher version is accepted
    /// (there are no binding redirects for our dependencies, so e.g. a 4.0.1.2 request may be served by 4.0.2.0).
    /// </summary>
    internal static class DependencyResolver
    {
        private static int _hooked;
        private static string _directory = "";

        public static void EnsureHooked()
        {
            if (Interlocked.Exchange(ref _hooked, 1) == 1) return;
            _directory = Path.GetDirectoryName(typeof(DependencyResolver).Assembly.Location) ?? "";
            AppDomain.CurrentDomain.AssemblyResolve += OnResolve;
        }

        private static Assembly? OnResolve(object? sender, ResolveEventArgs e)
        {
            try
            {
                var requested = new AssemblyName(e.Name);
                if (string.IsNullOrEmpty(requested.Name) || _directory.Length == 0) return null;

                var candidate = Path.Combine(_directory, requested.Name + ".dll");
                if (!File.Exists(candidate)) return null; // not one of ours

                // Prefer something already loaded: vatSys LoadFrom's every DLL under Plugins at startup.
                var loaded = AppDomain.CurrentDomain.GetAssemblies()
                    .Where(a => !a.IsDynamic)
                    .Select(a => (Assembly: a, Name: a.GetName()))
                    .Where(x => Acceptable(requested, x.Name))
                    .OrderBy(x => x.Name.Version)
                    .FirstOrDefault();
                if (loaded.Assembly != null) return loaded.Assembly;

                var onDisk = AssemblyName.GetAssemblyName(candidate);
                return Acceptable(requested, onDisk) ? Assembly.LoadFrom(candidate) : null;
            }
            catch (Exception ex) when (ex is IOException or BadImageFormatException or ArgumentException or System.Security.SecurityException)
            {
                return null;
            }
        }

        internal static bool Acceptable(AssemblyName requested, AssemblyName candidate)
        {
            if (!string.Equals(requested.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)) return false;
            if (!TokensEqual(requested.GetPublicKeyToken(), candidate.GetPublicKeyToken())) return false;
            if (requested.Version != null && (candidate.Version == null || candidate.Version < requested.Version)) return false;
            return true;
        }

        private static bool TokensEqual(byte[]? a, byte[]? b)
        {
            a ??= Array.Empty<byte>();
            b ??= Array.Empty<byte>();
            return a.Length == b.Length && a.SequenceEqual(b);
        }
    }
}
