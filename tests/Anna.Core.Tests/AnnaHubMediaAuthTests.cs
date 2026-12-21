using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Anna.Core.Backends.AnnaHub;
using Anna.Core.Domain;
using Anna.Core.Tests.Fakes;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Anna.Core.Tests
{
    /// <summary>
    /// End-to-end (transport-faked) checks that AnnaHubBackend produces media URLs carrying both
    /// the per-file HMAC "token" (untouched) and the Hub user "access_token" on same-origin
    /// /media/... routes, while third-party hosts never receive the Hub token.
    /// </summary>
    public sealed class AnnaHubMediaAuthTests
    {
        private const string HubOrigin = "http://127.0.0.1:9500";
        private const string UserToken = "hub-user-token";
        private const string Hmac = "media.hmac.sig";

        private static async Task<AnnaHubBackend> ConnectAsync(FakeWebSocketTransportFactory wsFactory, string accessToken = UserToken)
        {
            var backend = new AnnaHubBackend(wsFactory);
            await backend.ConnectAsync(new ServerProfile
            {
                Protocol = BackendProtocol.AnnaHub,
                ServerUrl = "ws://127.0.0.1:9500/ws",
                AccessToken = accessToken
            });
            return backend;
        }

        private static JObject RpcReply(JObject request, JObject data)
        {
            return new JObject
            {
                ["id"] = request["id"]?.ToString(),
                ["ok"] = true,
                ["data"] = data
            };
        }

        // ---------- ResolveMediaUri (direct / relative) ----------

        [Fact]
        public async Task ResolveMediaUri_RelativeHubMediaWithHmac_AppendsAccessTokenAndKeepsHmac()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            using (var backend = await ConnectAsync(wsFactory))
            {
                var url = backend.ResolveMediaUri("/media/abc123?token=" + Hmac);

                Assert.Equal(HubOrigin + "/media/abc123?token=" + Hmac + "&access_token=" + UserToken, url);
                Assert.Equal(1, CountOccurrences(url, "token=" + Hmac));
                Assert.Equal(1, CountOccurrences(url, "access_token=" + UserToken));
            }
        }

        [Fact]
        public async Task ResolveMediaUri_RelativeHubMediaWithoutHmac_GetsAccessTokenThenLowBandwidthParams()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            using (var backend = await ConnectAsync(wsFactory))
            {
                var plain = backend.ResolveMediaUri("/media/avatar1.png");
                var low = backend.ResolveMediaUri("/media/avatar1.png", lowBandwidth: true);

                Assert.Equal(HubOrigin + "/media/avatar1.png?access_token=" + UserToken, plain);
                Assert.Equal(HubOrigin + "/media/avatar1.png?access_token=" + UserToken + "&thumb=1&w=256", low);
            }
        }

        [Fact]
        public async Task ResolveMediaUri_AbsoluteSameOriginHubMedia_KeepsHmacAndAppendsAccessToken()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            using (var backend = await ConnectAsync(wsFactory))
            {
                var raw = HubOrigin + "/media/direct.png?token=" + Hmac;
                var url = backend.ResolveMediaUri(raw);

                Assert.Equal(raw + "&access_token=" + UserToken, url);
            }
        }

        [Fact]
        public async Task ResolveMediaUri_AlreadyTokenizedSameOriginUrl_IsNotDuplicated()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            using (var backend = await ConnectAsync(wsFactory))
            {
                var already = HubOrigin + "/media/direct.png?token=" + Hmac + "&access_token=" + UserToken;
                var url = backend.ResolveMediaUri(already);

                Assert.Equal(already, url);
                Assert.Equal(1, CountOccurrences(url, "access_token="));
            }
        }

        [Theory]
        [InlineData("https://cdn.thirdparty.test/pic.png?token=third.party.hmac")]
        [InlineData("https://cdn.thirdparty.test/media/pic.png?token=third.party.hmac")]
        [InlineData("http://q1.qlogo.cn/g?b=qq&nk=123&s=100")]
        public async Task ResolveMediaUri_ThirdPartyHost_NeverGetsAccessToken(string raw)
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            using (var backend = await ConnectAsync(wsFactory))
            {
                var url = backend.ResolveMediaUri(raw);

                Assert.Equal(raw, url);
                Assert.DoesNotContain("access_token", url);
                Assert.DoesNotContain(UserToken, url);
            }
        }

        [Fact]
        public async Task ResolveMediaUri_LowBandwidthThirdPartyHost_KeepsHmacAndDoesNotAddAccessToken()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            using (var backend = await ConnectAsync(wsFactory))
            {
                var raw = "https://cdn.thirdparty.test/pic.png?token=third.party.hmac";
                var url = backend.ResolveMediaUri(raw, lowBandwidth: true);

                Assert.Equal(raw + "&thumb=1&w=256", url);
                Assert.DoesNotContain("access_token", url);
                Assert.DoesNotContain(UserToken, url);
            }
        }

        // ---------- EnsureMediaUrlAuth (persisted / cached URLs) ----------

        [Fact]
        public async Task EnsureMediaUrlAuth_OldPersistedSameOriginUrl_GetsAccessTokenAndKeepsHmac()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            using (var backend = await ConnectAsync(wsFactory))
            {
                var raw = HubOrigin + "/media/old.png?token=" + Hmac;

                var once = backend.EnsureMediaUrlAuth(raw);
                var twice = backend.EnsureMediaUrlAuth(once);

                Assert.Equal(raw + "&access_token=" + UserToken, once);
                Assert.Equal(once, twice);
                Assert.Equal(1, CountOccurrences(twice, "access_token="));
                Assert.Equal(1, CountOccurrences(twice, "token=" + Hmac));
            }
        }

        [Fact]
        public async Task EnsureMediaUrlAuth_LeavesThirdPartyAndNonMediaUntouched()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            using (var backend = await ConnectAsync(wsFactory))
            {
                const string thirdParty = "https://cdn.thirdparty.test/pic.png?token=third.party.hmac";
                const string nonMedia = HubOrigin + "/ws?x=1";
                const string opaque = "some-opaque-resource-id";
                const string base64 = "base64://AAAA";

                Assert.Equal(thirdParty, backend.EnsureMediaUrlAuth(thirdParty));
                Assert.Equal(nonMedia, backend.EnsureMediaUrlAuth(nonMedia));
                Assert.Equal(opaque, backend.EnsureMediaUrlAuth(opaque));
                Assert.Equal(base64, backend.EnsureMediaUrlAuth(base64));
                Assert.Null(backend.EnsureMediaUrlAuth(null));
            }
        }

        [Fact]
        public async Task EnsureMediaUrlAuth_WithoutConfiguredToken_LeavesUrlUntouched()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            using (var backend = await ConnectAsync(wsFactory, accessToken: null))
            {
                var raw = HubOrigin + "/media/old.png?token=" + Hmac;

                Assert.Equal(raw, backend.EnsureMediaUrlAuth(raw));
            }
        }

        // ---------- RPC resolution paths ----------

        [Fact]
        public async Task ResolveMediaUrlAsync_MediaResolveReturnsRelativeHmacUrl_AppendsAccessToken()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            var observedActions = new List<string>();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var action = req["action"]?.ToString();
                if (action != null) observedActions.Add(action);
                if (action == "media.resolve")
                {
                    return RpcReply(req, new JObject { ["url"] = "/media/resolved.png?token=" + Hmac }).ToString();
                }
                return RpcReply(req, new JObject()).ToString();
            };

            using (var backend = await ConnectAsync(wsFactory))
            {
                var url = await backend.ResolveMediaUrlAsync("res-1");

                Assert.Contains("media.resolve", observedActions);
                Assert.Equal(HubOrigin + "/media/resolved.png?token=" + Hmac + "&access_token=" + UserToken, url);
            }
        }

        [Fact]
        public async Task ResolveMediaUrlAsync_MediaResolveReturnsThirdPartyUrl_DoesNotLeakToken()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            const string thirdParty = "https://cdn.thirdparty.test/resolved.png?token=third.party.hmac";
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                if (req["action"]?.ToString() == "media.resolve")
                {
                    return RpcReply(req, new JObject { ["url"] = thirdParty }).ToString();
                }
                return RpcReply(req, new JObject()).ToString();
            };

            using (var backend = await ConnectAsync(wsFactory))
            {
                var url = await backend.ResolveMediaUrlAsync("res-2");

                Assert.Equal(thirdParty, url);
                Assert.DoesNotContain("access_token", url);
            }
        }

        [Fact]
        public async Task ResolveMediaUrlAsync_MediaResolveReturnsAbsoluteSameOriginHmacUrl_AppendsAccessToken()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            const string raw = HubOrigin + "/media/resolved.png?token=" + Hmac;
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                if (req["action"]?.ToString() == "media.resolve")
                {
                    return RpcReply(req, new JObject { ["url"] = raw }).ToString();
                }
                return RpcReply(req, new JObject()).ToString();
            };

            using (var backend = await ConnectAsync(wsFactory))
            {
                var url = await backend.ResolveMediaUrlAsync("res-3");

                Assert.Equal(raw + "&access_token=" + UserToken, url);
                Assert.Equal(1, CountOccurrences(url, "access_token="));
            }
        }

        [Fact]
        public async Task ResolveMediaUrlAsync_DirectRawResourceId_SameOriginGetsAccessToken_ThirdPartyDoesNot()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            using (var backend = await ConnectAsync(wsFactory))
            {
                var sameOrigin = await backend.ResolveMediaUrlAsync(HubOrigin + "/media/raw.png?token=" + Hmac);
                const string thirdParty = "https://cdn.thirdparty.test/raw.png?token=third.party.hmac";
                var external = await backend.ResolveMediaUrlAsync(thirdParty);

                Assert.Equal(HubOrigin + "/media/raw.png?token=" + Hmac + "&access_token=" + UserToken, sameOrigin);
                Assert.Equal(thirdParty, external);
                Assert.DoesNotContain("access_token", external);
            }
        }

        [Fact]
        public async Task ResolveFileUrlAsync_FileResolveReturnsRelativeHmacUrl_AppendsAccessToken()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            var observedActions = new List<string>();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var action = req["action"]?.ToString();
                if (action != null) observedActions.Add(action);
                if (action == "file.resolve")
                {
                    return RpcReply(req, new JObject { ["url"] = "/media/files/doc.pdf?token=file.hmac.sig" }).ToString();
                }
                return RpcReply(req, new JObject()).ToString();
            };

            using (var backend = await ConnectAsync(wsFactory))
            {
                var file = new FileSegment { FileId = "f-1", FileName = "doc.pdf" };
                var url = await backend.ResolveFileUrlAsync(new ConversationKey(ConversationType.Group, "qq:group:g1"), file);

                Assert.Contains("file.resolve", observedActions);
                Assert.Equal(HubOrigin + "/media/files/doc.pdf?token=file.hmac.sig&access_token=" + UserToken, url);
            }
        }

        [Fact]
        public async Task ResolveFileUrlAsync_ThirdPartyFileUrl_DoesNotLeakToken()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                if (req["action"]?.ToString() == "file.resolve")
                {
                    return RpcReply(req, new JObject { ["url"] = "https://cdn.thirdparty.test/doc.pdf?token=third.party.hmac" }).ToString();
                }
                return RpcReply(req, new JObject()).ToString();
            };

            using (var backend = await ConnectAsync(wsFactory))
            {
                var file = new FileSegment { FileId = "f-2", FileName = "doc.pdf" };
                var url = await backend.ResolveFileUrlAsync(new ConversationKey(ConversationType.Group, "qq:group:g1"), file);

                Assert.Equal("https://cdn.thirdparty.test/doc.pdf?token=third.party.hmac", url);
                Assert.DoesNotContain("access_token", url);
            }
        }

        // ---------- Message mapping (history / live payloads) ----------

        [Fact]
        public async Task GetHistoryAsync_AllMediaSegmentsAndAvatar_CarryAccessTokenWhileKeepingHmac()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                if (req["action"]?.ToString() == "message.history")
                {
                    return RpcReply(req, new JObject
                    {
                        ["items"] = new JArray
                        {
                            new JObject
                            {
                                ["platform"] = "qq",
                                ["chat_id"] = "qq:group:g1",
                                ["message_id"] = "m-1",
                                ["sender_id"] = "qq:10001",
                                ["sender_name"] = "Alice",
                                ["sender_avatar_url"] = "/media/avatar/sender.png?token=avatar.hmac",
                                ["timestamp"] = 1700000000000L,
                                ["segments"] = new JArray
                                {
                                    new JObject { ["type"] = "image", ["url"] = "/media/img/1.png?token=img.hmac", ["file_id"] = "r-img", ["file_name"] = "1.png" },
                                    new JObject { ["type"] = "audio", ["url"] = "/media/aud/1.ogg?token=aud.hmac", ["file_id"] = "r-aud" },
                                    new JObject { ["type"] = "video", ["url"] = "/media/vid/1.mp4?token=vid.hmac", ["file_id"] = "r-vid" },
                                    new JObject { ["type"] = "file", ["url"] = "/media/doc/1.pdf?token=doc.hmac", ["file_id"] = "f1", ["file_name"] = "doc.pdf", ["file_size"] = 123 }
                                }
                            },
                            new JObject
                            {
                                ["platform"] = "qq",
                                ["chat_id"] = "qq:group:g1",
                                ["message_id"] = "m-2",
                                ["sender_id"] = "qq:10002",
                                ["sender_name"] = "Bob",
                                ["sender_avatar_url"] = "https://cdn.thirdparty.test/avatar/bob.png?token=third.party.hmac",
                                ["timestamp"] = 1700000001000L,
                                ["segments"] = new JArray
                                {
                                    new JObject { ["type"] = "image", ["url"] = "https://cdn.thirdparty.test/img/2.png?token=third.party.hmac", ["file_id"] = "r-img2", ["file_name"] = "2.png" },
                                    new JObject { ["type"] = "text", ["text"] = "hello" }
                                }
                            }
                        },
                        ["next_cursor"] = "",
                        ["has_more"] = false
                    }).ToString();
                }
                return RpcReply(req, new JObject()).ToString();
            };

            using (var backend = await ConnectAsync(wsFactory))
            {
                var page = await backend.GetHistoryAsync(new ConversationKey(ConversationType.Group, "qq:group:g1"), null, 20);
                Assert.Equal(2, page.Messages.Count);

                var first = page.Messages[0];
                Assert.Equal(HubOrigin + "/media/avatar/sender.png?token=avatar.hmac&access_token=" + UserToken + "&thumb=1&w=256", first.SenderAvatarUrl);

                var image = first.Segments.OfType<ImageSegment>().Single();
                var audio = first.Segments.OfType<AudioSegment>().Single();
                var video = first.Segments.OfType<VideoSegment>().Single();
                var file = first.Segments.OfType<FileSegment>().Single();

                Assert.Equal(HubOrigin + "/media/img/1.png?token=img.hmac&access_token=" + UserToken, image.Url);
                Assert.Equal(HubOrigin + "/media/aud/1.ogg?token=aud.hmac&access_token=" + UserToken, audio.Url);
                Assert.Equal(HubOrigin + "/media/vid/1.mp4?token=vid.hmac&access_token=" + UserToken, video.Url);
                Assert.Equal(HubOrigin + "/media/doc/1.pdf?token=doc.hmac&access_token=" + UserToken, file.Url);

                // Third-party host in the same payload must never receive the Hub user token. Avatars
                // still get the pre-existing low-bandwidth thumbnail parameters (token untouched).
                var second = page.Messages[1];
                Assert.Equal("https://cdn.thirdparty.test/avatar/bob.png?token=third.party.hmac&thumb=1&w=256", second.SenderAvatarUrl);
                var externalImage = second.Segments.OfType<ImageSegment>().Single();
                Assert.Equal("https://cdn.thirdparty.test/img/2.png?token=third.party.hmac", externalImage.Url);
                Assert.DoesNotContain("access_token", second.SenderAvatarUrl);
                Assert.DoesNotContain(UserToken, second.SenderAvatarUrl);
                Assert.DoesNotContain("access_token", externalImage.Url);
                Assert.DoesNotContain(UserToken, externalImage.Url);
            }
        }

        [Fact]
        public async Task ResolveMediaUri_ThirdPartyOnlyHubMediaPathOnDifferentAuthority_IsNotRewritten()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            using (var backend = await ConnectAsync(wsFactory))
            {
                // Spoofed path on another authority even though it claims /media/.
                const string spoofed = "http://127.0.0.1:9501/media/abc?token=" + Hmac;
                var url = backend.ResolveMediaUri(spoofed);

                Assert.Equal(spoofed, url);
                Assert.DoesNotContain("access_token", url);
            }
        }

        private static int CountOccurrences(string text, string value)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(value)) return 0;
            var count = 0;
            var index = 0;
            while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += value.Length;
            }
            return count;
        }
    }
}
