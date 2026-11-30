using System;
using System.Threading;

namespace MaxRumsey.PluginUpdater.Diagnostics
{
    /// <summary>
    /// Process-wide registration point for telemetry sinks (e.g. the OpenTelemetry add-on). With no sink registered,
    /// the updater only writes warnings and errors to <see cref="System.Diagnostics.Trace"/>.
    /// </summary>
    public static class UpdaterDiagnostics
    {
        private static UpdaterTelemetrySink[] _sinks = Array.Empty<UpdaterTelemetrySink>();

        /// <summary>The source/logger name sinks should use: <c>MaxRumsey.PluginUpdater</c>.</summary>
        public const string SourceName = "MaxRumsey.PluginUpdater";

        public static bool HasSinks => Volatile.Read(ref _sinks).Length > 0;

        /// <summary>Adds a sink. Adding the same instance twice has no effect.</summary>
        public static void AddSink(UpdaterTelemetrySink sink)
        {
            if (sink is null) throw new ArgumentNullException(nameof(sink));
            while (true)
            {
                var current = Volatile.Read(ref _sinks);
                if (Array.IndexOf(current, sink) >= 0) return;
                var next = new UpdaterTelemetrySink[current.Length + 1];
                current.CopyTo(next, 0);
                next[current.Length] = sink;
                if (Interlocked.CompareExchange(ref _sinks, next, current) == current) return;
            }
        }

        public static void RemoveSink(UpdaterTelemetrySink sink)
        {
            while (true)
            {
                var current = Volatile.Read(ref _sinks);
                var i = Array.IndexOf(current, sink);
                if (i < 0) return;
                var next = new UpdaterTelemetrySink[current.Length - 1];
                Array.Copy(current, 0, next, 0, i);
                Array.Copy(current, i + 1, next, i, current.Length - i - 1);
                if (Interlocked.CompareExchange(ref _sinks, next, current) == current) return;
            }
        }

        /// <summary>
        /// The user-profile path in every spelling it may appear in: the long form, plus its 8.3 short form
        /// (e.g. <c>C:\Users\JOHNSM~1</c>) when that differs, which can turn up via a short-form %TEMP%.
        /// </summary>
        private static readonly string[] UserProfiles = SafeUserProfiles();

        /// <summary>
        /// Replaces the Windows user-profile path (which contains the user name) with <c>%USERPROFILE%</c>.
        /// The updater applies this to every message, property and tag it emits; sinks should apply it to
        /// exception messages and stack traces they export.
        /// </summary>
        public static string Scrub(string? text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            var result = text!;
            foreach (var profile in UserProfiles)
                result = Replace(result, profile);
            return result;
        }

        private static string Replace(string text, string profile)
        {
            var i = text.IndexOf(profile, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return text;
            var sb = new System.Text.StringBuilder(text.Length);
            var start = 0;
            while (i >= 0)
            {
                sb.Append(text, start, i - start).Append("%USERPROFILE%");
                start = i + profile.Length;
                i = text.IndexOf(profile, start, StringComparison.OrdinalIgnoreCase);
            }
            return sb.Append(text, start, text.Length - start).ToString();
        }

        private static string[] SafeUserProfiles()
        {
            string p;
            try
            {
                p = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/');
            }
            catch (Exception ex) when (ex is PlatformNotSupportedException or System.Security.SecurityException)
            {
                return Array.Empty<string>();
            }
            if (p.Length <= 3) return Array.Empty<string>(); // never scrub something like "C:"

            var shortForm = ShortPath(p);
            return shortForm is null || shortForm.Length <= 3 || string.Equals(shortForm, p, StringComparison.OrdinalIgnoreCase)
                ? new[] { p }
                : new[] { p, shortForm };
        }

        /// <summary>Test hook: the 8.3 short form of a path, or null if it has none or the lookup fails.</summary>
        internal static string? ShortPath(string path)
        {
            try
            {
                var buffer = new System.Text.StringBuilder(260);
                var len = NativeMethods.GetShortPathName(path, buffer, (uint)buffer.Capacity);
                if (len > buffer.Capacity)
                {
                    buffer.Capacity = (int)len;
                    len = NativeMethods.GetShortPathName(path, buffer, (uint)buffer.Capacity);
                }
                return len == 0 || len > buffer.Capacity ? null : buffer.ToString().TrimEnd('\\', '/');
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or System.Security.SecurityException)
            {
                return null;
            }
        }

        private static class NativeMethods
        {
            [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
            [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
            internal static extern uint GetShortPathName(string longPath, System.Text.StringBuilder shortPath, uint bufferLength);
        }

        internal static UpdaterTelemetrySink[] Sinks => Volatile.Read(ref _sinks);

        /// <summary>Test hook only.</summary>
        internal static void ResetForTests() => Volatile.Write(ref _sinks, Array.Empty<UpdaterTelemetrySink>());
    }
}
