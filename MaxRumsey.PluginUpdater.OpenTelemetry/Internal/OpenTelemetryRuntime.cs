using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using MaxRumsey.PluginUpdater.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace MaxRumsey.PluginUpdater.OpenTelemetry.Internal
{
    /// <summary>OpenTelemetry-free handle, so <see cref="UpdaterTelemetry"/> never mentions OTel types.</summary>
    internal interface ITelemetryRuntime : IDisposable
    {
        bool ForceFlush(int timeoutMilliseconds);
    }

    internal static class RuntimeFactory
    {
        // NoInlining: OpenTelemetry types must only be touched after DependencyResolver is hooked.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static ITelemetryRuntime Create(UpdaterTelemetryOptions options, Uri endpoint, string? headers, List<string> warnings) =>
            new OpenTelemetryRuntime(options, endpoint, headers, warnings);
    }

    internal sealed class OpenTelemetryRuntime : ITelemetryRuntime
    {
        private readonly TracerProvider? _tracerProvider;
        private readonly ServiceProvider? _loggingServices;
        private readonly LoggerProvider? _loggerProvider;
        private readonly OpenTelemetrySink _sink;

        public OpenTelemetryRuntime(UpdaterTelemetryOptions options, Uri endpoint, string? headers, List<string> warnings)
        {
            var timeoutMs = (int)Math.Max(1000, Math.Min(int.MaxValue, options.ExportTimeout.TotalMilliseconds));
            var resource = BuildResource(options);

            void Configure(OtlpExporterOptions o, string signal)
            {
                o.Protocol = OtlpExportProtocol.HttpProtobuf; // gRPC needs HTTP/2, which .NET Framework's HttpClient lacks
                o.Endpoint = UpdaterTelemetry.SignalEndpoint(endpoint, signal);
                if (!string.IsNullOrWhiteSpace(headers)) o.Headers = headers;
                o.TimeoutMilliseconds = timeoutMs;
            }

            try
            {
                if (options.EnableTraces)
                {
                    _tracerProvider = Sdk.CreateTracerProviderBuilder()
                        .SetResourceBuilder(resource)
                        .AddSource(UpdaterDiagnostics.SourceName)
                        .AddOtlpExporter(o => Configure(o, "v1/traces"))
                        .Build();
                }

                ILogger? logger = null;
                if (options.EnableLogs)
                {
                    var services = new ServiceCollection();
                    services.AddLogging(b => b
                        .SetMinimumLevel((LogLevel)(int)options.MinimumLevel)
                        .AddOpenTelemetry(o =>
                        {
                            o.SetResourceBuilder(resource);
                            o.IncludeFormattedMessage = true;
                            o.IncludeScopes = true;
                            o.ParseStateValues = true;
                            o.AddOtlpExporter(e => Configure(e, "v1/logs"));
                        }));
                    _loggingServices = services.BuildServiceProvider();
                    _loggerProvider = _loggingServices.GetService<LoggerProvider>();
                    logger = _loggingServices.GetRequiredService<ILoggerFactory>().CreateLogger(UpdaterDiagnostics.SourceName);
                }

                _sink = new OpenTelemetrySink(options.EnableTraces, logger, options.MinimumLevel);
                UpdaterDiagnostics.AddSink(_sink);

                logger?.LogInformation("OpenTelemetry enabled for MaxRumsey.PluginUpdater, exporting to {Endpoint}",
                    endpoint.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped));
                foreach (var w in warnings) logger?.LogWarning("{TelemetryWarning}", w);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public bool ForceFlush(int timeoutMilliseconds)
        {
            var ok = true;
            if (_tracerProvider != null) ok &= _tracerProvider.ForceFlush(timeoutMilliseconds);
            if (_loggerProvider != null) ok &= _loggerProvider.ForceFlush(timeoutMilliseconds);
            return ok;
        }

        public void Dispose()
        {
            if (_sink != null) UpdaterDiagnostics.RemoveSink(_sink);
            _tracerProvider?.Dispose(); // flushes
            _loggingServices?.Dispose(); // disposes the OTel logger provider, which flushes
        }

        private static ResourceBuilder BuildResource(UpdaterTelemetryOptions options)
        {
            // CreateDefault also honours OTEL_RESOURCE_ATTRIBUTES / OTEL_SERVICE_NAME. No host or user names are added.
            var builder = ResourceBuilder.CreateDefault()
                .AddService(options.ServiceName, serviceVersion: options.ServiceVersion ?? HostVersion(), autoGenerateServiceInstanceId: true)
                .AddAttributes(new Dictionary<string, object>
                {
                    ["maxrumsey.plugin_updater.version"] = typeof(UpdaterDiagnostics).Assembly
                        .GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version ?? "",
                });
            if (options.ResourceAttributes.Count > 0) builder.AddAttributes(options.ResourceAttributes);
            return builder;
        }

        private static string? HostVersion()
        {
            try { return Assembly.GetEntryAssembly()?.GetName().Version?.ToString(); }
            catch (Exception ex) when (ex is NotSupportedException or System.Security.SecurityException) { return null; }
        }
    }
}
