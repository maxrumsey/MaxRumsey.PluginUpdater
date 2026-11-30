using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MaxRumsey.PluginUpdater.Diagnostics;
using MaxRumsey.PluginUpdater.Integrity;
using MaxRumsey.PluginUpdater.IO;
using Xunit;

namespace MaxRumsey.PluginUpdater.Tests
{
    internal sealed class CaptureSink : UpdaterTelemetrySink
    {
        private readonly object _gate = new();
        public List<UpdaterLogRecord> Logs { get; } = new();
        public List<UpdaterOperationInfo> Started { get; } = new();
        public List<UpdaterOperationResult> Stopped { get; } = new();

        public override void OnLog(UpdaterLogRecord record) { lock (_gate) Logs.Add(record); }

        public override object? OnOperationStart(UpdaterOperationInfo operation)
        {
            lock (_gate) Started.Add(operation);
            return operation.Name;
        }

        public override void OnOperationStop(object? state, UpdaterOperationResult result)
        {
            Assert.Equal(result.Operation.Name, state); // state round-trips
            lock (_gate) Stopped.Add(result);
        }

        public UpdaterOperationResult Op(string name) => Stopped.Single(s => s.Operation.Name == name);

        public static object? Tag(UpdaterOperationResult r, string key) =>
            r.Tags.Concat(r.Operation.Tags).Where(t => t.Key == key).Select(t => t.Value).LastOrDefault();

        /// <summary>Every string the updater handed to sinks: messages, properties, tags, error descriptions.</summary>
        public IEnumerable<string> AllText()
        {
            static IEnumerable<string> Values(IEnumerable<KeyValuePair<string, object?>> kvs) =>
                kvs.SelectMany(kv => kv.Value switch
                {
                    string s => new[] { s },
                    string[] a => a,
                    _ => Array.Empty<string>(),
                });

            foreach (var l in Logs) { yield return l.Message; foreach (var v in Values(l.Properties)) yield return v; }
            foreach (var s in Started) foreach (var v in Values(s.Tags)) yield return v;
            foreach (var s in Stopped)
            {
                if (s.ErrorDescription != null) yield return s.ErrorDescription;
                foreach (var v in Values(s.Tags)) yield return v;
            }
        }
    }

    internal sealed class ThrowingSink : UpdaterTelemetrySink
    {
        public override void OnLog(UpdaterLogRecord record) => throw new InvalidOperationException("sink broke");
        public override object? OnOperationStart(UpdaterOperationInfo operation) => throw new InvalidOperationException("sink broke");
        public override void OnOperationStop(object? state, UpdaterOperationResult result) => throw new InvalidOperationException("sink broke");
    }

    public class DiagnosticsTests : IDisposable
    {
        private const string VersionUrl = "https://example.test/gui/version.txt?token=secret";
        private const string ZipUrl = "https://example.test/gui/gui.zip";

        private readonly TempDir _tmp = new();
        private readonly FakeHandler _http = new();
        private readonly CaptureSink _sink = new();

        public DiagnosticsTests()
        {
            UpdaterTracker.ResetForTests();
            UpdaterDiagnostics.ResetForTests();
            UpdaterDiagnostics.AddSink(_sink);
            SafeHttp.HandlerOverride = _http;
        }

        public void Dispose()
        {
            SafeHttp.HandlerOverride = null;
            UpdaterDiagnostics.ResetForTests();
            UpdaterTracker.ResetForTests();
            _tmp.Dispose();
        }

        private Updater Init(string? pluginDir = null) => Updater.Initialise(new UpdaterOptions
        {
            Plugin = new FakePlugin(),
            Name = "GUI",
            PluginDllPath = Path.Combine(pluginDir ?? _tmp.Sub("plugin"), "GUI.dll"),
            StateDirectory = Path.Combine(_tmp.Path, "state"),
        });

        [Fact]
        public void Initialise_logs_registration()
        {
            Init();
            var log = _sink.Logs.Single(l => l.EventName == "initialise");
            Assert.Equal("GUI", log.Plugin);
            Assert.Contains(log.Properties, p => p.Key == "IsRecursiveUpdate" && Equals(p.Value, false));
            Assert.DoesNotContain("{", log.Message); // template filled in
        }

        [Fact]
        public async Task Check_emits_span_with_decision_and_strips_query_string()
        {
            _http.Text(VersionUrl, "2.0#" + ZipUrl);
            Assert.True(await Init().CheckForUpdateAsync(VersionUrl, new Version(1, 0)));

            var op = _sink.Op("updater.check_for_update");
            Assert.True(op.Succeeded);
            Assert.Equal("https://example.test/gui/version.txt", CaptureSink.Tag(op, "url"));
            Assert.Equal("newer", CaptureSink.Tag(op, "update.reason"));
            Assert.Equal("2.0", CaptureSink.Tag(op, "version.remote"));
            Assert.Contains(_sink.Logs, l => l.EventName == "check.newer");
            Assert.DoesNotContain(_sink.AllText(), t => t.Contains("token=secret"));
        }

        [Fact]
        public async Task Loop_detection_is_logged_as_warning()
        {
            _http.Text(VersionUrl, "2.0");
            UpdaterTracker.RecordSwap("GUI", new Version(2, 0));
            Assert.False(await Init().CheckForUpdateAsync(VersionUrl, new Version(1, 9)));

            Assert.Contains(_sink.Logs, l => l.EventName == "check.loop_detected" && l.Level == UpdaterLogLevel.Warning);
            Assert.Equal("loop_detected", CaptureSink.Tag(_sink.Op("updater.check_for_update"), "update.reason"));
        }

        [Fact]
        public async Task Failed_check_marks_span_failed()
        {
            var u = Init(); // no route -> 404
            await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => u.CheckForUpdateAsync(VersionUrl, new Version(1, 0)));
            var op = _sink.Op("updater.check_for_update");
            Assert.False(op.Succeeded);
            Assert.IsType<System.Net.Http.HttpRequestException>(op.Exception);
        }

        [Fact]
        public async Task Download_reports_bytes_and_attempt()
        {
            using var key = Release.NewKey();
            var rel = _tmp.Sub("rel");
            Release.CreateSigned(rel, key);
            var zip = Path.Combine(_tmp.Path, "r.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(rel, zip);
            _http.Bytes(ZipUrl, File.ReadAllBytes(zip));

            await Init().DownloadAndExtractAsync(ZipUrl);

            var op = _sink.Op("updater.download");
            Assert.True(op.Succeeded);
            Assert.Equal(1, CaptureSink.Tag(op, "attempt"));
            Assert.Equal(new FileInfo(zip).Length, CaptureSink.Tag(op, "download.bytes"));
            Assert.Equal(5, CaptureSink.Tag(op, "extract.files")); // 3 files + manifest + sig
        }

        [Fact]
        public async Task Verify_failure_carries_integrity_reason()
        {
            using var key = Release.NewKey();
            using var other = Release.NewKey();
            var staged = _tmp.Sub("staged");
            Release.CreateSigned(staged, key);
            var u = Init();
            u.RegisterFolder(staged);

            await Assert.ThrowsAsync<IntegrityException>(() => u.VerifyIntegrityAsync(PublicKey.Export(other)));

            var op = _sink.Op("updater.verify");
            Assert.False(op.Succeeded);
            Assert.Equal("BadSignature", CaptureSink.Tag(op, "integrity.failure"));
            Assert.Contains(_sink.Logs, l => l.EventName == "verify.failed" && l.Level == UpdaterLogLevel.Error);
        }

        [Fact]
        public async Task Install_emits_nested_steps_and_status()
        {
            using var key = Release.NewKey();
            var plugin = _tmp.Sub("plugin");
            Release.CreateSigned(plugin, key, version: 1);
            var staged = _tmp.Sub("staged");
            Release.CreateSigned(staged, key, version: 2);
            var u = Init(plugin);
            u.RegisterFolder(staged);
            await u.VerifyIntegrityAsync(PublicKey.Export(key));

            Assert.True((await u.InstallForRestartAsync()).InstalledForRestart);

            var names = _sink.Stopped.Select(s => s.Operation.Name).ToList();
            Assert.Contains("updater.hotswap.plan", names);
            Assert.Contains("updater.hotswap.apply_files", names);
            Assert.DoesNotContain("updater.hotswap.swap_in_vatsys", names); // install-for-restart never touches vatSys
            var op = _sink.Op("updater.install_for_restart");
            Assert.Equal("RestartRequired", CaptureSink.Tag(op, "hotswap.status"));
            Assert.Equal(true, CaptureSink.Tag(op, "hotswap.installed_for_restart"));
            Assert.Equal(2, CaptureSink.Tag(_sink.Op("updater.hotswap.plan"), "plan.changed")); // GUI.dll, GUI.Shared.dll
        }

        [Fact]
        public async Task Rollback_with_locked_file_leaks_no_user_profile_path()
        {
            using var key = Release.NewKey();
            var plugin = _tmp.Sub("plugin");
            Release.CreateSigned(plugin, key, version: 1);
            File.WriteAllText(Path.Combine(plugin, "obsolete.dat"), "v1");
            Release.Sign(plugin, key, "GUI", 1);
            var staged = _tmp.Sub("staged");
            Release.CreateSigned(staged, key, version: 2);
            var u = Init(plugin);
            u.RegisterFolder(staged);
            await u.VerifyIntegrityAsync(PublicKey.Export(key));

            using (new FileStream(Path.Combine(plugin, "obsolete.dat"), FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.Equal(HotswapStatus.RolledBack, (await u.InstallForRestartAsync()).Status);

            Assert.False(_sink.Op("updater.install_for_restart").Succeeded);
            Assert.Contains(_sink.Logs, l => l.EventName == "rollback.completed");

            // The plugin and staging dirs live under the user profile (temp), so any path that slipped through would show.
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Assert.StartsWith(profile, _tmp.Path, StringComparison.OrdinalIgnoreCase); // precondition for this test
            Assert.DoesNotContain(_sink.AllText(), t => t.IndexOf(profile, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        [Fact]
        public void Paths_in_messages_properties_tags_and_errors_are_scrubbed()
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "secret", "x.dll");
            UpdaterLog.Warn("GUI", "test", "Could not open {Path}", ("Path", path), ("Paths", new[] { path }));
            using (var op = UpdaterLog.StartOperation("test.op", "GUI", ("start", path)))
                op.SetTag("end", path).Fail("failed at " + path);

            var text = _sink.AllText().ToList();
            Assert.Contains(text, t => t == @"Could not open %USERPROFILE%\secret\x.dll");
            // message, 2 properties, 2 tags, error description
            Assert.Equal(6, text.Count(t => t.Contains(@"%USERPROFILE%\secret\x.dll")));
            Assert.DoesNotContain(text, t => t.IndexOf(path, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        [Fact]
        public async Task Throwing_sink_does_not_affect_updates()
        {
            UpdaterDiagnostics.AddSink(new ThrowingSink());
            _http.Text(VersionUrl, "2.0");
            Assert.True(await Init().CheckForUpdateAsync(VersionUrl, new Version(1, 0)));
            Assert.NotEmpty(_sink.Logs); // the healthy sink still gets everything
        }

        [Fact]
        public void No_sinks_means_no_operations_recorded()
        {
            UpdaterDiagnostics.ResetForTests();
            Assert.False(UpdaterLog.StartOperation("x", null).IsRecording);
        }

        [Theory]
        [InlineData("a {X} b {Y}", "a 1 b two")]
        [InlineData("no placeholders", "no placeholders")]
        [InlineData("{Missing} stays", "{Missing} stays")]
        [InlineData("unclosed {X", "unclosed {X")]
        public void Templates_are_formatted(string template, string expected) =>
            Assert.Equal(expected, UpdaterLog.Format(template, new (string, object?)[] { ("X", 1), ("Y", "two") }));

        [Fact]
        public void Scrub_replaces_user_profile_case_insensitively()
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Assert.Equal(@"at %USERPROFILE%\x.cs and %USERPROFILE%\y",
                UpdaterDiagnostics.Scrub($@"at {profile.ToUpperInvariant()}\x.cs and {profile}\y"));
            Assert.Equal("", UpdaterDiagnostics.Scrub(null));
        }

        [Fact]
        public void Scrub_replaces_short_form_user_profile()
        {
            // e.g. GitHub's Windows runners set TEMP to C:\Users\RUNNER~1\AppData\Local\Temp.
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var shortForm = UpdaterDiagnostics.ShortPath(profile);
            if (shortForm is null || string.Equals(shortForm, profile, StringComparison.OrdinalIgnoreCase))
                return; // no distinct 8.3 name on this machine; nothing to check

            Assert.Equal(@"at %USERPROFILE%\AppData\Local\Temp\x.dll",
                UpdaterDiagnostics.Scrub($@"at {shortForm}\AppData\Local\Temp\x.dll"));
        }
    }
}
