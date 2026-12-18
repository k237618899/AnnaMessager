using System.Collections.Generic;
using System.Threading.Tasks;
using Anna.Core.Backends.OneBot11;
using Anna.Core.Domain;
using Anna.Core.Tests.Fakes;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Anna.Core.Tests
{
    public sealed class OneBot11BackendTests
    {
        [Fact]
        public void SegmentCodec_ParsesCqCodesAndUnescapes()
        {
            var cq = "Hello &#91;World&#93; &amp; [CQ:at,qq=12345][CQ:at,qq=all][CQ:face,id=14][CQ:image,file=a.png,url=https://img.test/a.png]";
            var segments = OneBot11SegmentCodec.Parse(null, cq);

            Assert.Equal(5, segments.Count);
            Assert.Equal("Hello [World] & ", Assert.IsType<TextSegment>(segments[0]).Text);
            Assert.Equal("12345", Assert.IsType<MentionSegment>(segments[1]).UserId);
            Assert.IsType<MentionAllSegment>(segments[2]);
            Assert.Equal("14", Assert.IsType<FaceSegment>(segments[3]).FaceId);
            Assert.Equal("https://img.test/a.png", Assert.IsType<ImageSegment>(segments[4]).Url);
        }

        [Fact]
        public async Task ConnectAndMessageSent_UsesTargetIdForPrivatePeer()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_login_info")
                {
                    return new JObject
                    {
                        ["status"] = "ok",
                        ["retcode"] = 0,
                        ["echo"] = echo,
                        ["data"] = new JObject { ["user_id"] = 10001, ["nickname"] = "SelfUser" }
                    }.ToString();
                }
                if (action == "get_recent_contact")
                {
                    return new JObject
                    {
                        ["status"] = "failed",
                        ["retcode"] = 1404,
                        ["echo"] = echo
                    }.ToString();
                }
                return null;
            };

            using var backend = new OneBot11Backend(wsFactory);
            await backend.ConnectAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "wss://oci.example.com:3001",
                AccessToken = "secret-token",
                HeartbeatTimeoutSeconds = 0
            });

            Assert.Equal("Bearer secret-token", wsFactory.Latest.LastHeaders?["Authorization"]);

            var self = await backend.GetSelfProfileAsync();
            Assert.Equal("10001", self.UserId);
            Assert.Equal("SelfUser", self.Nickname);

            // Simulate non-NapCat OB11 backend lacking get_recent_contact
            var recents = await backend.GetRecentConversationsAsync();
            Assert.Empty(recents);
            Assert.False(backend.Capabilities.SupportsRecentContacts);

            UnifiedMessage? received = null;
            backend.MessageReceived += (_, m) => received = m;

            // Simulate self-sent message synced from official QQ mobile app
            wsFactory.Latest.SimulateIncomingText(new JObject
            {
                ["post_type"] = "message_sent",
                ["message_type"] = "private",
                ["self_id"] = 10001,
                ["user_id"] = 10001,
                ["target_id"] = 20002,
                ["message_id"] = 99901,
                ["time"] = 1734200000,
                ["message"] = new JArray
                {
                    new JObject { ["type"] = "text", ["data"] = new JObject { ["text"] = "Sent from phone" } }
                }
            }.ToString());

            Assert.NotNull(received);
            Assert.True(received!.IsFromSelf);
            Assert.Equal(new ConversationKey(ConversationType.Private, "20002"), received.Conversation);
            Assert.Equal("Sent from phone", received.GetPreviewText());
        }

        [Fact]
        public async Task SendMessageAndRecallNotice_WorkCorrectly()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "send_group_msg")
                {
                    return new JObject
                    {
                        ["status"] = "ok",
                        ["retcode"] = 0,
                        ["echo"] = echo,
                        ["data"] = new JObject { ["message_id"] = 555666 }
                    }.ToString();
                }
                return null;
            };

            using var backend = new OneBot11Backend(wsFactory);
            await backend.ConnectAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            var result = await backend.SendMessageAsync(
                new ConversationKey(ConversationType.Group, "88888"),
                new List<UnifiedSegment> { new MentionAllSegment(), new TextSegment(" Hi") });

            Assert.True(result.Success);
            Assert.Equal("555666", result.MessageId);

            MessageRecalledNotice? recalled = null;
            backend.MessageRecalled += (_, n) => recalled = n;

            wsFactory.Latest.SimulateIncomingText(new JObject
            {
                ["post_type"] = "notice",
                ["notice_type"] = "group_recall",
                ["group_id"] = 88888,
                ["message_id"] = 555666,
                ["operator_id"] = 10001
            }.ToString());

            Assert.NotNull(recalled);
            Assert.Equal("555666", recalled!.MessageId);
            Assert.Equal(ConversationType.Group, recalled.Conversation.Type);
        }

        [Fact]
        public async Task GetSelfProfileAsync_Fetches_Signature_Level_And_Qid_Via_StrangerInfo()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_login_info")
                {
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":10001,\"nickname\":\"OldNick\"}}}}";
                }
                if (action == "get_stranger_info")
                {
                    return new JObject
                    {
                        ["status"] = "ok",
                        ["retcode"] = 0,
                        ["echo"] = echo,
                        ["data"] = new JObject
                        {
                            ["user_id"] = 10001,
                            ["nickname"] = "AnnaNext",
                            ["long_nick"] = "Hello Windows 10 Mobile",
                            ["qid"] = "anna_dev",
                            ["qqLevel"] = 42,
                            ["sex"] = "female"
                        }
                    }.ToString();
                }
                return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}";
            };

            using var store = new Anna.Core.State.ChatSessionStore(new Anna.Core.Backends.Common.ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            using var mainVm = new Anna.Core.ViewModels.MainViewModel(store, new Anna.Core.State.InMemorySettingsStore());
            Assert.Equal("AnnaNext (10001)", mainVm.SelfDisplayName);
            Assert.Equal("https://q1.qlogo.cn/g?b=qq&nk=10001&s=640", mainVm.SelfAvatarUrl);
            Assert.Equal("Hello Windows 10 Mobile", mainVm.SelfSignature);
            Assert.True(mainVm.HasSelfSignature);
            Assert.Equal("Hello Windows 10 Mobile", mainVm.SelfHeaderSubtitle);
            Assert.Equal("QQ: 10001 · QID: anna_dev · Lv.42", mainVm.SelfMetaSummary);
        }

        [Fact]
        public async Task GetHistoryAsync_HandlesMissingGroupId_EmptyStrings_AndNegativeCursors()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_login_info") return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":10001,\"nickname\":\"Me\"}}}}";
                if (action == "get_group_msg_history")
                {
                    var cursor = req["params"]?["message_seq"]?.Value<long?>();
                    if (cursor == null)
                    {
                        return new JObject
                        {
                            ["status"] = "ok",
                            ["retcode"] = 0,
                            ["echo"] = echo,
                            ["data"] = new JObject
                            {
                                ["messages"] = new JArray
                                {
                                    // Missing group_id + negative message_id + empty message_seq string
                                    new JObject { ["message_type"] = "group", ["user_id"] = "20001", ["message_id"] = "-1800000100", ["message_seq"] = "", ["time"] = "1734200100", ["message"] = "older msg" },
                                    new JObject { ["message_type"] = "group", ["user_id"] = "20002", ["message_id"] = "-1800000050", ["message_seq"] = "", ["time"] = "1734200200", ["message"] = "newer msg" }
                                }
                            }
                        }.ToString();
                    }
                    if (cursor == -1800000100)
                    {
                        return new JObject
                        {
                            ["status"] = "ok",
                            ["retcode"] = 0,
                            ["echo"] = echo,
                            ["data"] = new JObject
                            {
                                ["messages"] = new JArray
                                {
                                    new JObject { ["message_type"] = "group", ["user_id"] = "20001", ["message_id"] = "-1800000200", ["message_seq"] = "", ["time"] = "1734200050", ["message"] = "even older" }
                                }
                            }
                        }.ToString();
                    }
                }
                return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}";
            };

            var backend = new OneBot11Backend(wsFactory);
            await backend.ConnectAsync(new ServerProfile { Protocol = BackendProtocol.OneBot11, ServerUrl = "ws://127.0.0.1:3001", HeartbeatTimeoutSeconds = 0 });

            var conv = new ConversationKey(ConversationType.Group, "901");
            var page1 = await backend.GetHistoryAsync(conv, null, 20);
            Assert.Equal(2, page1.Messages.Count);
            Assert.True(page1.HasMore);
            Assert.Equal("id:-1800000100", page1.NextCursor);

            var page2 = await backend.GetHistoryAsync(conv, page1.NextCursor, 20);
            Assert.Single(page2.Messages);
            Assert.Equal("even older", page2.Messages[0].GetPreviewText());
        }
    }
}
