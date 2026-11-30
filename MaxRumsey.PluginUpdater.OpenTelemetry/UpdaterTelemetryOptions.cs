using System;
using System.Collections.Generic;
using MaxRumsey.PluginUpdater.Diagnostics;

namespace MaxRumsey.PluginUpdater.OpenTelemetry
{
    /// <summary>Settings for <see cref="UpdaterTelemetry.Enable"/>. Additive-only.</summary>
    public sealed class UpdaterTelemetryOptions
    {
        /// <summary>
        /// OTLP/HTTP base endpoint; <c>/v1/traces</c> and <c>/v1/logs</c> are appended.
        /// Default: <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> if set, else <see cref="DefaultEndpoint"/>
        /// (the OTLP/HTTP port of the Aspire dashboard container).
        /// </summary>
        public Uri? Endpoint { get; set; }

        /// <summary>
        /// OTLP headers as <c>key=value,key2=value2</c>, e.g. <c>x-otlp-api-key=…</c> for an Aspire dashboard with API-key auth.
        /// Default: <c>OTEL_EXPORTER_OTLP_HEADERS</c>.
        /// </summary>
        public string? Headers { get; set; }

        /// <summary><c>service.name</c>. Default <c>vatSys</c>.</summary>
        public string ServiceName { get; set; } = "vatSys";

        /// <summary><c>service.version</c>. Default: vatSys's version.</summary>
        public string? ServiceVersion { get; set; }

        /// <summary>Extra resource attributes. <c>OTEL_RESOURCE_ATTRIBUTES</c> is also honoured.</summary>
        public IDictionary<string, object> ResourceAttributes { get; } = new Dictionary<string, object>();

        public bool EnableLogs { get; set; } = true;

        public bool EnableTraces { get; set; } = true;

        /// <summary>Lowest log level exported. Default Information.</summary>
        public UpdaterLogLevel MinimumLevel { get; set; } = UpdaterLogLevel.Information;

        /// <summary>Per-export timeout. Default 10 seconds.</summary>
        public TimeSpan ExportTimeout { get; set; } = TimeSpan.FromSeconds(10);

        public static readonly Uri DefaultEndpoint = new("http://localhost:4318");
    }

    /// <summary>Result of <see cref="UpdaterTelemetry.Enable"/>. Additive-only.</summary>
    public enum UpdaterTelemetryStatusKind
    {
        Enabled = 1,

        /// <summary>Telemetry was already on (possibly enabled by another plugin); the existing settings stay.</summary>
        AlreadyEnabled = 2,

        /// <summary>OpenTelemetry could not start (usually a missing dependency DLL). Updating is unaffected.</summary>
        Failed = 3,
    }

    public sealed class UpdaterTelemetryStatus
    {
        internal UpdaterTelemetryStatus(UpdaterTelemetryStatusKind kind, string? endpoint, string? error, IReadOnlyList<string>? warnings = null)
        {
            Kind = kind;
            Endpoint = endpoint;
            Error = error;
            Warnings = warnings ?? Array.Empty<string>();
        }

        public UpdaterTelemetryStatusKind Kind { get; }

        /// <summary>The OTLP base endpoint in use.</summary>
        public string? Endpoint { get; }

        /// <summary>Why enabling failed.</summary>
        public string? Error { get; }

        /// <summary>Non-fatal configuration notes (e.g. a gRPC protocol request that was overridden).</summary>
        public IReadOnlyList<string> Warnings { get; }

        public bool IsEnabled => Kind is UpdaterTelemetryStatusKind.Enabled or UpdaterTelemetryStatusKind.AlreadyEnabled;

        public override string ToString() => Kind + (Endpoint is null ? "" : " → " + Endpoint) + (Error is null ? "" : ": " + Error);
    }
}
