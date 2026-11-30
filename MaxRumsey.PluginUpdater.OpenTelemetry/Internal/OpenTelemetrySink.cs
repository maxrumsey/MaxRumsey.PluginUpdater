using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using MaxRumsey.PluginUpdater.Diagnostics;
using Microsoft.Extensions.Logging;

namespace MaxRumsey.PluginUpdater.OpenTelemetry.Internal
{
    /// <summary>Bridges the core's dependency-free diagnostics hook to an ActivitySource and an OpenTelemetry ILogger.</summary>
    internal sealed class OpenTelemetrySink : UpdaterTelemetrySink
    {
        private static readonly ActivitySource Source = new(UpdaterDiagnostics.SourceName,
            typeof(UpdaterDiagnostics).Assembly.GetName().Version?.ToString());

        private readonly bool _traces;
        private readonly ILogger? _logger;
        private readonly UpdaterLogLevel _minimum;

        public OpenTelemetrySink(bool traces, ILogger? logger, UpdaterLogLevel minimum)
        {
            _traces = traces;
            _logger = logger;
            _minimum = minimum;
        }

        public override void OnLog(UpdaterLogRecord record)
        {
            if (_logger is null || record.Level < _minimum) return;
            var level = (LogLevel)(int)record.Level;
            if (!_logger.IsEnabled(level)) return;

            // Activity.Current is the enclosing operation's span, so the record is correlated automatically.
            // The exception goes in as scrubbed exception.* attributes (OTel semantic conventions) rather than the raw
            // object: its message and stack trace can contain the Windows user name in file paths.
            _logger.Log(level, new EventId(0, record.EventName), new LogState(record), null, static (s, _) => s.Message);
        }

        internal static IEnumerable<KeyValuePair<string, object?>> ExceptionAttributes(Exception ex)
        {
            yield return new KeyValuePair<string, object?>("exception.type", ex.GetType().FullName);
            yield return new KeyValuePair<string, object?>("exception.message", UpdaterDiagnostics.Scrub(ex.Message));
            yield return new KeyValuePair<string, object?>("exception.stacktrace", UpdaterDiagnostics.Scrub(ex.ToString()));
        }

        public override object? OnOperationStart(UpdaterOperationInfo operation)
        {
            if (!_traces || !Source.HasListeners()) return null;
            // default(ActivityContext) → parent is Activity.Current, so hot-swap steps nest under the hot-swap span.
            return Source.StartActivity(operation.Name, ActivityKind.Internal, default(ActivityContext),
                operation.Tags.Select(t => new KeyValuePair<string, object?>(t.Key, ToAttribute(t.Value))));
        }

        public override void OnOperationStop(object? state, UpdaterOperationResult result)
        {
            if (state is not Activity activity) return;
            foreach (var tag in result.Tags) activity.SetTag(tag.Key, ToAttribute(tag.Value));

            if (result.Succeeded)
            {
                activity.SetStatus(ActivityStatusCode.Ok);
            }
            else
            {
                activity.SetStatus(ActivityStatusCode.Error, result.ErrorDescription);
                if (result.Exception != null)
                    activity.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection(ExceptionAttributes(result.Exception))));
            }
            activity.Dispose(); // Stop: restores Activity.Current to the parent
        }

        /// <summary>OTLP supports primitives and arrays of them; anything else is sent as text.</summary>
        internal static object? ToAttribute(object? value) => value switch
        {
            null => null,
            string or bool or int or long or double => value,
            short or byte or uint => Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture),
            float f => (double)f,
            string[] or bool[] or int[] or long[] or double[] => value,
            IEnumerable<string> strings => strings.ToArray(),
            IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };

        /// <summary>
        /// Structured state: the record's properties plus <c>{OriginalFormat}</c>, so exporters keep both the template and
        /// the attributes (the Aspire dashboard shows them as separate fields).
        /// </summary>
        private sealed class LogState : IReadOnlyList<KeyValuePair<string, object?>>
        {
            private readonly UpdaterLogRecord _record;
            private readonly List<KeyValuePair<string, object?>> _items;

            public LogState(UpdaterLogRecord record)
            {
                _record = record;
                _items = new List<KeyValuePair<string, object?>>(record.Properties.Count + 2);
                foreach (var p in record.Properties) _items.Add(new KeyValuePair<string, object?>(p.Key, ToAttribute(p.Value)));
                if (record.Exception != null) _items.AddRange(ExceptionAttributes(record.Exception));
                _items.Add(new KeyValuePair<string, object?>("event.name", record.EventName));
                _items.Add(new KeyValuePair<string, object?>("{OriginalFormat}", record.MessageTemplate));
            }

            public string Message => _record.Message;
            public int Count => _items.Count;
            public KeyValuePair<string, object?> this[int index] => _items[index];
            public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _items.GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            public override string ToString() => _record.Message;
        }
    }
}
