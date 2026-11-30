using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxRumsey.PluginUpdater.Integrity;
using MaxRumsey.PluginUpdater.IO;
using Xunit;

namespace MaxRumsey.PluginUpdater.Tests
{
    internal sealed class FakeHandler : HttpMessageHandler
    {
        public Dictionary<string, Func<HttpResponseMessage>> Routes { get; } = new();
        public List<string> Requested { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Requested.Add(url);
            return Task.FromResult(Routes.TryGetValue(url, out var f) ? f() : new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        public void Text(string url, string body) => Routes[url] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };

        public void Bytes(string url, byte[] body) => Routes[url] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

        public void Redirect(string from, string to) => Routes[from] = () =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri(to);
            return r;
        };
    }

    public class CheckAndDownloadTests : IDisposable
    {
        private const string VersionUrl = "https://example.test/gui/version.txt";
        private const string ZipUrl = "https://example.test/gui/gui.zip";

        private readonly TempDir _tmp = new();
        private readonly FakeHandler _http = new();

        public CheckAndDownloadTests()
        {
            UpdaterTracker.ResetForTests();
            SafeHttp.HandlerOverride = _http;
        }

        public void Dispose()
        {
            SafeHttp.HandlerOverride = null;
            UpdaterTracker.ResetForTests();
            _tmp.Dispose();
        }

        private Updater Init(int maxAttempts = 2, long maxDownload = 10_000_000) =>
            Updater.Initialise(new UpdaterOptions
            {
                Plugin = new FakePlugin(),
                Name = "GUI",
                PluginDllPath = Path.Combine(_tmp.Sub("plugin"), "GUI.dll"),
                StateDirectory = Path.Combine(_tmp.Path, "state"),
                MaxAttemptsPerSession = maxAttempts,
                MaxDownloadBytes = maxDownload,
            });

        private byte[] SignedReleaseZip(System.Security.Cryptography.ECDsa key, long version = 2)
        {
            var rel = _tmp.Sub("release" + Guid.NewGuid().ToString("N"));
            Release.CreateSigned(rel, key, version: version);
            var zip = Path.Combine(_tmp.Path, Guid.NewGuid().ToString("N") + ".zip");
            ZipFile.CreateFromDirectory(rel, zip);
            return File.ReadAllBytes(zip);
        }

        [Theory]
        [InlineData("1.2.3", "1.2.3", null)]
        [InlineData(" 1.2.3#https://x.test/a.zip \r\n", "1.2.3", "https://x.test/a.zip")]
        [InlineData("﻿2.0#", "2.0", null)]
        public void Parses_version_responses(string body, string version, string? url)
        {
            Assert.True(Updater.TryParseVersionResponse(body, out var v, out var u));
            Assert.Equal(Version.Parse(version), v);
            Assert.Equal(url, u);
        }

        [Theory]
        [InlineData("")]
        [InlineData("banana")]
        [InlineData("1.2.3#http://insecure.test/a.zip")]
        [InlineData("1.2.3#not a url")]
        public void Rejects_bad_version_responses(string body) =>
            Assert.False(Updater.TryParseVersionResponse(body, out _, out _));

        [Fact]
        public async Task Newer_remote_returns_true_and_stores_url()
        {
            _http.Text(VersionUrl, "1.3.0#" + ZipUrl);
            var u = Init();
            Assert.True(await u.CheckForUpdateAsync(VersionUrl, new Version(1, 2, 0)));
            Assert.Equal(new Version(1, 3, 0), u.LatestVersion);
            Assert.Equal(ZipUrl, u.DownloadUrl);
        }

        [Fact]
        public async Task Same_or_older_remote_returns_false()
        {
            _http.Text(VersionUrl, "1.2.0");
            var u = Init();
            Assert.False(await u.CheckForUpdateAsync(VersionUrl, new Version(1, 2, 0)));
            Assert.False(await u.CheckForUpdateAsync(VersionUrl, new Version(1, 3, 0)));
        }

        [Fact]
        public async Task Http_urls_and_https_to_http_redirects_are_refused()
        {
            var u = Init();
            await Assert.ThrowsAsync<ArgumentException>(() => u.CheckForUpdateAsync("http://example.test/v.txt", new Version(1, 0)));

            _http.Redirect(VersionUrl, "http://example.test/v.txt");
            await Assert.ThrowsAsync<HttpRequestException>(() => u.CheckForUpdateAsync(VersionUrl, new Version(1, 0)));
            Assert.DoesNotContain("http://example.test/v.txt", _http.Requested);
        }

        [Fact]
        public async Task Https_redirects_are_followed()
        {
            _http.Redirect(VersionUrl, "https://cdn.example.test/v.txt");
            _http.Text("https://cdn.example.test/v.txt", "9.0");
            Assert.True(await Init().CheckForUpdateAsync(VersionUrl, new Version(1, 0)));
        }

        [Fact]
        public async Task Update_loop_is_detected_and_remembered()
        {
            _http.Text(VersionUrl, "2.0#" + ZipUrl);
            // We already hot-swapped to "2.0", but the new build still reports 1.9.
            UpdaterTracker.RecordSwap("GUI", new Version(2, 0));
            var u = Init();
            Assert.True(u.IsRecursiveUpdate);

            Assert.False(await u.CheckForUpdateAsync(VersionUrl, new Version(1, 9)));
            Assert.True(new StateStore(Path.Combine(_tmp.Path, "state")).IsFailed("GUI", new Version(2, 0)));

            // A genuinely newer release afterwards is still offered.
            _http.Text(VersionUrl, "2.1#" + ZipUrl);
            Assert.True(await u.CheckForUpdateAsync(VersionUrl, new Version(1, 9)));
        }

        [Fact]
        public async Task Previously_failed_version_is_skipped_across_sessions()
        {
            new StateStore(Path.Combine(_tmp.Path, "state")).RecordFailure("GUI", new Version(3, 0));
            _http.Text(VersionUrl, "3.0");
            Assert.False(await Init().CheckForUpdateAsync(VersionUrl, new Version(2, 0)));
        }

        [Fact]
        public async Task Download_extract_verify_round_trip()
        {
            using var key = Release.NewKey();
            _http.Text(VersionUrl, "1.1#" + ZipUrl);
            _http.Bytes(ZipUrl, SignedReleaseZip(key));

            var u = Init();
            Assert.True(await u.CheckForUpdateAsync(VersionUrl, new Version(1, 0)));
            await u.DownloadAndExtractAsync();

            var staged = u.StagingDirectory!;
            Assert.StartsWith(Path.Combine(_tmp.Path, "state", "staging", "GUI"), staged);
            Assert.True(File.Exists(Path.Combine(staged, "GUI.dll")));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(staged)!, "*.zip")); // temp zip removed

            await u.VerifyIntegrityAsync(PublicKey.Export(key));
            Assert.True(u.IsVerified);

            u.DiscardStaged();
            Assert.False(Directory.Exists(staged));
            Assert.Null(u.StagingDirectory);
        }

        [Fact]
        public async Task Second_download_replaces_previous_staging_and_clears_verification()
        {
            using var key = Release.NewKey();
            _http.Bytes(ZipUrl, SignedReleaseZip(key));
            var u = Init();

            await u.DownloadAndExtractAsync(ZipUrl);
            var first = u.StagingDirectory!;
            await u.VerifyIntegrityAsync(PublicKey.Export(key));

            await u.DownloadAndExtractAsync(ZipUrl);
            Assert.NotEqual(first, u.StagingDirectory);
            Assert.False(Directory.Exists(first));
            Assert.False(u.IsVerified);
        }

        [Fact]
        public async Task Oversize_download_is_rejected_and_cleaned_up()
        {
            using var key = Release.NewKey();
            var zip = SignedReleaseZip(key);
            _http.Bytes(ZipUrl, zip);
            var u = Init(maxDownload: zip.Length - 1);

            await Assert.ThrowsAsync<InvalidDataException>(() => u.DownloadAndExtractAsync(ZipUrl));
            Assert.Null(u.StagingDirectory);
            var root = Path.Combine(_tmp.Path, "state", "staging", "GUI");
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }

        [Fact]
        public async Task Attempt_cap_stops_downloads_and_checks()
        {
            _http.Text(VersionUrl, "5.0#" + ZipUrl); // zip route missing -> 404
            var u = Init(maxAttempts: 1);

            Assert.True(await u.CheckForUpdateAsync(VersionUrl, new Version(1, 0)));
            await Assert.ThrowsAsync<HttpRequestException>(() => u.DownloadAndExtractAsync());

            Assert.False(await u.CheckForUpdateAsync(VersionUrl, new Version(1, 0)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => u.DownloadAndExtractAsync());
        }

        [Fact]
        public async Task Unwritable_plugin_directory_is_not_offered_an_update()
        {
            _http.Text(VersionUrl, "5.0#" + ZipUrl);
            var u = Init();

            // Simulate Program Files without elevation: deny creating files in the plugin directory.
            var dir = new DirectoryInfo(u.PluginDirectory);
            var deny = new System.Security.AccessControl.FileSystemAccessRule(
                System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                System.Security.AccessControl.FileSystemRights.CreateFiles,
                System.Security.AccessControl.AccessControlType.Deny);
            var acl = dir.GetAccessControl();
            acl.AddAccessRule(deny);
            dir.SetAccessControl(acl);
            try
            {
                Assert.False(await u.CheckForUpdateAsync(VersionUrl, new Version(1, 0)));
            }
            finally
            {
                acl = dir.GetAccessControl();
                acl.RemoveAccessRule(deny);
                dir.SetAccessControl(acl);
            }

            // Once writable again, the update is offered.
            Assert.True(await u.CheckForUpdateAsync(VersionUrl, new Version(1, 0)));
        }

        [Fact]
        public async Task Download_without_url_throws()
        {
            _http.Text(VersionUrl, "5.0");
            var u = Init();
            await u.CheckForUpdateAsync(VersionUrl, new Version(1, 0));
            await Assert.ThrowsAsync<InvalidOperationException>(() => u.DownloadAndExtractAsync());
        }
    }
}
