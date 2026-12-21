using System.Collections.Generic;
using System.Threading.Tasks;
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
    }
}
