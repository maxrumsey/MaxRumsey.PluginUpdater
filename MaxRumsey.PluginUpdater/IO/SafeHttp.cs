using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MaxRumsey.PluginUpdater.IO
{
    /// <summary>
    /// HTTPS-only GETs. Redirects are followed manually so every hop is checked to be HTTPS
    /// (.NET Framework's handler would otherwise follow an https→http redirect).
    /// </summary>
    internal static class SafeHttp
    {
        public const int MaxRedirects = 5;

        private static readonly Lazy<HttpClient> Shared = new(() =>
            new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan });

        /// <summary>Test hook: when set, requests go through this handler instead of the network.</summary>
        internal static HttpMessageHandler? HandlerOverride { get; set; }

        private static HttpClient Client =>
            HandlerOverride is { } h ? new HttpClient(h, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan } : Shared.Value;

        public static Uri RequireHttps(string? url, string what)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                throw new ArgumentException($"{what} is not a valid absolute URL.", nameof(url));
            if (!IsHttps(uri))
                throw new ArgumentException($"{what} must use HTTPS: {uri}", nameof(url));
            return uri;
        }

        public static bool IsHttps(Uri uri) => string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

        /// <summary>GET with headers read; the caller owns (and must dispose) the successful response.</summary>
        public static async Task<HttpResponseMessage> GetAsync(Uri uri, CancellationToken cancellationToken)
        {
            var client = Client;
            for (var hop = 0; ; hop++)
            {
                if (!IsHttps(uri)) throw new HttpRequestException($"Refusing non-HTTPS URL: {uri}");

                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

                var code = (int)response.StatusCode;
                if (code is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    response.Dispose();
                    if (hop >= MaxRedirects) throw new HttpRequestException($"Too many redirects fetching {uri}.");
                    uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    response.Dispose();
                    throw new HttpRequestException($"GET {uri} returned {code} {response.ReasonPhrase}.");
                }
                return response;
            }
        }

        public static async Task<string> GetStringAsync(Uri uri, int maxBytes, CancellationToken cancellationToken)
        {
            using var response = await GetAsync(uri, cancellationToken).ConfigureAwait(false);
            using var ms = new MemoryStream();
            using (var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
            {
                await CopyCappedAsync(body, ms, maxBytes, cancellationToken).ConfigureAwait(false);
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        /// <summary>Downloads to <paramref name="path"/> (created new), enforcing <paramref name="maxBytes"/> on both Content-Length and bytes read.</summary>
        public static async Task DownloadToFileAsync(Uri uri, string path, long maxBytes, CancellationToken cancellationToken)
        {
            using var response = await GetAsync(uri, cancellationToken).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is long declared && declared > maxBytes)
                throw new InvalidDataException($"Download is {declared} bytes (limit {maxBytes}).");

            using var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await CopyCappedAsync(body, file, maxBytes, cancellationToken).ConfigureAwait(false);
        }

        private static async Task CopyCappedAsync(Stream input, Stream output, long maxBytes, CancellationToken cancellationToken)
        {
            var buffer = new byte[81920];
            long total = 0;
            int n;
            while ((n = await input.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += n;
                if (total > maxBytes) throw new InvalidDataException($"Response exceeds {maxBytes} bytes.");
                await output.WriteAsync(buffer, 0, n, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>A token that cancels on the caller's token or after <paramref name="timeout"/>.</summary>
        public static CancellationTokenSource WithTimeout(TimeSpan timeout, CancellationToken cancellationToken)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan) cts.CancelAfter(timeout);
            return cts;
        }
    }
}
