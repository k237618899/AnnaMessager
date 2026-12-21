using System;
using System.Text;

namespace Anna.Core.Backends.AnnaHub
{
    /// <summary>
    /// Pure URL builder for AnnaHub media routes. A Hub media URL carries two different credentials:
    /// the per-file HMAC signature (<c>token=...</c>) issued by the server / adapter, and the Hub user
    /// session (<c>access_token=...</c>, the same credential as the WebSocket connection).
    /// This helper only ever appends <c>access_token</c>; it never rewrites, replaces or removes the
    /// media HMAC <c>token</c> (or any other existing query parameter).
    /// </summary>
    public static class HubMediaUrlBuilder
    {
        public const string AccessTokenParameter = "access_token";
        public const string MediaRoutePrefix = "/media/";

        /// <summary>
        /// Adds the Hub user token to an absolute same-origin Hub media URL. The URL is returned
        /// unchanged when it already carries <c>access_token</c>, when it points at a different
        /// authority (third-party host), when its path is not under <c>/media/</c>, or when no
        /// token is configured. Existing query parameters (including the HMAC <c>token</c>) and
        /// any fragment are preserved byte-for-byte.
        /// </summary>
        public static string EnsureAccessToken(string url, string hubBaseUrl, string accessToken)
        {
            if (string.IsNullOrWhiteSpace(url) ||
                string.IsNullOrWhiteSpace(accessToken) ||
                string.IsNullOrWhiteSpace(hubBaseUrl))
            {
                return url;
            }

            Uri uri;
            Uri hubUri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri) ||
                !Uri.TryCreate(hubBaseUrl, UriKind.Absolute, out hubUri))
            {
                return url;
            }

            if (!IsSameOrigin(uri, hubUri))
            {
                return url;
            }

            if (!uri.AbsolutePath.StartsWith(MediaRoutePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return url;
            }

            if (HasQueryParameter(uri, AccessTokenParameter))
            {
                return url;
            }

            return AppendQuery(url, AccessTokenParameter + "=" + Uri.EscapeDataString(accessToken));
        }

        /// <summary>
        /// Rewrites a media URL for the UWP transcode proxy. In Hub mode the proxy lives at
        /// <c>{hubOrigin}/media/proxy</c>, so its outer URL also needs <c>access_token</c>; the
        /// original URL is passed through percent-encoded in <c>url=</c> with its HMAC
        /// <c>token</c> untouched. Same-origin Hub <c>/media/...</c> URLs are not wrapped (they
        /// are returned directly with <c>access_token</c> ensured). In non-Hub mode the legacy
        /// behaviour is preserved and no Hub credential is ever attached.
        /// </summary>
        public static string RewriteMediaProxyUrl(
            string proxyBaseUrl,
            string kind,
            string rawUrl,
            bool hubMode,
            string hubBaseUrl,
            string hubAccessToken,
            string chatId = null,
            string messageId = null,
            string fileId = null)
        {
            if (string.IsNullOrWhiteSpace(proxyBaseUrl) || string.IsNullOrWhiteSpace(rawUrl))
            {
                return rawUrl;
            }

            Uri rawUri;
            var rawIsAbsolute = Uri.TryCreate(rawUrl, UriKind.Absolute, out rawUri);

            if (rawIsAbsolute && hubMode)
            {
                var authBase = !string.IsNullOrWhiteSpace(hubBaseUrl) ? hubBaseUrl : proxyBaseUrl;
                // Same-origin Hub media (including an already-built /media/proxy/... URL, so
                // rewriting is idempotent) stays direct and only gets the user credential.
                if (IsSameOriginMediaUrl(rawUri, authBase))
                {
                    return EnsureAccessToken(rawUrl, authBase, hubAccessToken);
                }
            }
            else if (rawIsAbsolute && !hubMode && IsLegacyDirectProxyBypass(rawUrl, proxyBaseUrl))
            {
                // Preserve the pre-Hub behaviour for custom (non-Hub) transcode proxies.
                return rawUrl;
            }

            var sb = new StringBuilder();
            sb.Append(proxyBaseUrl.TrimEnd('/'));
            sb.Append('/');
            sb.Append(kind);
            sb.Append("?url=");
            sb.Append(Uri.EscapeDataString(rawUrl));

            if (!string.IsNullOrEmpty(chatId))
            {
                sb.Append("&chat_id=");
                sb.Append(Uri.EscapeDataString(chatId));
            }
            if (!string.IsNullOrEmpty(messageId))
            {
                sb.Append("&msg_id=");
                sb.Append(Uri.EscapeDataString(messageId));
            }
            if (!string.IsNullOrWhiteSpace(fileId))
            {
                sb.Append("&file_id=");
                sb.Append(Uri.EscapeDataString(fileId));
            }

            var result = sb.ToString();
            if (hubMode)
            {
                var authBase = !string.IsNullOrWhiteSpace(hubBaseUrl) ? hubBaseUrl : proxyBaseUrl;
                result = EnsureAccessToken(result, authBase, hubAccessToken);
            }
            return result;
        }

        /// <summary>
        /// Returns true when <paramref name="url"/> is an absolute URL on the same authority as
        /// <paramref name="hubBaseUrl"/> whose path is under <c>/media/</c>.
        /// </summary>
        public static bool IsHubMediaUrl(string url, string hubBaseUrl)
        {
            Uri uri;
            if (string.IsNullOrWhiteSpace(url) ||
                string.IsNullOrWhiteSpace(hubBaseUrl) ||
                !Uri.TryCreate(url, UriKind.Absolute, out uri))
            {
                return false;
            }
            return IsSameOriginMediaUrl(uri, hubBaseUrl);
        }

        private static bool IsSameOriginMediaUrl(Uri rawUri, string baseUrl)
        {
            if (rawUri == null || !IsHttp(rawUri)) return false;
            Uri baseUri;
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out baseUri)) return false;
            return string.Equals(rawUri.Authority, baseUri.Authority, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(rawUri.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
                   rawUri.AbsolutePath.StartsWith(MediaRoutePrefix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSameOrigin(Uri uri, Uri baseUri)
        {
            if (uri == null || baseUri == null || !IsHttp(uri) || !IsHttp(baseUri)) return false;
            return string.Equals(uri.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(uri.Authority, baseUri.Authority, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsLegacyDirectProxyBypass(string rawUrl, string proxyBaseUrl)
        {
            Uri proxyBaseUri;
            Uri rawUri;
            if (!Uri.TryCreate(proxyBaseUrl, UriKind.Absolute, out proxyBaseUri) ||
                !Uri.TryCreate(rawUrl, UriKind.Absolute, out rawUri))
            {
                return false;
            }
            // Legacy check kept as-is (Host only, and explicitly excluding /media/proxy/).
            return string.Equals(rawUri.Host, proxyBaseUri.Host, StringComparison.OrdinalIgnoreCase) &&
                   rawUri.AbsolutePath.StartsWith(MediaRoutePrefix, StringComparison.OrdinalIgnoreCase) &&
                   !rawUri.AbsolutePath.StartsWith("/media/proxy/", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsHttp(Uri uri)
        {
            return string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasQueryParameter(Uri uri, string name)
        {
            var query = uri.Query;
            if (string.IsNullOrEmpty(query)) return false;
            if (query[0] == '?') query = query.Substring(1);
            if (query.Length == 0) return false;

            foreach (var pair in query.Split('&'))
            {
                if (pair.Length == 0) continue;
                var eq = pair.IndexOf('=');
                var rawName = eq >= 0 ? pair.Substring(0, eq) : pair;
                string decoded;
                try
                {
                    decoded = Uri.UnescapeDataString(rawName);
                }
                catch
                {
                    decoded = rawName;
                }
                if (string.Equals(decoded, name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Appends raw query parameters to a URL before any fragment, without touching the
        /// existing query string.
        /// </summary>
        public static string AppendQuery(string url, string rawQuery)
        {
            if (string.IsNullOrEmpty(rawQuery)) return url;
            if (url == null) return null;

            var hash = url.IndexOf('#');
            var basePart = hash >= 0 ? url.Substring(0, hash) : url;
            var fragment = hash >= 0 ? url.Substring(hash) : string.Empty;

            string separator;
            if (basePart.IndexOf('?') < 0)
            {
                separator = "?";
            }
            else if (basePart.EndsWith("?", StringComparison.Ordinal) || basePart.EndsWith("&", StringComparison.Ordinal))
            {
                separator = string.Empty;
            }
            else
            {
                separator = "&";
            }
            return basePart + separator + rawQuery + fragment;
        }
    }
}
