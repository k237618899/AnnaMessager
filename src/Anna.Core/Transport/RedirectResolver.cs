using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Anna.Core.Transport
{
    /// <summary>
    /// Resolves HTTP 301/302/307/308 redirects (common with STUN port-flattening DDNS)
    /// before opening WebSocket or Milky HTTP connections, since ClientWebSocket and UWP MessageWebSocket
    /// do not follow HTTP redirects during upgrade.
    /// </summary>
    public static class RedirectResolver
    {
        private static readonly HttpClient ProbeClient = CreateProbeClient();

        private static HttpClient CreateProbeClient()
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false
            };
            return new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(5)
            };
        }

        public static Task<Uri> ResolveWebSocketUriAsync(Uri uri, CancellationToken cancellationToken)
            => ResolveAsync(uri, forWebSocket: true, sendProbe: SendProbeAsync, cancellationToken: cancellationToken);

        public static Task<Uri> ResolveHttpUriAsync(Uri uri, CancellationToken cancellationToken)
            => ResolveAsync(uri, forWebSocket: false, sendProbe: SendProbeAsync, cancellationToken: cancellationToken);

        public static async Task<Uri> ResolveAsync(
            Uri uri,
            bool forWebSocket,
            Func<Uri, CancellationToken, Task<HttpResponseMessage>> sendProbe,
            CancellationToken cancellationToken,
            int maxRedirects = 5)
        {
            if (uri == null) return null;
            if (uri.IsLoopback)
            {
                return forWebSocket ? ToWebSocketScheme(uri, uri.Scheme) : ToHttpScheme(uri);
            }

            var current = ToHttpScheme(uri);
            var originalScheme = uri.Scheme;
            var originalQuery = uri.Query;

            for (var hop = 0; hop < maxRedirects; hop++)
            {
                HttpResponseMessage resp = null;
                try
                {
                    resp = await sendProbe(current, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // If a redirected HTTPS target is actually plaintext HTTP/WS (common with STUN 301/307 rules),
                    // retry once with http:// on the redirected host:port.
                    if (hop > 0 && string.Equals(current.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                    {
                        var plainFallback = new UriBuilder(current) { Scheme = "http", Port = current.IsDefaultPort ? -1 : current.Port }.Uri;
                        try
                        {
                            using (var plainResp = await sendProbe(plainFallback, cancellationToken).ConfigureAwait(false))
                            {
                                current = plainFallback;
                                originalScheme = "http";
                                break;
                            }
                        }
                        catch
                        {
                        }
                    }
                    break;
                }

                using (resp)
                {
                    var code = (int)resp.StatusCode;
                    if (code != 301 && code != 302 && code != 303 && code != 307 && code != 308)
                    {
                        break;
                    }

                    var location = resp.Headers.Location;
                    if (location == null)
                    {
                        break;
                    }

                    var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                    // Preserve original path (e.g., /ws) when STUN redirectors like Lucky drop it to "/"
                    if (forWebSocket &&
                        string.Equals(next.AbsolutePath, "/", StringComparison.Ordinal) &&
                        !string.IsNullOrEmpty(uri.AbsolutePath) &&
                        !string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal))
                    {
                        next = new UriBuilder(next) { Path = uri.AbsolutePath }.Uri;
                    }
                    if (string.IsNullOrEmpty(next.Query) && !string.IsNullOrEmpty(originalQuery))
                    {
                        var b = new UriBuilder(next) { Query = originalQuery.TrimStart('?') };
                        next = b.Uri;
                    }

                    current = ToHttpScheme(next);
                    originalScheme = next.Scheme;
                }
            }

            return forWebSocket ? ToWebSocketScheme(current, originalScheme) : current;
        }

        private static async Task<HttpResponseMessage> SendProbeAsync(Uri httpUri, CancellationToken ct)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, httpUri))
            {
                return await ProbeClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
        }

        internal static Uri ToHttpScheme(Uri uri)
        {
            if (string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase))
            {
                return new UriBuilder(uri) { Scheme = "http", Port = uri.IsDefaultPort ? -1 : uri.Port }.Uri;
            }
            if (string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
            {
                return new UriBuilder(uri) { Scheme = "https", Port = uri.IsDefaultPort ? -1 : uri.Port }.Uri;
            }
            return uri;
        }

        internal static Uri ToWebSocketScheme(Uri uri, string preferredScheme)
        {
            var isTls = string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(preferredScheme, "https", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(preferredScheme, "wss", StringComparison.OrdinalIgnoreCase);

            var targetScheme = isTls ? "wss" : "ws";
            if (string.Equals(uri.Scheme, targetScheme, StringComparison.OrdinalIgnoreCase))
            {
                return uri;
            }

            return new UriBuilder(uri)
            {
                Scheme = targetScheme,
                Port = uri.IsDefaultPort ? -1 : uri.Port
            }.Uri;
        }
    }
}
