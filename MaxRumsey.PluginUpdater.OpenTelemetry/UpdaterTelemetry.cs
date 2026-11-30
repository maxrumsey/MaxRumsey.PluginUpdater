using System;
using System.Collections.Generic;
using MaxRumsey.PluginUpdater.OpenTelemetry.Internal;

namespace MaxRumsey.PluginUpdater.OpenTelemetry
{
    /// <summary>
    /// Opt-in OpenTelemetry export (logs + traces over OTLP/HTTP) for MaxRumsey.PluginUpdater.
    /// <para>
    /// Process-wide: the first <see cref="Enable"/> wins; later calls (from any plugin) return
    /// <see cref="UpdaterTelemetryStatusKind.AlreadyEnabled"/>. Never throws: if OpenTelemetry can't load, the result
    /// is <see cref="UpdaterTelemetryStatusKind.Failed"/> and updating carries on without telemetry.
    /// </para>
    /// Don't call <see cref="Disable"/> from a plugin's Dispose: during a hot-swap that would cut off the swap's own
    /// trace. Telemetry is flushed automatically when vatSys exits.
    /// </summary>
    public static class UpdaterTelemetry
    {
        // Deliberately no OpenTelemetry types in this class's fields or signatures: it must JIT before the
        // dependency resolver is hooked.
        private static readonly object Gate = new();
        private static ITelemetryRuntime? _runtime;
        private static string? _endpoint;
        private static bool _exitHooked;

        public const string OtlpEndpointEnvironmentVariable = "OTEL_EXPORTER_OTLP_ENDPOINT";
        public const string OtlpHeadersEnvironmentVariable = "OTEL_EXPORTER_OTLP_HEADERS";
        public const string OtlpProtocolEnvironmentVariable = "OTEL_EXPORTER_OTLP_PROTOCOL";

        public static bool IsEnabled { get { lock (Gate) return _runtime != null; } }

        /// <summary>Starts exporting the updater's logs and traces. See the class remarks.</summary>
        public static UpdaterTelemetryStatus Enable(UpdaterTelemetryOptions? options = null)
        {
            lock (Gate)
            {
                if (_runtime != null)
                    return new UpdaterTelemetryStatus(UpdaterTelemetryStatusKind.AlreadyEnabled, _endpoint, null);

                options ??= new UpdaterTelemetryOptions();
                var warnings = new List<string>();
                Uri endpoint;
                try
                {
                    endpoint = ResolveEndpoint(options, warnings);
                }
                catch (Exception ex) when (ex is UriFormatException or ArgumentException)
                {
                    return new UpdaterTelemetryStatus(UpdaterTelemetryStatusKind.Failed, null, "Invalid OTLP endpoint: " + ex.Message);
                }
                var headers = options.Headers ?? Environment.GetEnvironmentVariable(OtlpHeadersEnvironmentVariable);
                var safeEndpoint = endpoint.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);

                try
                {
                    DependencyResolver.EnsureHooked();
                    _runtime = RuntimeFactory.Create(options, endpoint, headers, warnings);
                    _endpoint = safeEndpoint;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                {
                    var root = ex is TypeInitializationException { InnerException: { } inner } ? inner : ex;
                    System.Diagnostics.Trace.TraceWarning("PluginUpdater: OpenTelemetry could not start: " + root);
                    return new UpdaterTelemetryStatus(UpdaterTelemetryStatusKind.Failed, safeEndpoint,
                        root.GetType().Name + ": " + root.Message, warnings);
                }

                if (!_exitHooked)
                {
                    _exitHooked = true;
                    AppDomain.CurrentDomain.ProcessExit += (_, _) => Disable();
                }

                return new UpdaterTelemetryStatus(UpdaterTelemetryStatusKind.Enabled, safeEndpoint, null, warnings);
            }
        }

        /// <summary>Exports anything buffered. Returns false on timeout or when telemetry is off.</summary>
        public static bool ForceFlush(TimeSpan timeout)
        {
            ITelemetryRuntime? runtime;
            lock (Gate) runtime = _runtime;
            return runtime != null && runtime.ForceFlush(ClampMs(timeout));
        }

        /// <summary>Flushes and stops telemetry. <see cref="Enable"/> may be called again afterwards.</summary>
        public static void Disable()
        {
            ITelemetryRuntime? runtime;
            lock (Gate)
            {
                runtime = _runtime;
                _runtime = null;
                _endpoint = null;
            }
            try { runtime?.Dispose(); }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                System.Diagnostics.Trace.TraceWarning("PluginUpdater: OpenTelemetry shutdown failed: " + ex.Message);
            }
        }

        internal static Uri ResolveEndpoint(UpdaterTelemetryOptions options, List<string> warnings)
        {
            var protocol = Environment.GetEnvironmentVariable(OtlpProtocolEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(protocol) && !protocol!.Trim().Equals("http/protobuf", StringComparison.OrdinalIgnoreCase))
                warnings.Add($"{OtlpProtocolEnvironmentVariable}={protocol} ignored: only http/protobuf works on .NET Framework.");

            if (options.Endpoint != null) return Validate(options.Endpoint);

            var fromEnv = Environment.GetEnvironmentVariable(OtlpEndpointEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(fromEnv)) return Validate(new Uri(fromEnv!.Trim(), UriKind.Absolute));

            return UpdaterTelemetryOptions.DefaultEndpoint;

            static Uri Validate(Uri uri)
            {
                if (!uri.IsAbsoluteUri || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    throw new ArgumentException($"OTLP endpoint must be an absolute http(s) URL: {uri}");
                return uri;
            }
        }

        /// <summary><c>http://host:4318</c> + <c>v1/traces</c> → <c>http://host:4318/v1/traces</c> (keeps any base path).</summary>
        internal static Uri SignalEndpoint(Uri baseEndpoint, string signalPath)
        {
            var text = baseEndpoint.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');
            return new Uri(text + "/" + signalPath);
        }

        private static int ClampMs(TimeSpan t) =>
            t <= TimeSpan.Zero ? 0 : t.TotalMilliseconds >= int.MaxValue ? int.MaxValue : (int)t.TotalMilliseconds;
    }
}
