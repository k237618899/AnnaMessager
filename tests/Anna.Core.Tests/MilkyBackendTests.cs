using System.Collections.Generic;
using System.Threading.Tasks;
using Anna.Core.Backends.Milky;
using Anna.Core.Domain;
using Anna.Core.Tests.Fakes;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Anna.Core.Tests
{
    public sealed class MilkyBackendTests
    {
        [Fact]
        public async Task Connect_DerivesWssEventUriAndCallsHttpApisWithBearerToken()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            var http = new FakeHttpTransport();

            http.ResponsesByAction["get_login_info"] = "{\"status\":\"ok\",\"retcode\":0,\"data\":{\"uin\":123456,\"nickname\":\"MilkyUser\"}}";
            http.ResponsesByAction["get_friend_list"] = "{\"status\":\"ok\",\"retcode\":0,\"data\":{\"friends\":[{\"user_id\":222,\"nickname\":\"Alice\",\"remark\":\"Bestie\",\"category\":{\"category_name\":\"VIP\"}}]}}";
            http.ResponsesByAction["get_history_messages"] = new JObject
            {
                ["status"] = "ok",
                ["retcode"] = 0,
                ["data"] = new JObject
                {
                    ["next_message_seq"] = 99,
                    ["messages"] = new JArray
                    {
                        new JObject
                        {
                            ["message_scene"] = "group",
                            ["peer_id"] = 777,
                            ["message_seq"] = 100,
                            ["sender_id"] = 222,
                            ["time"] = 1734200000,
                            ["group_member"] = new JObject { ["card"] = "AliceCard" },
                            ["segments"] = new JArray
                            {
                                new JObject
                                {
                                    ["type"] = "image",
                                    ["data"] = new JObject { ["resource_id"] = "res-img-1", ["width"] = 800, ["height"] = 600 }
                                }
                            }
                        }
                    }
                }
            }.ToString();
            http.ResponsesByAction["get_resource_temp_url"] = "{\"status\":\"ok\",\"retcode\":0,\"data\":{\"url\":\"https://cdn.example.com/temp.png\"}}";

            using var backend = new MilkyBackend(wsFactory, http);
            await backend.ConnectAsync(new ServerProfile
            {
                Protocol = BackendProtocol.Milky,
                ServerUrl = "https://oci.example.com/milky",
                AccessToken = "milky-secret",
                HeartbeatTimeoutSeconds = 0
            });

            Assert.Equal("wss://oci.example.com/milky/event", wsFactory.Latest.ConnectedUri?.ToString());
            Assert.Equal("Bearer milky-secret", wsFactory.Latest.LastHeaders?["Authorization"]);

            var self = await backend.GetSelfProfileAsync();
            Assert.Equal("123456", self.UserId);
            Assert.Equal("MilkyUser", self.Nickname);

            var friends = await backend.GetFriendsAsync();
            Assert.Single(friends);
            Assert.Equal("Bestie", friends[0].DisplayName);
            Assert.Equal("VIP", friends[0].CategoryName);

            var history = await backend.GetHistoryAsync(new ConversationKey(ConversationType.Group, "777"), count: 20);
            Assert.True(history.HasMore);
            Assert.Equal("99", history.NextCursor);
            Assert.Single(history.Messages);
            Assert.Equal("AliceCard", history.Messages[0].SenderName);
            var imgSeg = Assert.IsType<ImageSegment>(history.Messages[0].Segments[0]);
            Assert.Equal("res-img-1", imgSeg.ResourceId);

            var tempUrl = await backend.ResolveMediaUrlAsync(imgSeg.ResourceId!);
            Assert.Equal("https://cdn.example.com/temp.png", tempUrl);
            Assert.Equal("Bearer milky-secret", http.Requests[0].Headers?["Authorization"]);
        }

        [Fact]
        public async Task WebSocketEventsAndOutgoingSend_MapCorrectly()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            var http = new FakeHttpTransport();
            http.ResponsesByAction["send_private_message"] = "{\"status\":\"ok\",\"retcode\":0,\"data\":{\"message_seq\":42,\"time\":1734200100}}";

            using var backend = new MilkyBackend(wsFactory, http);
            await backend.ConnectAsync(new ServerProfile
            {
                Protocol = BackendProtocol.Milky,
                ServerUrl = "http://10.0.0.2:8080",
                HeartbeatTimeoutSeconds = 0
            });

            UnifiedMessage? incoming = null;
            backend.MessageReceived += (_, m) => incoming = m;

            wsFactory.Latest.SimulateIncomingText(new JObject
            {
                ["event_type"] = "message_receive",
                ["self_id"] = 123456,
                ["time"] = 1734200050,
                ["data"] = new JObject
                {
                    ["message_scene"] = "friend",
                    ["peer_id"] = 222,
                    ["message_seq"] = 41,
                    ["sender_id"] = 222,
                    ["time"] = 1734200050,
                    ["segments"] = new JArray
                    {
                        new JObject { ["type"] = "text", ["data"] = new JObject { ["text"] = "Hi Milky!" } }
                    }
                }
            }.ToString());

            Assert.NotNull(incoming);
            Assert.False(incoming!.IsFromSelf);
            Assert.Equal(new ConversationKey(ConversationType.Private, "222"), incoming.Conversation);
            Assert.Equal("Hi Milky!", incoming.GetPreviewText());

            var sendRes = await backend.SendMessageAsync(
                new ConversationKey(ConversationType.Private, "222"),
                new List<UnifiedSegment> { new ReplySegment { TargetMessageId = "41" }, new TextSegment("Roger") });

            Assert.True(sendRes.Success);
            Assert.Equal("42", sendRes.MessageId);

            MessageRecalledNotice? recalled = null;
            backend.MessageRecalled += (_, n) => recalled = n;

            wsFactory.Latest.SimulateIncomingText(new JObject
            {
                ["event_type"] = "message_recall",
                ["self_id"] = 123456,
                ["data"] = new JObject
                {
                    ["message_scene"] = "friend",
                    ["peer_id"] = 222,
                    ["message_seq"] = 42,
                    ["operator_id"] = 123456
                }
            }.ToString());

            Assert.NotNull(recalled);
            Assert.Equal("42", recalled!.MessageId);
            Assert.Equal(ConversationType.Private, recalled.Conversation.Type);
        }
    }
}
