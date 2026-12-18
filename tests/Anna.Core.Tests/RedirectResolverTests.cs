using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Anna.Core.Transport;
using Xunit;

namespace Anna.Core.Tests
{
    public sealed class RedirectResolverTests
    {
        [Fact]
        public async Task ResolveAsync_Follows301And302Redirects_ToStunPortAndPreservesQuery()
        {
            var input = new Uri("wss://home.example.com/onebot?access_token=secret");
            var callCount = 0;

            var resolved = await RedirectResolver.ResolveAsync(
                input,
                forWebSocket: true,
                sendProbe: (u, _) =>
                {
                    callCount++;
                    if (u.Host == "home.example.com")
                    {
                        var r = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                        r.Headers.Location = new Uri("http://203.0.113.9:43210/onebot");
                        return Task.FromResult(r);
                    }
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.UpgradeRequired));
                },
                cancellationToken: CancellationToken.None);

            Assert.Equal(2, callCount);
            Assert.Equal("ws://203.0.113.9:43210/onebot?access_token=secret", resolved.ToString());
        }

        [Fact]
        public async Task ResolveAsync_Handles307PreserveTlsToWss()
        {
            var input = new Uri("ws://ddns.example.com/ob");
            var resolved = await RedirectResolver.ResolveAsync(
                input,
                forWebSocket: true,
                sendProbe: (u, _) =>
                {
                    if (u.Host == "ddns.example.com")
                    {
                        var r = new HttpResponseMessage((HttpStatusCode)307);
                        r.Headers.Location = new Uri("https://203.0.113.10:55555/ob");
                        return Task.FromResult(r);
                    }
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
                },
                cancellationToken: CancellationToken.None);

            Assert.Equal("wss://203.0.113.10:55555/ob", resolved.ToString());
        }

        [Fact]
        public async Task ResolveAsync_DowngradesRedirectedHttpsToWs_WhenTargetPortIsPlaintext()
        {
            var input = new Uri("wss://lilia-ws.765283.xyz");
            var resolved = await RedirectResolver.ResolveAsync(
                input,
                forWebSocket: true,
                sendProbe: (u, _) =>
                {
                    if (u.Host == "lilia-ws.765283.xyz")
                    {
                        var r = new HttpResponseMessage((HttpStatusCode)307);
                        r.Headers.Location = new Uri("https://liliad.765283.xyz:4702");
                        return Task.FromResult(r);
                    }
                    if (u.Scheme == "https" && u.Host == "liliad.765283.xyz")
                    {
                        throw new HttpRequestException("TLS handshake failed");
                    }
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.UpgradeRequired));
                },
                cancellationToken: CancellationToken.None);

            Assert.Equal("ws://liliad.765283.xyz:4702/", resolved.ToString());
        }
    }
}
