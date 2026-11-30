using System;
using System.Collections.Generic;

namespace MaxRumsey.PluginUpdater.Diagnostics
{
    /// <summary>Severity, numbered like Microsoft.Extensions.Logging.LogLevel. Additive-only.</summary>
    public enum UpdaterLogLevel
    {
        Trace = 0,
        Debug = 1,
        Information = 2,
        Warning = 3,
        Error = 4,
        Critical = 5,
    }

    /// <summary>
    /// Receives the updater's logs and operations (check, download, verify, hot-swap…).
    /// <para>
    /// An abstract class with virtual no-op members rather than an interface, so members can be added later without
    /// breaking existing sinks (Updater.dll's API is additive-only). Calls are synchronous on the updater's thread;
    /// keep them cheap. Exceptions thrown by a sink are swallowed.
    /// </para>
    /// </summary>
    public abstract class UpdaterTelemetrySink
    {
        /// <summary>A log record was written.</summary>
        public virtual void OnLog(UpdaterLogRecord record) { }

        /// <summary>An operation started. The returned state is passed back to <see cref="OnOperationStop"/>.</summary>
        public virtual object? OnOperationStart(UpdaterOperationInfo operation) => null;

        /// <summary>An operation finished.</summary>
        public virtual void OnOperationStop(object? state, UpdaterOperationResult result) { }
    }

    /// <summary>One structured log record. Paths are relative and URLs have no query string.</summary>
    public sealed class UpdaterLogRecord
    {
        internal UpdaterLogRecord(DateTimeOffset timestamp, UpdaterLogLevel level, string? plugin, string eventName,
            string messageTemplate, string message, IReadOnlyList<KeyValuePair<string, object?>> properties, Exception? exception)
        {
            Timestamp = timestamp;
            Level = level;
            Plugin = plugin;
            EventName = eventName;
            MessageTemplate = messageTemplate;
            Message = message;
            Properties = properties;
            Exception = exception;
        }

        public DateTimeOffset Timestamp { get; }
        public UpdaterLogLevel Level { get; }

        /// <summary>Plugin the record concerns, if any.</summary>
        public string? Plugin { get; }

        /// <summary>Stable event identifier, e.g. <c>check.loop_detected</c>.</summary>
        public string EventName { get; }

        /// <summary>Message template with <c>{Name}</c> placeholders, e.g. <c>"Remote {Remote} is not newer than {Current}"</c>.</summary>
        public string MessageTemplate { get; }

        /// <summary><see cref="MessageTemplate"/> with the placeholders filled in.</summary>
        public string Message { get; }

        /// <summary>Every property: the template's placeholders plus any extra attributes.</summary>
        public IReadOnlyList<KeyValuePair<string, object?>> Properties { get; }

        public Exception? Exception { get; }

        public override string ToString() => $"[{Level}] {EventName}: {Message}";
    }

    /// <summary>An operation that is starting.</summary>
    public sealed class UpdaterOperationInfo
    {
        internal UpdaterOperationInfo(string name, string? plugin, IReadOnlyList<KeyValuePair<string, object?>> tags, DateTimeOffset startTime)
        {
            Name = name;
            Plugin = plugin;
            Tags = tags;
            StartTime = startTime;
        }

        /// <summary>e.g. <c>updater.check_for_update</c>, <c>updater.hotswap.plan</c>.</summary>
        public string Name { get; }
        public string? Plugin { get; }
        public IReadOnlyList<KeyValuePair<string, object?>> Tags { get; }
        public DateTimeOffset StartTime { get; }
    }

    /// <summary>How an operation ended.</summary>
    public sealed class UpdaterOperationResult
    {
        internal UpdaterOperationResult(UpdaterOperationInfo operation, bool succeeded, string? errorDescription, Exception? exception,
            IReadOnlyList<KeyValuePair<string, object?>> tags, TimeSpan duration)
        {
            Operation = operation;
            Succeeded = succeeded;
            ErrorDescription = errorDescription;
            Exception = exception;
            Tags = tags;
            Duration = duration;
        }

        public UpdaterOperationInfo Operation { get; }
        public bool Succeeded { get; }
        public string? ErrorDescription { get; }
        public Exception? Exception { get; }

        /// <summary>Tags added while the operation ran (results, counts, reasons).</summary>
        public IReadOnlyList<KeyValuePair<string, object?>> Tags { get; }

        public TimeSpan Duration { get; }
    }
}
