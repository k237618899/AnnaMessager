using System.Collections.Generic;
using System.Threading.Tasks;
using Anna.Core.Backends.Common;
using Anna.Core.Domain;
using Anna.Core.State;
using Anna.Core.Tests.Fakes;
using Anna.Core.ViewModels;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Anna.Core.Tests
{
    public sealed class HubPlatformFilterTests
    {
        [Fact]
        public async Task HubMode_SkipsTeamsBridge_AndFiltersConversationsByPlatform()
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
                            new JObject { ["platform"] = "teams", ["display_name"] = "Teams", ["connected"] = true },
                            new JObject { ["platform"] = "line", ["display_name"] = "LINE", ["connected"] = true }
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
                                new JObject { ["platform"] = "teams", ["chat_id"] = "teams:t1", ["chat_type"] = "private", ["title"] = "Teams Peer" },
                                new JObject { ["platform"] = "line", ["chat_id"] = "line:l1", ["chat_type"] = "private", ["title"] = "LINE Peer" },
                                new JObject { ["platform"] = "qq", ["chat_id"] = "qq:q1", ["chat_type"] = "group", ["title"] = "QQ Group" }
                            }
                        }
                    }.ToString();
                }

                if (action == "contact.list" || action == "group.list")
                {
                    return new JObject { ["id"] = id, ["ok"] = true, ["data"] = new JArray() }.ToString();
                }

                return new JObject { ["id"] = id, ["ok"] = true, ["data"] = new JObject() }.ToString();
            };

            var factory = new ChatBackendFactory(wsFactory);
            var settings = new InMemorySettingsStore();
            using (var store = new ChatSessionStore(factory, settings: settings))
            {
                await store.ConnectAndSyncAsync(new ServerProfile
                {
                    Protocol = BackendProtocol.AnnaHub,
                    ServerUrl = "ws://127.0.0.1:9500/ws"
                });

                Assert.True(store.IsHubMode);

                var mainVm = new MainViewModel(store, settings);
                Assert.True(mainVm.IsHubMode);
                Assert.Equal(3, mainVm.ChatList.Conversations.Count);

                // In "all" mode, ShowPlatformBadge is true
                foreach (var conv in mainVm.ChatList.Conversations)
                {
                    Assert.True(conv.ShowPlatformBadge);
                }

                // Filter to "teams"
                mainVm.SelectPlatformFilterCommand.Execute("teams");
                Assert.Single(mainVm.ChatList.Conversations);
                Assert.Equal("teams:t1", mainVm.ChatList.Conversations[0].Key.PeerId);
                Assert.False(mainVm.ChatList.Conversations[0].ShowPlatformBadge);

                // Filter to "line"
                mainVm.SelectPlatformFilterCommand.Execute("line");
                Assert.Single(mainVm.ChatList.Conversations);
                Assert.Equal("line:l1", mainVm.ChatList.Conversations[0].Key.PeerId);
                Assert.False(mainVm.ChatList.Conversations[0].ShowPlatformBadge);

                // Back to "all"
                mainVm.SelectPlatformFilterCommand.Execute("all");
                Assert.Equal(3, mainVm.ChatList.Conversations.Count);
                Assert.True(mainVm.ChatList.Conversations[0].ShowPlatformBadge);
            }
        }

        [Fact]
        public void ConversationSummary_PlatformBadges_MatchSpec()
        {
            var qq = new ConversationSummary { PlatformCode = "qq" };
            var teams = new ConversationSummary { PlatformCode = "teams" };
            var wa = new ConversationSummary { PlatformCode = "whatsapp" };
            var line = new ConversationSummary { PlatformCode = "line" };
            var tg = new ConversationSummary { PlatformCode = "telegram" };

            Assert.Equal("QQ", qq.PlatformBadgeText);
            Assert.Equal("#765CA8", qq.PlatformBadgeColorHex);

            Assert.Equal("Tms", teams.PlatformBadgeText);
            Assert.Equal("#5B5FC7", teams.PlatformBadgeColorHex);

            Assert.Equal("WA", wa.PlatformBadgeText);
            Assert.Equal("#25D366", wa.PlatformBadgeColorHex);

            Assert.Equal("Line", line.PlatformBadgeText);
            Assert.Equal("#06C755", line.PlatformBadgeColorHex);

            Assert.Equal("TG", tg.PlatformBadgeText);
            Assert.Equal("#26A5E4", tg.PlatformBadgeColorHex);

            Assert.True(qq.ShowPlatformBadge);
            qq.IsAllPlatformFilterActive = false;
            Assert.False(qq.ShowPlatformBadge);
        }

        [Fact]
        public async Task HubMode_TelegramFilterChip_UsesTelegramLabel()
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
                            new JObject { ["platform"] = "telegram", ["display_name"] = "Telegram", ["connected"] = true }
                        }
                    }.ToString();
                }

                if (action == "chat.list")
                {
                    return new JObject
                    {
                        ["id"] = id,
                        ["ok"] = true,
                        ["data"] = new JObject { ["items"] = new JArray() }
                    }.ToString();
                }

                if (action == "contact.list" || action == "group.list")
                {
                    return new JObject { ["id"] = id, ["ok"] = true, ["data"] = new JArray() }.ToString();
                }

                return new JObject { ["id"] = id, ["ok"] = true, ["data"] = new JObject() }.ToString();
            };

            var factory = new ChatBackendFactory(wsFactory);
            var settings = new InMemorySettingsStore();
            using (var store = new ChatSessionStore(factory, settings: settings))
            {
                await store.ConnectAndSyncAsync(new ServerProfile
                {
                    Protocol = BackendProtocol.AnnaHub,
                    ServerUrl = "ws://127.0.0.1:9500/ws"
                });

                var mainVm = new MainViewModel(store, settings);
                Assert.Contains(mainVm.PlatformFilters, c => c.Code == "telegram" && c.Label == "Telegram");
            }
        }
    }
}
