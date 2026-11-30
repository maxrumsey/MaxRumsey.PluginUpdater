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

        private static readonly string? UserProfile = SafeUserProfile();

        /// <summary>
        /// Replaces the Windows user-profile path (which contains the user name) with <c>%USERPROFILE%</c>.
        /// The updater applies this to every message, property and tag it emits; sinks should apply it to
        /// exception messages and stack traces they export.
        /// </summary>
        public static string Scrub(string? text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            if (UserProfile is null) return text!;
            var i = text!.IndexOf(UserProfile, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return text;
            var sb = new System.Text.StringBuilder(text.Length);
            var start = 0;
            while (i >= 0)
            {
                sb.Append(text, start, i - start).Append("%USERPROFILE%");
                start = i + UserProfile.Length;
                i = text.IndexOf(UserProfile, start, StringComparison.OrdinalIgnoreCase);
            }
            return sb.Append(text, start, text.Length - start).ToString();
        }

        private static string? SafeUserProfile()
        {
            try
            {
                var p = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/');
                return p.Length > 3 ? p : null; // never scrub something like "C:"
            }
            catch (Exception ex) when (ex is PlatformNotSupportedException or System.Security.SecurityException)
            {
                return null;
            }
        }

        internal static UpdaterTelemetrySink[] Sinks => Volatile.Read(ref _sinks);

        /// <summary>Test hook only.</summary>
        internal static void ResetForTests() => Volatile.Write(ref _sinks, Array.Empty<UpdaterTelemetrySink>());
    }
}
