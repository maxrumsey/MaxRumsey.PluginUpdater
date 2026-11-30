using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace MaxRumsey.PluginUpdater.Diagnostics
{
    /// <summary>
    /// The facade every updater class logs through. Fans out to <see cref="UpdaterDiagnostics"/> sinks, and writes
    /// Information and above to <see cref="Trace"/> as before. Never throws.
    /// </summary>
    internal static class UpdaterLog
    {
        public static void Debug(string? plugin, string eventName, string template, params (string Key, object? Value)[] props) =>
            Write(UpdaterLogLevel.Debug, plugin, eventName, template, null, props);

        public static void Info(string? plugin, string eventName, string template, params (string Key, object? Value)[] props) =>
            Write(UpdaterLogLevel.Information, plugin, eventName, template, null, props);

        public static void Warn(string? plugin, string eventName, string template, params (string Key, object? Value)[] props) =>
            Write(UpdaterLogLevel.Warning, plugin, eventName, template, null, props);

        public static void Warn(string? plugin, string eventName, Exception? ex, string template, params (string Key, object? Value)[] props) =>
            Write(UpdaterLogLevel.Warning, plugin, eventName, template, ex, props);

        public static void Error(string? plugin, string eventName, Exception? ex, string template, params (string Key, object? Value)[] props) =>
            Write(UpdaterLogLevel.Error, plugin, eventName, template, ex, props);

        public static void Write(UpdaterLogLevel level, string? plugin, string eventName, string template, Exception? ex, (string Key, object? Value)[] props)
        {
            var sinks = UpdaterDiagnostics.Sinks;
            var toTrace = level >= UpdaterLogLevel.Information;
            if (sinks.Length == 0 && !toTrace) return;

            string message;
            try { message = Format(template, props); }
            catch (FormatException) { message = template; }

            if (toTrace)
            {
                var line = "PluginUpdater" + (plugin is null ? "" : "[" + plugin + "]") + ": " + message + (ex is null ? "" : " " + ex.Message);
                switch (level)
                {
                    case >= UpdaterLogLevel.Error: Trace.TraceError(line); break;
                    case UpdaterLogLevel.Warning: Trace.TraceWarning(line); break;
                    default: Trace.TraceInformation(line); break;
                }
            }

            if (sinks.Length == 0) return;

            var properties = new List<KeyValuePair<string, object?>>(props.Length + 1);
            if (plugin != null) properties.Add(new KeyValuePair<string, object?>("plugin.name", plugin));
            foreach (var (k, v) in props) properties.Add(new KeyValuePair<string, object?>(k, ScrubValue(v)));

            var record = new UpdaterLogRecord(DateTimeOffset.UtcNow, level, plugin, eventName, template,
                UpdaterDiagnostics.Scrub(message), properties, ex);
            foreach (var sink in sinks)
            {
                try { sink.OnLog(record); }
                catch (Exception sinkError) when (!IsFatal(sinkError)) { }
            }
        }

        /// <summary>Starts an operation (a span, in OpenTelemetry terms). Dispose to end it.</summary>
        public static Operation StartOperation(string name, string? plugin, params (string Key, object? Value)[] tags)
        {
            var sinks = UpdaterDiagnostics.Sinks;
            if (sinks.Length == 0) return Operation.None;

            var startTags = new List<KeyValuePair<string, object?>>(tags.Length + 1);
            if (plugin != null) startTags.Add(new KeyValuePair<string, object?>("plugin.name", plugin));
            foreach (var (k, v) in tags) startTags.Add(new KeyValuePair<string, object?>(k, ScrubValue(v)));

            var info = new UpdaterOperationInfo(name, plugin, startTags, DateTimeOffset.UtcNow);
            var states = new object?[sinks.Length];
            for (var i = 0; i < sinks.Length; i++)
            {
                try { states[i] = sinks[i].OnOperationStart(info); }
                catch (Exception sinkError) when (!IsFatal(sinkError)) { }
            }
            return new Operation(info, sinks, states);
        }

        /// <summary>Fills <c>{Name}</c> placeholders from <paramref name="props"/>. Unknown placeholders are left as-is.</summary>
        internal static string Format(string template, (string Key, object? Value)[] props)
        {
            if (template.IndexOf('{') < 0) return template;
            var sb = new StringBuilder(template.Length + 32);
            for (var i = 0; i < template.Length; i++)
            {
                var c = template[i];
                if (c == '{')
                {
                    var end = template.IndexOf('}', i + 1);
                    if (end > i)
                    {
                        var key = template.Substring(i + 1, end - i - 1);
                        var found = false;
                        foreach (var (k, v) in props)
                        {
                            if (!string.Equals(k, key, StringComparison.Ordinal)) continue;
                            sb.Append(ToText(v));
                            found = true;
                            break;
                        }
                        if (!found) sb.Append(template, i, end - i + 1);
                        i = end;
                        continue;
                    }
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        internal static object? ScrubValue(object? value) => value switch
        {
            string s => UpdaterDiagnostics.Scrub(s),
            string[] a => Array.ConvertAll(a, UpdaterDiagnostics.Scrub),
            _ => value,
        };

        private static string ToText(object? value) => value switch
        {
            null => "(null)",
            string s => s,
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            IEnumerable<string> list => string.Join("; ", list),
            _ => value.ToString() ?? "",
        };

        // ---- privacy helpers: never send absolute paths (they contain the Windows user name) or query strings ----

        /// <summary><c>scheme://host[:port]/path</c>, with no user info, query or fragment.</summary>
        public static string SafeUrl(Uri? uri) =>
            uri is null ? "" : uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);

        public static string SafeUrl(string? url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) ? SafeUrl(uri) : "(invalid url)";

        /// <summary>The path relative to <paramref name="root"/>, or just the file name when it isn't under it.</summary>
        public static string SafePath(string? root, string? path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            try
            {
                if (!string.IsNullOrEmpty(root))
                {
                    var r = Path.GetFullPath(root).TrimEnd('\\', '/') + "\\";
                    var p = Path.GetFullPath(path);
                    if (p.StartsWith(r, StringComparison.OrdinalIgnoreCase)) return p.Substring(r.Length).Replace('\\', '/');
                }
                return Path.GetFileName(path!.TrimEnd('\\', '/'));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return "(invalid path)";
            }
        }

        private static bool IsFatal(Exception ex) => ex is OutOfMemoryException or StackOverflowException or System.Threading.ThreadAbortException;

        /// <summary>A running operation. Thread-safe enough for its use: tagged and ended by one logical flow.</summary>
        internal sealed class Operation : IDisposable
        {
            public static readonly Operation None = new(null, Array.Empty<UpdaterTelemetrySink>(), Array.Empty<object?>());

            private readonly UpdaterOperationInfo? _info;
            private readonly UpdaterTelemetrySink[] _sinks;
            private readonly object?[] _states;
            private readonly List<KeyValuePair<string, object?>> _tags = new();
            private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
            private bool _failed;
            private string? _error;
            private Exception? _exception;
            private bool _ended;

            internal Operation(UpdaterOperationInfo? info, UpdaterTelemetrySink[] sinks, object?[] states)
            {
                _info = info;
                _sinks = sinks;
                _states = states;
            }

            public bool IsRecording => _info != null;

            public Operation SetTag(string key, object? value)
            {
                if (_info != null) lock (_tags) _tags.Add(new KeyValuePair<string, object?>(key, ScrubValue(value)));
                return this;
            }

            /// <summary>Marks the operation as failed. The last call wins.</summary>
            public Operation Fail(string reason, Exception? exception = null)
            {
                _failed = true;
                _error = UpdaterDiagnostics.Scrub(reason);
                _exception = exception;
                return this;
            }

            public Operation Fail(Exception exception) => Fail(exception.GetType().Name + ": " + exception.Message, exception);

            public void Dispose()
            {
                if (_info is null || _ended) return;
                _ended = true;
                _stopwatch.Stop();

                List<KeyValuePair<string, object?>> tags;
                lock (_tags) tags = new List<KeyValuePair<string, object?>>(_tags);
                var result = new UpdaterOperationResult(_info, !_failed, _error, _exception, tags, _stopwatch.Elapsed);

                // Reverse order, so sinks that nest state (e.g. Activity.Current) unwind correctly.
                for (var i = _sinks.Length - 1; i >= 0; i--)
                {
                    try { _sinks[i].OnOperationStop(_states[i], result); }
                    catch (Exception sinkError) when (!IsFatal(sinkError)) { }
                }
            }
        }
    }
}
