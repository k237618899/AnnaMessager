using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Anna.Core.Abstractions;
using Anna.Core.Backends.AnnaHub;
using Anna.Core.Backends.Common;
using Anna.Core.Domain;
using Anna.Core.Tests.Fakes;
using AnnaHub.Contracts;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Anna.Core.Tests
{
    public sealed class AnnaHubBackendTests
    {
        [Fact]
        public void Factory_CreatesAnnaHubBackend()
        {
            var factory = new ChatBackendFactory(new FakeWebSocketTransportFactory());
            using (var backend = factory.Create(BackendProtocol.AnnaHub))
            {
                Assert.IsType<AnnaHubBackend>(backend);
                Assert.Equal(BackendProtocol.AnnaHub, backend.Protocol);
            }
        }

        [Fact]
        public async Task RpcMultiplexing_CorrelatesConcurrentCallsById()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var id = req["id"]?.ToString();
                var action = req["action"]?.ToString();

                if (action == "hub.platforms")
                {
                    return new JObject
                    {
                        ["id"] = id,
                        ["ok"] = true,
                        ["data"] = new JArray
                        {
                            new JObject
                            {
                                ["platform"] = "teams",
                                ["display_name"] = "Teams",
                                ["connected"] = true,
                                ["self_id"] = "t-1",
                                ["self_name"] = "Alice"
                            }
                        }
                    }.ToString();
                }

                if (action == "chat.list")
                {
                    return new JObject
                    {
                        ["id"] = id,
                        ["ok"] = true,
                        ["data"] = new JObject
                        {
                            ["items"] = new JArray
                            {
                                new JObject
                                {
                                    ["platform"] = "teams",
                                    ["chat_id"] = "teams:c1",
                                    ["chat_type"] = "private",
                                    ["title"] = "Bob",
                                    ["avatar_url"] = "/media/avatar1.png",
                                    ["last_message_preview"] = "hi"
                                }
                            },
                            ["has_more"] = false
                        }
                    }.ToString();
                }

                return new JObject { ["id"] = id, ["ok"] = true, ["data"] = new JObject() }.ToString();
            };

            using (var backend = new AnnaHubBackend(wsFactory))
            {
                await backend.ConnectAsync(new ServerProfile
                {
                    Protocol = BackendProtocol.AnnaHub,
                    ServerUrl = "ws://127.0.0.1:9500/ws",
                    AccessToken = "secret-token"
                });

                var profileTask = backend.GetSelfProfileAsync();
                var chatsTask = backend.GetRecentConversationsAsync(20);
                await Task.WhenAll(profileTask, chatsTask);

                Assert.Equal("Alice", profileTask.Result.Nickname);
                Assert.Single(backend.ActivePlatforms);
                Assert.Single(chatsTask.Result);
                Assert.Equal("teams", chatsTask.Result[0].PlatformCode);
                Assert.Equal("http://127.0.0.1:9500/media/avatar1.png?access_token=secret-token&thumb=1&w=256", chatsTask.Result[0].AvatarUrl);
            }
        }

        [Fact]
        public async Task SendMessageAsync_SendsClientMsgIdAndReturnsMessageId()
        {
            string capturedClientMsgId = null;
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var id = req["id"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "message.send")
                {
                    capturedClientMsgId = req["params"]?["client_msg_id"]?.ToString();
                    return new JObject
                    {
                        ["id"] = id,
                        ["ok"] = true,
                        ["data"] = new JObject
                        {
                            ["message_id"] = "srv-msg-100",
                            ["timestamp"] = 1700000000000
                        }
                    }.ToString();
                }

                return new JObject { ["id"] = id, ["ok"] = true, ["data"] = new JObject() }.ToString();
            };

            using (var backend = new AnnaHubBackend(wsFactory))
            {
                await backend.ConnectAsync(new ServerProfile
                {
                    Protocol = BackendProtocol.AnnaHub,
                    ServerUrl = "ws://127.0.0.1:9500/ws"
                });

                var res = await backend.SendMessageAsync(
                    new ConversationKey(ConversationType.Private, "line:u1"),
                    new List<UnifiedSegment> { new TextSegment("hello") });

                Assert.True(res.Success);
                Assert.False(string.IsNullOrEmpty(capturedClientMsgId));
                Assert.Equal("srv-msg-100", res.MessageId);
            }
        }

        [Fact]
        public void SegmentMapper_MapsAllSupportedSegments()
        {
            var unified = new List<UnifiedSegment>
            {
                new TextSegment("hi "),
                new MentionSegment { UserId = "u1", DisplayName = "Bob" },
                new MentionAllSegment(),
                new FaceSegment { FaceId = "14" },
                new ImageSegment { Url = "/media/1.png", ResourceId = "r1", FileName = "1.png" },
                new AudioSegment { Url = "/media/2.ogg", ResourceId = "r2" },
                new VideoSegment { Url = "/media/3.mp4", ResourceId = "r3" },
                new FileSegment { FileId = "f1", FileName = "doc.pdf", FileSizeBytes = 1024, Url = "/media/doc.pdf" },
                new ReplySegment { TargetMessageId = "m1", SenderName = "Alice", QuotedPreview = "prev" },
                new ForwardSegment { ForwardId = "fw1", Title = "Chat History" }
            };

            var dtos = AnnaHubSegmentMapper.ToHubSegments(unified);
            Assert.Equal(10, dtos.Count);

            var roundTrip = AnnaHubSegmentMapper.ToUnifiedSegments(dtos, u => "https://hub.test" + u);
            Assert.Equal(10, roundTrip.Count);
            Assert.Equal("hi ", Assert.IsType<TextSegment>(roundTrip[0]).Text);
            Assert.Equal("u1", Assert.IsType<MentionSegment>(roundTrip[1]).UserId);
            Assert.IsType<MentionAllSegment>(roundTrip[2]);
            Assert.Equal("14", Assert.IsType<FaceSegment>(roundTrip[3]).FaceId);
            Assert.Equal("https://hub.test/media/1.png", Assert.IsType<ImageSegment>(roundTrip[4]).Url);
            Assert.Equal("https://hub.test/media/2.ogg", Assert.IsType<AudioSegment>(roundTrip[5]).Url);
            Assert.Equal("https://hub.test/media/3.mp4", Assert.IsType<VideoSegment>(roundTrip[6]).Url);
            Assert.Equal("doc.pdf", Assert.IsType<FileSegment>(roundTrip[7]).FileName);
            Assert.Equal("m1", Assert.IsType<ReplySegment>(roundTrip[8]).TargetMessageId);
            Assert.Equal("fw1", Assert.IsType<ForwardSegment>(roundTrip[9]).ForwardId);
        }

        [Fact]
        public async Task SendMessageAsync_UploadsBase64ImageAndAudio_AndPreservesOriginalSegments()
        {
            JArray? capturedSegments = null;
            var uploadIndex = 0;

            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var id = req["id"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "message.send")
                {
                    capturedSegments = req["params"]?["segments"] as JArray;
                    return new JObject
                    {
                        ["id"] = id,
                        ["ok"] = true,
                        ["data"] = new JObject
                        {
                            ["message_id"] = "srv-media-1",
                            ["timestamp"] = 1700000001000
                        }
                    }.ToString();
                }

                return new JObject { ["id"] = id, ["ok"] = true, ["data"] = new JObject() }.ToString();
            };

            var http = new FakeHttpTransport();
            http.PostBytesHandler = (uri, body, contentType, headers) =>
            {
                uploadIndex++;
                return new HttpResponseData
                {
                    StatusCode = 200,
                    Body = $"{{\"media_id\":\"media-{uploadIndex}\",\"url\":\"/media/media-{uploadIndex}?token=tok{uploadIndex}\"}}"
                };
            };

            var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00 };
            var oggBytes = new byte[] { 0x4F, 0x67, 0x67, 0x53, 0x00, 0x02, 0x00, 0x00 };
            var pngBase64WithPrefix = "data:image/png;base64," + Convert.ToBase64String(pngBytes);
            var oggBase64 = Convert.ToBase64String(oggBytes);

            var originalImg = new ImageSegment { Base64Data = pngBase64WithPrefix, Summary = "[Image]" };
            var originalAud = new AudioSegment { Base64Data = oggBase64, DurationSeconds = 3 };

            using (var backend = new AnnaHubBackend(wsFactory, http))
            {
                await backend.ConnectAsync(new ServerProfile
                {
                    Protocol = BackendProtocol.AnnaHub,
                    ServerUrl = "ws://127.0.0.1:9500/ws",
                    AccessToken = "user-token"
                });

                var res = await backend.SendMessageAsync(
                    new ConversationKey(ConversationType.Private, "telegram:123"),
                    new List<UnifiedSegment> { originalImg, originalAud });

                Assert.True(res.Success);
                Assert.Equal("srv-media-1", res.MessageId);
            }

            // Original segments MUST retain local Base64Data and remain untouched for optimistic UI
            Assert.Equal(pngBase64WithPrefix, originalImg.Base64Data);
            Assert.Null(originalImg.Url);
            Assert.Null(originalImg.ResourceId);
            Assert.Equal(oggBase64, originalAud.Base64Data);
            Assert.Null(originalAud.Url);
            Assert.Null(originalAud.ResourceId);

            // HTTP upload assertions
            Assert.Equal(2, http.Requests.Count);
            Assert.Equal("http://127.0.0.1:9500/media/client-upload", http.Requests[0].Uri.AbsoluteUri);
            Assert.Equal("image/png", http.Requests[0].ContentType);
            Assert.Equal(pngBytes, http.Requests[0].RawBytes);
            Assert.Equal("upload.png", http.Requests[0].Headers!["X-File-Name"]);
            Assert.Equal("Bearer user-token", http.Requests[0].Headers!["Authorization"]);

            Assert.Equal("http://127.0.0.1:9500/media/client-upload", http.Requests[1].Uri.AbsoluteUri);
            Assert.Equal("audio/ogg", http.Requests[1].ContentType);
            Assert.Equal(oggBytes, http.Requests[1].RawBytes);
            Assert.Equal("voice.ogg", http.Requests[1].Headers!["X-File-Name"]);
            Assert.Equal("Bearer user-token", http.Requests[1].Headers!["Authorization"]);

            // WS message.send DTO assertions
            Assert.NotNull(capturedSegments);
            Assert.Equal(2, capturedSegments!.Count);
            Assert.Equal("image", capturedSegments[0]["type"]?.ToString());
            Assert.Equal("media-1", capturedSegments[0]["file_id"]?.ToString());
            Assert.Equal("/media/media-1?token=tok1", capturedSegments[0]["url"]?.ToString());
            Assert.Equal("image/png", capturedSegments[0]["mime_type"]?.ToString());
            Assert.Equal("upload.png", capturedSegments[0]["file_name"]?.ToString());

            Assert.Equal("audio", capturedSegments[1]["type"]?.ToString());
            Assert.Equal("media-2", capturedSegments[1]["file_id"]?.ToString());
            Assert.Equal("/media/media-2?token=tok2", capturedSegments[1]["url"]?.ToString());
            Assert.Equal("audio/ogg", capturedSegments[1]["mime_type"]?.ToString());
            Assert.Equal("voice.ogg", capturedSegments[1]["file_name"]?.ToString());
        }

        [Fact]
        public async Task SendMessageAsync_HandlesJValueData_WithoutThrowing()
        {
            var responses = new Queue<JToken>(new JToken[]
            {
                JValue.CreateNull(),
                new JValue("ok"),
                new JValue(true)
            });

            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var id = req["id"]?.ToString();
                var data = responses.Count > 0 ? responses.Dequeue() : JValue.CreateNull();
                return new JObject
                {
                    ["id"] = id,
                    ["ok"] = true,
                    ["data"] = data
                }.ToString();
            };

            using (var backend = new AnnaHubBackend(wsFactory))
            {
                await backend.ConnectAsync(new ServerProfile
                {
                    Protocol = BackendProtocol.AnnaHub,
                    ServerUrl = "ws://127.0.0.1:9500/ws"
                });

                for (int i = 0; i < 3; i++)
                {
                    var res = await backend.SendMessageAsync(
                        new ConversationKey(ConversationType.Private, "line:u1"),
                        new List<UnifiedSegment> { new TextSegment("hi") });
                    Assert.True(res.Success);
                    Assert.False(string.IsNullOrEmpty(res.MessageId));
                }
            }
        }

        [Fact]
        public async Task GetRecentConversationsByPlatformAsync_HandlesJValueData_WithoutThrowing()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                return new JObject
                {
                    ["id"] = req["id"]?.ToString(),
                    ["ok"] = true,
                    ["data"] = JValue.CreateNull()
                }.ToString();
            };

            using (var backend = new AnnaHubBackend(wsFactory))
            {
                await backend.ConnectAsync(new ServerProfile
                {
                    Protocol = BackendProtocol.AnnaHub,
                    ServerUrl = "ws://127.0.0.1:9500/ws"
                });

                var list = await backend.GetRecentConversationsByPlatformAsync("all", null, 20);
                Assert.Empty(list);
            }
        }
    }
}
