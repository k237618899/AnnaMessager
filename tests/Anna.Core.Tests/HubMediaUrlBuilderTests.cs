using System;
using System.Collections.Generic;
using Anna.Core.Backends.AnnaHub;
using Xunit;

namespace Anna.Core.Tests
{
    /// <summary>
    /// Pure URL-assembly tests for AnnaHub media auth: the per-file HMAC "token" must survive,
    /// the Hub user session travels as "access_token", it is never duplicated, and it never leaks
    /// to a third-party host or non-media route.
    /// </summary>
    public sealed class HubMediaUrlBuilderTests
    {
        private const string HubBase = "http://127.0.0.1:9500";
        private const string HubToken = "hub-token";
        private const string HmacUrl = "http://127.0.0.1:9500/media/abc123?token=media.hmac.sig";

        private static string QueryValue(string url, string name)
        {
            var uri = new Uri(url);
            var query = uri.Query;
            if (query.StartsWith("?", StringComparison.Ordinal)) query = query.Substring(1);
            foreach (var pair in query.Split('&'))
            {
                if (pair.Length == 0) continue;
                var eq = pair.IndexOf('=');
                var key = Uri.UnescapeDataString(eq >= 0 ? pair.Substring(0, eq) : pair);
                if (string.Equals(key, name, StringComparison.Ordinal))
                {
                    return eq >= 0 ? Uri.UnescapeDataString(pair.Substring(eq + 1)) : string.Empty;
                }
            }
            return null;
        }

        private static int QueryCount(string url, string name)
        {
            var uri = new Uri(url);
            var query = uri.Query;
            if (query.StartsWith("?", StringComparison.Ordinal)) query = query.Substring(1);
            var count = 0;
            foreach (var pair in query.Split('&'))
            {
                if (pair.Length == 0) continue;
                var eq = pair.IndexOf('=');
                var key = Uri.UnescapeDataString(eq >= 0 ? pair.Substring(0, eq) : pair);
                if (string.Equals(key, name, StringComparison.Ordinal)) count++;
            }
            return count;
        }

        // ---------- EnsureAccessToken ----------

        [Fact]
        public void EnsureAccessToken_AppendsAccessTokenAndPreservesExistingHmacToken()
        {
            var result = HubMediaUrlBuilder.EnsureAccessToken(HmacUrl, HubBase, "user+tok/=");

            Assert.Equal("http://127.0.0.1:9500/media/abc123?token=media.hmac.sig&access_token=user%2Btok%2F%3D", result);
            Assert.Equal("media.hmac.sig", QueryValue(result, "token"));
            Assert.Equal("user+tok/=", QueryValue(result, "access_token"));
            Assert.Equal(1, QueryCount(result, "token"));
            Assert.Equal(1, QueryCount(result, "access_token"));
        }

        [Fact]
        public void EnsureAccessToken_HubUrlWithoutHmac_GetsOnlyAccessToken()
        {
            var result = HubMediaUrlBuilder.EnsureAccessToken("http://127.0.0.1:9500/media/plain.png", HubBase, HubToken);

            Assert.Equal("http://127.0.0.1:9500/media/plain.png?access_token=hub-token", result);
            Assert.Null(QueryValue(result, "token"));
        }

        [Fact]
        public void EnsureAccessToken_KeepsOtherQueryParametersAndEncoding()
        {
            var url = "http://127.0.0.1:9500/media/abc?token=hmac.sig&w=256&name=a%20b&empty=";

            var result = HubMediaUrlBuilder.EnsureAccessToken(url, HubBase, HubToken);

            Assert.StartsWith(url + "&", result);
            Assert.Equal("hmac.sig", QueryValue(result, "token"));
            Assert.Equal("256", QueryValue(result, "w"));
            Assert.Equal("a b", QueryValue(result, "name"));
            Assert.Equal(string.Empty, QueryValue(result, "empty"));
            Assert.Equal(HubToken, QueryValue(result, "access_token"));
        }

        [Fact]
        public void EnsureAccessToken_IsNotDuplicatedWhenAlreadyPresent()
        {
            var url = "http://127.0.0.1:9500/media/abc?token=hmac.sig&access_token=existing";

            var first = HubMediaUrlBuilder.EnsureAccessToken(url, HubBase, HubToken);
            var second = HubMediaUrlBuilder.EnsureAccessToken(first, HubBase, HubToken);

            Assert.Equal(url, first);
            Assert.Equal(url, second);
            Assert.Equal(1, QueryCount(second, "access_token"));
            Assert.Equal("existing", QueryValue(second, "access_token"));
            Assert.Equal("hmac.sig", QueryValue(second, "token"));
        }

        [Fact]
        public void EnsureAccessToken_AppendsBeforeFragment()
        {
            var result = HubMediaUrlBuilder.EnsureAccessToken(HmacUrl + "#section", HubBase, HubToken);

            Assert.Equal("http://127.0.0.1:9500/media/abc123?token=media.hmac.sig&access_token=hub-token#section", result);
            Assert.Equal("#section", new Uri(result).Fragment);
            Assert.Equal("media.hmac.sig", QueryValue(result, "token"));
        }

        [Fact]
        public void EnsureAccessToken_DoesNotMistakeLookalikeParameterNamesForAccessToken()
        {
            var url = "http://127.0.0.1:9500/media/abc?token=hmac.sig&my_access_token=1&access_token_hint=2&redirect=access_token%3Dx";

            var result = HubMediaUrlBuilder.EnsureAccessToken(url, HubBase, HubToken);

            Assert.Equal(1, QueryCount(result, "access_token"));
            Assert.Equal(HubToken, QueryValue(result, "access_token"));
            Assert.Equal("1", QueryValue(result, "my_access_token"));
            Assert.Equal("2", QueryValue(result, "access_token_hint"));
        }

        [Theory]
        [InlineData("https://cdn.thirdparty.test/media/file.png?token=hmac.sig")]
        [InlineData("http://cdn.thirdparty.test/media/file.png?token=hmac.sig")]
        [InlineData("https://127.0.0.1:9500/media/file.png?token=hmac.sig")] // same authority, different scheme
        [InlineData("http://127.0.0.1:9600/media/file.png?token=hmac.sig")] // same host, different port
        [InlineData("http://127.0.0.1.evil.test/media/file.png?token=hmac.sig")] // lookalike host name
        [InlineData("http://evil.test/127.0.0.1:9500/media/file.png?token=hmac.sig")]
        public void EnsureAccessToken_NeverLeaksToThirdPartyHosts(string url)
        {
            var result = HubMediaUrlBuilder.EnsureAccessToken(url, HubBase, HubToken);

            Assert.Equal(url, result);
            Assert.Null(QueryValue(result, "access_token"));
        }

        [Theory]
        [InlineData("http://127.0.0.1:9500/ws")]
        [InlineData("http://127.0.0.1:9500/ws?access_token=other")]
        [InlineData("http://127.0.0.1:9500/api/media/file.png")]
        [InlineData("http://127.0.0.1:9500/media")]
        [InlineData("http://127.0.0.1:9500/mediax/file.png")]
        [InlineData("/media/file.png?token=hmac.sig")]
        [InlineData("media/file.png")]
        [InlineData("base64://AAAA")]
        [InlineData("not a url")]
        public void EnsureAccessToken_LeavesNonHubMediaTargetsUntouched(string url)
        {
            var result = HubMediaUrlBuilder.EnsureAccessToken(url, HubBase, HubToken);

            Assert.Equal(url, result);
        }

        [Fact]
        public void EnsureAccessToken_RequiresTokenAndHubBase()
        {
            Assert.Equal(HmacUrl, HubMediaUrlBuilder.EnsureAccessToken(HmacUrl, HubBase, null));
            Assert.Equal(HmacUrl, HubMediaUrlBuilder.EnsureAccessToken(HmacUrl, HubBase, "   "));
            Assert.Equal(HmacUrl, HubMediaUrlBuilder.EnsureAccessToken(HmacUrl, null, HubToken));
            Assert.Equal(HmacUrl, HubMediaUrlBuilder.EnsureAccessToken(HmacUrl, "", HubToken));
            Assert.Null(HubMediaUrlBuilder.EnsureAccessToken(null, HubBase, HubToken));
            Assert.Equal(string.Empty, HubMediaUrlBuilder.EnsureAccessToken(string.Empty, HubBase, HubToken));
        }

        [Fact]
        public void EnsureAccessToken_HubWithPathInBaseUrl_StillMatchesOrigin()
        {
            var result = HubMediaUrlBuilder.EnsureAccessToken(HmacUrl, "http://127.0.0.1:9500/ws", HubToken);
            Assert.Equal(HmacUrl + "&access_token=hub-token", result);
        }

        [Fact]
        public void EnsureAccessToken_IsCaseInsensitiveForSchemeHostPathAndParameterName()
        {
            var result = HubMediaUrlBuilder.EnsureAccessToken(
                "HTTP://127.0.0.1:9500/Media/abc?token=hmac.sig&ACCESS_TOKEN=existing",
                HubBase,
                HubToken);

            // Existing ACCESS_TOKEN= is treated as the same parameter, so nothing is appended.
            Assert.Equal("HTTP://127.0.0.1:9500/Media/abc?token=hmac.sig&ACCESS_TOKEN=existing", result);
        }

        // ---------- RewriteMediaProxyUrl ----------

        [Fact]
        public void RewriteMediaProxyUrl_Hub_ThirdPartyRaw_WrapsProxyWithOuterAccessTokenAndKeepsInnerHmac()
        {
            const string proxyBase = "http://127.0.0.1:9500/media/proxy";
            const string raw = "https://cdn.thirdparty.test/pic.webp?token=hmac.sig&size=2";

            var result = HubMediaUrlBuilder.RewriteMediaProxyUrl(
                proxyBase, "image", raw, hubMode: true, hubBaseUrl: proxyBase, hubAccessToken: HubToken);

            Assert.StartsWith("http://127.0.0.1:9500/media/proxy/image?url=", result);
            Assert.Equal(raw, QueryValue(result, "url"));
            Assert.Equal(HubToken, QueryValue(result, "access_token"));
            Assert.Equal(1, QueryCount(result, "access_token"));
            Assert.Null(QueryValue(result, "token")); // HMAC stays inside url=, not copied outward

            var inner = QueryValue(result, "url");
            Assert.Null(QueryValue(inner, "access_token")); // third-party host never receives the Hub token
            Assert.Equal("hmac.sig", QueryValue(inner, "token"));
            Assert.Equal("2", QueryValue(inner, "size"));
        }

        [Fact]
        public void RewriteMediaProxyUrl_Hub_ThirdPartyRaw_HmacIsPercentEncodedInsideUrlParameter()
        {
            const string proxyBase = "http://127.0.0.1:9500/media/proxy";
            const string raw = "https://cdn.thirdparty.test/pic.webp?token=a%2Bb%2Fc%3D%3D";

            var result = HubMediaUrlBuilder.RewriteMediaProxyUrl(
                proxyBase, "image", raw, true, proxyBase, HubToken);

            // Raw query string of the outer URL must not contain a second, unencoded "token=".
            var outerQuery = new Uri(result).Query;
            Assert.Contains("url=" + Uri.EscapeDataString(raw), outerQuery);
            Assert.DoesNotContain("token=a", outerQuery);
            Assert.Equal(raw, QueryValue(result, "url"));
            Assert.Equal("a+b/c==", QueryValue(QueryValue(result, "url"), "token"));
        }

        [Fact]
        public void RewriteMediaProxyUrl_Hub_SameOriginMedia_ReturnsDirectWithAccessTokenAndNoWrapping()
        {
            const string proxyBase = "http://127.0.0.1:9500/media/proxy";
            const string raw = "http://127.0.0.1:9500/media/abc123?token=hmac.sig";

            var result = HubMediaUrlBuilder.RewriteMediaProxyUrl(
                proxyBase, "image", raw, true, proxyBase, HubToken);

            Assert.Equal("http://127.0.0.1:9500/media/abc123?token=hmac.sig&access_token=hub-token", result);
            Assert.DoesNotContain("/media/proxy/", result);
            Assert.Equal("hmac.sig", QueryValue(result, "token"));
        }

        [Fact]
        public void RewriteMediaProxyUrl_Hub_IsIdempotentWhenUrlIsAlreadyProxied()
        {
            const string proxyBase = "http://127.0.0.1:9500/media/proxy";
            const string raw = "https://cdn.thirdparty.test/pic.webp?token=hmac.sig";

            var once = HubMediaUrlBuilder.RewriteMediaProxyUrl(proxyBase, "image", raw, true, proxyBase, HubToken);
            var twice = HubMediaUrlBuilder.RewriteMediaProxyUrl(proxyBase, "image", once, true, proxyBase, HubToken);

            Assert.Equal(once, twice);
            Assert.Equal(1, QueryCount(twice, "access_token"));
            Assert.Equal(raw, QueryValue(twice, "url"));
            Assert.Null(QueryValue(QueryValue(twice, "url"), "access_token"));
        }

        [Fact]
        public void RewriteMediaProxyUrl_Hub_AppendsChatMessageAndFileIdsAndSingleAccessToken()
        {
            const string proxyBase = "http://127.0.0.1:9500/media/proxy";
            const string raw = "https://cdn.thirdparty.test/a%20b.ogg?token=hmac.sig";

            var result = HubMediaUrlBuilder.RewriteMediaProxyUrl(
                proxyBase, "audio", raw, true, proxyBase, HubToken,
                chatId: "teams:c&1", messageId: "m-42", fileId: "f-7");

            Assert.Equal(raw, QueryValue(result, "url"));
            Assert.Equal("teams:c&1", QueryValue(result, "chat_id"));
            Assert.Equal("m-42", QueryValue(result, "msg_id"));
            Assert.Equal("f-7", QueryValue(result, "file_id"));
            Assert.Equal(HubToken, QueryValue(result, "access_token"));
            Assert.Equal(1, QueryCount(result, "access_token"));
            Assert.Null(QueryValue(result, "token"));
        }

        [Fact]
        public void RewriteMediaProxyUrl_Hub_NoTokenConfigured_StillWrapsWithoutAccessToken()
        {
            const string proxyBase = "http://127.0.0.1:9500/media/proxy";
            const string raw = "https://cdn.thirdparty.test/pic.webp?token=hmac.sig";

            var result = HubMediaUrlBuilder.RewriteMediaProxyUrl(proxyBase, "image", raw, true, proxyBase, null);

            Assert.StartsWith("http://127.0.0.1:9500/media/proxy/image?url=", result);
            Assert.Equal(raw, QueryValue(result, "url"));
            Assert.Null(QueryValue(result, "access_token"));
        }

        [Fact]
        public void RewriteMediaProxyUrl_NonHub_ThirdPartyRaw_KeepsLegacyWrappingWithoutHubToken()
        {
            const string proxyBase = "https://legacy-proxy.example";
            const string raw = "https://cdn.thirdparty.test/pic.webp?token=hmac.sig";

            var result = HubMediaUrlBuilder.RewriteMediaProxyUrl(
                proxyBase, "image", raw, false, proxyBase, HubToken,
                chatId: "c1", messageId: "m-1", fileId: "f-1");

            Assert.Equal("https://legacy-proxy.example/image?url=" + Uri.EscapeDataString(raw) + "&chat_id=c1&msg_id=m-1&file_id=f-1", result);
            Assert.DoesNotContain("access_token", result);
            Assert.Null(QueryValue(result, "access_token"));
            Assert.Equal(raw, QueryValue(result, "url"));
            Assert.Null(QueryValue(result, "token"));
        }

        [Fact]
        public void RewriteMediaProxyUrl_NonHub_LegacySameHostMediaBypassUnchanged()
        {
            const string proxyBase = "https://legacy-proxy.example";
            const string sameHostMedia = "https://legacy-proxy.example/media/a.png?token=hmac.sig";
            const string sameHostProxy = "https://legacy-proxy.example/media/proxy/image?url=x";

            var direct = HubMediaUrlBuilder.RewriteMediaProxyUrl(proxyBase, "image", sameHostMedia, false, proxyBase, HubToken);
            var wrapped = HubMediaUrlBuilder.RewriteMediaProxyUrl(proxyBase, "image", sameHostProxy, false, proxyBase, HubToken);

            Assert.Equal(sameHostMedia, direct);
            Assert.Equal("https://legacy-proxy.example/image?url=" + Uri.EscapeDataString(sameHostProxy), wrapped);
            Assert.DoesNotContain("access_token", direct);
            Assert.DoesNotContain("access_token", wrapped);
        }

        [Fact]
        public void RewriteMediaProxyUrl_NonHub_LegacyDirectReturnForSameHostMediaHasNoAccessToken()
        {
            // Even when profile.AccessToken exists (Hub token passed in), a non-Hub backend must
            // never receive it; RewriteMediaProxyUrl only attaches it when hubMode is true.
            const string proxyBase = "https://generic-proxy.example";
            const string raw = "https://generic-proxy.example/media/direct.png?token=hmac.sig";

            var result = HubMediaUrlBuilder.RewriteMediaProxyUrl(proxyBase, "image", raw, false, proxyBase, HubToken);

            Assert.Equal(raw, result);
            Assert.DoesNotContain("access_token", result);
        }

        [Fact]
        public void RewriteMediaProxyUrl_BlankInputs_ReturnRawUrl()
        {
            Assert.Equal(HmacUrl, HubMediaUrlBuilder.RewriteMediaProxyUrl(null, "image", HmacUrl, true, HubBase, HubToken));
            Assert.Equal(HmacUrl, HubMediaUrlBuilder.RewriteMediaProxyUrl("", "image", HmacUrl, true, HubBase, HubToken));
            Assert.Equal(string.Empty, HubMediaUrlBuilder.RewriteMediaProxyUrl(HubBase, "image", "", true, HubBase, HubToken));
            Assert.Null(HubMediaUrlBuilder.RewriteMediaProxyUrl(HubBase, "image", null, true, HubBase, HubToken));
        }

        [Fact]
        public void IsHubMediaUrl_OnlyAcceptsSameOriginMediaRoutes()
        {
            Assert.True(HubMediaUrlBuilder.IsHubMediaUrl("http://127.0.0.1:9500/media/a.png?token=hmac", HubBase));
            Assert.True(HubMediaUrlBuilder.IsHubMediaUrl("http://127.0.0.1:9500/media/proxy/image?url=x", HubBase));
            Assert.False(HubMediaUrlBuilder.IsHubMediaUrl("https://cdn.thirdparty.test/media/a.png", HubBase));
            Assert.False(HubMediaUrlBuilder.IsHubMediaUrl("http://127.0.0.1:9500/ws", HubBase));
            Assert.False(HubMediaUrlBuilder.IsHubMediaUrl("/media/a.png", HubBase));
        }

        [Fact]
        public void AppendQuery_PlacesParametersBeforeFragmentAndRespectsExistingSeparators()
        {
            Assert.Equal("http://h/a?x=1&y=2", HubMediaUrlBuilder.AppendQuery("http://h/a?x=1", "y=2"));
            Assert.Equal("http://h/a?y=2", HubMediaUrlBuilder.AppendQuery("http://h/a", "y=2"));
            Assert.Equal("http://h/a?x=1&y=2", HubMediaUrlBuilder.AppendQuery("http://h/a?x=1&", "y=2"));
            Assert.Equal("http://h/a?y=2", HubMediaUrlBuilder.AppendQuery("http://h/a?", "y=2"));
            Assert.Equal("http://h/a?y=2#frag", HubMediaUrlBuilder.AppendQuery("http://h/a#frag", "y=2"));
            Assert.Equal("http://h/a?x=1#frag", HubMediaUrlBuilder.AppendQuery("http://h/a?x=1#frag", null));
        }
    }
}
