using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using MaxRumsey.PluginUpdater.Diagnostics;
using MaxRumsey.PluginUpdater.Integrity;
using MaxRumsey.PluginUpdater.IO;
using MaxRumsey.PluginUpdater.OpenTelemetry;
using MaxRumsey.PluginUpdater.OpenTelemetry.Internal;
using Xunit;

namespace MaxRumsey.PluginUpdater.Tests
{
    /// <summary>A localhost OTLP/HTTP endpoint that records what it receives.</summary>
    internal sealed class FakeOtlpCollector : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;

        public FakeOtlpCollector()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            _listener.Prefixes.Add($"http://localhost:{Port}/");
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
                    catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { break; }

                    using var ms = new MemoryStream();
                    ctx.Request.InputStream.CopyTo(ms);
                    Received.Add((ctx.Request.Url!.AbsolutePath, ctx.Request.ContentType ?? "", ms.ToArray(),
                        ctx.Request.Headers["x-otlp-api-key"]));
                    ctx.Response.StatusCode = 200;
                    ctx.Response.Close();
                }
            });
        }

        public int Port { get; }
        public Uri Endpoint => new($"http://localhost:{Port}");
        public ConcurrentBag<(string Path, string ContentType, byte[] Body, string? ApiKey)> Received { get; } = new();

        /// <summary>OTLP protobuf carries strings as raw UTF-8, so a byte search finds names and values.</summary>
        public bool AnyBodyContains(string path, string text) =>
            Received.Where(r => r.Path == path).Any(r => Encoding.UTF8.GetString(r.Body).IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0);

        /// <summary>What was received, with the printable strings from each body, for assertion messages.</summary>
        public string Dump()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Environment: TEMP={System.IO.Path.GetTempPath()} USERPROFILE={Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)}");
            foreach (var r in Received.OrderBy(r => r.Path, StringComparer.Ordinal))
            {
                sb.AppendLine($"--- {r.Path} ({r.ContentType}, {r.Body.Length} bytes, key={r.ApiKey ?? "<none>"})");
                var run = new StringBuilder();
                foreach (var ch in Encoding.UTF8.GetString(r.Body))
                {
                    if (!char.IsControl(ch) && ch != '�') { run.Append(ch); continue; }
                    if (run.Length >= 4) sb.Append("  ").AppendLine(run.ToString());
                    run.Clear();
                }
                if (run.Length >= 4) sb.Append("  ").AppendLine(run.ToString());
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
            _loop.Wait(TimeSpan.FromSeconds(5));
        }
    }

    public class OpenTelemetryAddOnTests : IDisposable
    {
        private const string VersionUrl = "https://example.test/gui/version.txt";
        private readonly TempDir _tmp = new();
        private readonly FakeHandler _http = new();

        public OpenTelemetryAddOnTests()
        {
            UpdaterTelemetry.Disable();
            UpdaterTracker.ResetForTests();
            UpdaterDiagnostics.ResetForTests();
            SafeHttp.HandlerOverride = _http;
        }

        public void Dispose()
        {
            UpdaterTelemetry.Disable();
            SafeHttp.HandlerOverride = null;
            UpdaterDiagnostics.ResetForTests();
            UpdaterTracker.ResetForTests();
            _tmp.Dispose();
        }

        private Updater Init(string plugin) => Updater.Initialise(new UpdaterOptions
        {
            Plugin = new FakePlugin(),
            Name = "GUI",
            PluginDllPath = Path.Combine(plugin, "GUI.dll"),
            StateDirectory = Path.Combine(_tmp.Path, "state"),
        });

        [Fact]
        public async Task Exports_logs_and_traces_over_otlp_http_without_user_paths()
        {
            using var collector = new FakeOtlpCollector();
            var status = UpdaterTelemetry.Enable(new UpdaterTelemetryOptions
            {
                Endpoint = collector.Endpoint,
                Headers = "x-otlp-api-key=test-key",
                ServiceName = "vatSys-test",
                MinimumLevel = UpdaterLogLevel.Debug,
            });
            Assert.Equal(UpdaterTelemetryStatusKind.Enabled, status.Kind);
            Assert.True(UpdaterTelemetry.IsEnabled);
            Assert.Equal(UpdaterTelemetryStatusKind.AlreadyEnabled, UpdaterTelemetry.Enable().Kind);

            // A check, then an install that rolls back on a locked file.
            _http.Text(VersionUrl, "2.0");
            using var key = Release.NewKey();
            var plugin = _tmp.Sub("plugin");
            Release.CreateSigned(plugin, key, version: 1);
            File.WriteAllText(Path.Combine(plugin, "obsolete.dat"), "v1");
            Release.Sign(plugin, key, "GUI", 1);
            var staged = _tmp.Sub("staged");
            Release.CreateSigned(staged, key, version: 2);

            var u = Init(plugin);
            Assert.True(await u.CheckForUpdateAsync(VersionUrl, new Version(1, 0)), "CheckForUpdateAsync did not report an update");
            u.RegisterFolder(staged);
            await u.VerifyIntegrityAsync(PublicKey.Export(key));
            using (new FileStream(Path.Combine(plugin, "obsolete.dat"), FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.Equal(HotswapStatus.RolledBack, (await u.InstallForRestartAsync()).Status);

            // Emit a user-profile path explicitly. Nothing above is guaranteed to: File.Move's IOException carries no
            // path, and stack-trace source paths are only under the profile on a dev machine, not on CI.
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var secret = Path.Combine(profile, "secret", "x.dll");
            UpdaterLog.Warn("GUI", "test.path", "Could not open {Path}", ("Path", secret));
            using (var op = UpdaterLog.StartOperation("test.op", "GUI", ("start", secret)))
                op.Fail("failed at " + secret);

            Assert.True(UpdaterTelemetry.ForceFlush(TimeSpan.FromSeconds(15)), "ForceFlush timed out or failed\n" + collector.Dump());
            UpdaterTelemetry.Disable();
            Assert.False(UpdaterTelemetry.IsEnabled);

            Assert.Contains(collector.Received, r => r.Path == "/v1/traces" && r.ContentType.StartsWith("application/x-protobuf", StringComparison.Ordinal));
            Assert.Contains(collector.Received, r => r.Path == "/v1/logs" && r.ContentType.StartsWith("application/x-protobuf", StringComparison.Ordinal));
            Assert.All(collector.Received, r => Assert.Equal("test-key", r.ApiKey));

            void AssertBody(string path, string text) =>
                Assert.True(collector.AnyBodyContains(path, text), $"{path} has no body containing '{text}'\n{collector.Dump()}");

            AssertBody("/v1/traces", "updater.check_for_update");
            AssertBody("/v1/traces", "updater.hotswap.apply_files");
            AssertBody("/v1/traces", "vatSys-test");
            AssertBody("/v1/logs", "check.newer");
            AssertBody("/v1/logs", "rollback.completed");
            AssertBody("/v1/logs", @"%USERPROFILE%\secret\x.dll");
            AssertBody("/v1/traces", @"%USERPROFILE%\secret\x.dll");

            Assert.False(collector.AnyBodyContains("/v1/logs", profile), "user profile path leaked into logs\n" + collector.Dump());
            Assert.False(collector.AnyBodyContains("/v1/traces", profile), "user profile path leaked into traces\n" + collector.Dump());
        }

        [Fact]
        public void Enable_after_disable_works_again()
        {
            using var collector = new FakeOtlpCollector();
            Assert.Equal(UpdaterTelemetryStatusKind.Enabled, UpdaterTelemetry.Enable(new UpdaterTelemetryOptions { Endpoint = collector.Endpoint }).Kind);
            UpdaterTelemetry.Disable();
            Assert.False(UpdaterDiagnostics.HasSinks);
            Assert.Equal(UpdaterTelemetryStatusKind.Enabled, UpdaterTelemetry.Enable(new UpdaterTelemetryOptions { Endpoint = collector.Endpoint }).Kind);
            Assert.True(UpdaterDiagnostics.HasSinks);
        }

        [Fact]
        public void Bad_endpoint_fails_without_throwing()
        {
            var status = UpdaterTelemetry.Enable(new UpdaterTelemetryOptions { Endpoint = new Uri("ftp://example.test") });
            Assert.Equal(UpdaterTelemetryStatusKind.Failed, status.Kind);
            Assert.False(UpdaterTelemetry.IsEnabled);
        }

        [Theory]
        [InlineData("http://localhost:4318", "v1/traces", "http://localhost:4318/v1/traces")]
        [InlineData("http://localhost:4318/", "v1/logs", "http://localhost:4318/v1/logs")]
        [InlineData("https://collector.test/otlp", "v1/traces", "https://collector.test/otlp/v1/traces")]
        public void Signal_endpoints_are_appended(string baseUrl, string signal, string expected) =>
            Assert.Equal(expected, UpdaterTelemetry.SignalEndpoint(new Uri(baseUrl), signal).AbsoluteUri);

        [Fact]
        public void Grpc_protocol_env_is_overridden_with_a_warning()
        {
            var previous = Environment.GetEnvironmentVariable(UpdaterTelemetry.OtlpProtocolEnvironmentVariable);
            Environment.SetEnvironmentVariable(UpdaterTelemetry.OtlpProtocolEnvironmentVariable, "grpc");
            try
            {
                var warnings = new List<string>();
                UpdaterTelemetry.ResolveEndpoint(new UpdaterTelemetryOptions(), warnings);
                Assert.Contains(warnings, w => w.Contains("grpc"));
            }
            finally
            {
                Environment.SetEnvironmentVariable(UpdaterTelemetry.OtlpProtocolEnvironmentVariable, previous);
            }
        }

        [Theory]
        [InlineData("System.Memory, Version=4.0.1.2, Culture=neutral, PublicKeyToken=cc7b13ffcd2ddd51",
                    "System.Memory, Version=4.0.2.0, Culture=neutral, PublicKeyToken=cc7b13ffcd2ddd51", true)]
        [InlineData("System.Memory, Version=4.0.2.0, Culture=neutral, PublicKeyToken=cc7b13ffcd2ddd51",
                    "System.Memory, Version=4.0.1.1, Culture=neutral, PublicKeyToken=cc7b13ffcd2ddd51", false)] // vatSys's older copy
        [InlineData("System.Memory, Version=4.0.1.2, Culture=neutral, PublicKeyToken=cc7b13ffcd2ddd51",
                    "System.Memory, Version=4.0.2.0, Culture=neutral, PublicKeyToken=0000000000000000", false)] // different key
        [InlineData("System.Memory, Version=4.0.1.2, Culture=neutral, PublicKeyToken=cc7b13ffcd2ddd51",
                    "System.Buffers, Version=4.0.2.0, Culture=neutral, PublicKeyToken=cc7b13ffcd2ddd51", false)]
        public void Resolver_accepts_same_name_and_key_with_equal_or_higher_version(string requested, string candidate, bool ok) =>
            Assert.Equal(ok, DependencyResolver.Acceptable(new AssemblyName(requested), new AssemblyName(candidate)));
    }
}
