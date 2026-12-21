using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Anna.Core.Backends;
using Anna.Core.Backends.AnnaHub;
using Anna.Core.Backends.Common;
using Anna.Core.Domain;
using Anna.Core.State;
using Anna.Core.Tests.Fakes;
using Anna.Core.ViewModels;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Anna.Core.Tests
{
    public sealed class AnnaHubHistoryRetryTests
    {
        private static JObject Reply(JObject request, JToken data)
        {
            return new JObject
            {
                ["id"] = request["id"]?.ToString(),
                ["ok"] = true,
                ["data"] = data
            };
        }

        private static async Task<AnnaHubBackend> ConnectBackendAsync(FakeWebSocketTransportFactory wsFactory)
        {
            var backend = new AnnaHubBackend(wsFactory);
            await backend.ConnectAsync(new ServerProfile
            {
                Protocol = BackendProtocol.AnnaHub,
                ServerUrl = "ws://127.0.0.1:9500/ws",
                AccessToken = "hub-user-token"
            });
            return backend;
        }

        [Fact]
        public async Task GetHistoryAsync_MapsIncompleteRetryableEmptyPage()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                if (req["action"]?.ToString() == "message.history")
                {
                    return Reply(req, new JObject
                    {
                        ["items"] = new JArray(),
                        ["has_more"] = true,
                        ["next_cursor"] = "c1",
                        ["complete"] = false,
                        ["retryable"] = true,
                        ["error"] = "remote history unavailable"
                    }).ToString();
                }
                return Reply(req, new JObject()).ToString();
            };

            using (var backend = await ConnectBackendAsync(wsFactory))
            {
                var page = await backend.GetHistoryAsync(new ConversationKey(ConversationType.Private, "whatsapp:chat-1"), null, 20);

                Assert.Empty(page.Messages);
                Assert.True(page.HasMore);
                Assert.Equal("c1", page.NextCursor);
                Assert.True(page.Retryable);
                Assert.False(page.Complete);
                Assert.Equal("remote history unavailable", page.Error);
            }
        }

        [Fact]
        public async Task GetHistoryAsync_DefaultsToCompleteNonRetryable_WhenHubOmitsNewFields()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                if (req["action"]?.ToString() == "message.history")
                {
                    return Reply(req, new JObject { ["items"] = new JArray(), ["has_more"] = false }).ToString();
                }
                return Reply(req, new JObject()).ToString();
            };

            using (var backend = await ConnectBackendAsync(wsFactory))
            {
                var page = await backend.GetHistoryAsync(new ConversationKey(ConversationType.Private, "qq:chat-1"), null, 20);

                Assert.True(page.Complete);
                Assert.False(page.Retryable);
                Assert.Null(page.Error);
            }
        }

        [Fact]
        public async Task ResolveMediaUrlAsync_WhatsAppHistoryResource_UsesWhatsAppEvenWhenTeamsIsFirst()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            string routedPlatform = null;
            string routedResourceId = null;
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var action = req["action"]?.ToString();
                if (action == "hub.platforms")
                {
                    return Reply(req, new JArray
                    {
                        new JObject { ["platform"] = "teams", ["display_name"] = "Teams", ["connected"] = true, ["self_id"] = "t-1" },
                        new JObject { ["platform"] = "whatsapp", ["display_name"] = "WhatsApp", ["connected"] = true, ["self_id"] = "wa-1" }
                    }).ToString();
                }
                if (action == "media.resolve")
                {
                    routedPlatform = req["platform"]?.ToString();
                    routedResourceId = req["params"]?["resource_id"]?.ToString();
                    return Reply(req, new JObject { ["url"] = "/media/wa/history-1?token=hmac.sig" }).ToString();
                }
                return Reply(req, new JObject()).ToString();
            };

            using (var backend = await ConnectBackendAsync(wsFactory))
            {
                await backend.GetSelfProfileAsync();
                var url = await backend.ResolveMediaUrlAsync("whatsapp-history:chat-1:m-1");

                Assert.Equal("whatsapp", routedPlatform);
                Assert.Equal("whatsapp-history:chat-1:m-1", routedResourceId);
                Assert.Equal("http://127.0.0.1:9500/media/wa/history-1?token=hmac.sig&access_token=hub-user-token", url);
            }
        }

        [Fact]
        public async Task LoadOlderHistoryAsync_HubRetryablePage_KeepsCursorAndAllowsManualRetry()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            var historyCursors = new List<string>();
            var historyCalls = 0;
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var action = req["action"]?.ToString();
                if (action == "hub.platforms")
                {
                    return Reply(req, new JArray
                    {
                        new JObject { ["platform"] = "teams", ["display_name"] = "Teams", ["connected"] = true, ["self_id"] = "t-1", ["self_name"] = "Me" },
                        new JObject { ["platform"] = "whatsapp", ["display_name"] = "WhatsApp", ["connected"] = true, ["self_id"] = "wa-1" }
                    }).ToString();
                }
                if (action == "contact.list" || action == "group.list" || action == "chat.list")
                {
                    return Reply(req, new JArray()).ToString();
                }
                if (action == "message.history")
                {
                    historyCalls++;
                    historyCursors.Add(req["params"]?["cursor"]?.ToString() ?? "<none>");
                    if (historyCalls == 1)
                    {
                        return Reply(req, HistoryPageJson("m-1", "newer", "c1", true)).ToString();
                    }
                    if (historyCalls == 2)
                    {
                        return Reply(req, new JObject
                        {
                            ["items"] = new JArray(),
                            ["has_more"] = false,
                            ["next_cursor"] = "",
                            ["complete"] = false,
                            ["retryable"] = true,
                            ["error"] = "WhatsApp history is still syncing"
                        }).ToString();
                    }
                    return Reply(req, HistoryPageJson("m-0", "older", "", false)).ToString();
                }
                return Reply(req, new JObject()).ToString();
            };

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.AnnaHub,
                ServerUrl = "ws://127.0.0.1:9500/ws",
                AccessToken = "hub-user-token"
            });

            var peer = new ConversationKey(ConversationType.Private, "whatsapp:chat-1");
            using var roomVm = new ChatRoomViewModel(store);
            await roomVm.OpenAsync(peer, "Alice");

            Assert.Equal(1, historyCalls);
            Assert.True(roomVm.HasMoreHistory);
            Assert.False(roomVm.IsHistoryRetryable);
            Assert.True(roomVm.CanAutoLoadOlder);
            Assert.Equal("Older", roomVm.LoadOlderLabel);

            await roomVm.LoadOlderHistoryAsync();

            Assert.Equal(2, historyCalls);
            Assert.True(roomVm.HasMoreHistory);
            Assert.True(roomVm.IsHistoryRetryable);
            Assert.True(roomVm.HasOlderHistory);
            Assert.False(roomVm.CanAutoLoadOlder);
            Assert.Equal("Retry", roomVm.LoadOlderLabel);
            Assert.Equal("WhatsApp history is still syncing", roomVm.HistoryStatusText);
            Assert.True(roomVm.LoadOlderCommand.CanExecute(null));

            await roomVm.LoadOlderHistoryAsync();

            Assert.Equal(3, historyCalls);
            Assert.Equal(new List<string> { "<none>", "c1", "c1" }, historyCursors);
            Assert.False(roomVm.IsHistoryRetryable);
            Assert.False(roomVm.HasMoreHistory);
            Assert.False(roomVm.HasOlderHistory);
            Assert.Null(roomVm.HistoryStatusText);
            Assert.Equal("Older", roomVm.LoadOlderLabel);
            Assert.False(roomVm.LoadOlderCommand.CanExecute(null));
            Assert.Contains(roomVm.Messages, m => m.MessageId == "m-1");
            Assert.Contains(roomVm.Messages, m => m.MessageId == "m-0");
        }

        private static JObject HistoryPageJson(string id, string text, string nextCursor, bool hasMore)
        {
            return new JObject
            {
                ["items"] = new JArray
                {
                    new JObject
                    {
                        ["platform"] = "whatsapp",
                        ["chat_id"] = "whatsapp:chat-1",
                        ["message_id"] = id,
                        ["sender_id"] = "whatsapp:peer-1",
                        ["sender_name"] = "Alice",
                        ["timestamp"] = 1700000000000L,
                        ["segments"] = new JArray
                        {
                            new JObject { ["type"] = "text", ["text"] = text }
                        }
                    }
                },
                ["next_cursor"] = nextCursor,
                ["has_more"] = hasMore,
                ["complete"] = !hasMore,
                ["retryable"] = false
            };
        }
    }
}
