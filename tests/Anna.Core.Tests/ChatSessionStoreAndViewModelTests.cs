using System.Linq;
using System.Threading.Tasks;
using Anna.Core.Abstractions;
using Anna.Core.Backends.Common;
using Anna.Core.Domain;
using Anna.Core.Mvvm;
using Anna.Core.State;
using Anna.Core.Tests.Fakes;
using Anna.Core.ViewModels;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Anna.Core.Tests
{
    public sealed class ChatSessionStoreAndViewModelTests
    {
        [Fact]
        public async Task Store_DeduplicatesMessagesAndTracksUnreadCounts()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                return action switch
                {
                    "get_login_info" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":100,\"nickname\":\"Me\"}}}}",
                    "get_friends_with_category" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "get_group_list" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "get_recent_contact" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "send_private_msg" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"message_id\":888}}}}",
                    _ => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{}}}}"
                };
            };

            var backendFactory = new ChatBackendFactory(wsFactory, new FakeHttpTransport());
            using var store = new ChatSessionStore(backendFactory);
            var settings = new InMemorySettingsStore();

            var loginVm = new LoginViewModel(store, settings)
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001"
            };
            await loginVm.ConnectAsync();

            var chatListVm = new ChatListViewModel(store);
            var peer = new ConversationKey(ConversationType.Private, "200");

            // Push duplicate message twice while chat is inactive -> unread should be 1, message count 1
            var incomingJson = new JObject
            {
                ["post_type"] = "message",
                ["message_type"] = "private",
                ["self_id"] = 100,
                ["user_id"] = 200,
                ["message_id"] = 701,
                ["time"] = 1734200000,
                ["message"] = new JArray { new JObject { ["type"] = "text", ["data"] = new JObject { ["text"] = "Ping" } } }
            }.ToString();

            wsFactory.Latest.SimulateIncomingText(incomingJson);
            wsFactory.Latest.SimulateIncomingText(incomingJson);

            Assert.Single(chatListVm.Conversations);
            Assert.Equal(1, chatListVm.Conversations[0].UnreadCount);
            Assert.Single(store.GetMessagesSnapshot(peer));

            // Open chat -> unread resets to 0
            using var roomVm = new ChatRoomViewModel(store);
            await roomVm.OpenAsync(peer, "Friend 200");
            Assert.Equal(0, chatListVm.Conversations[0].UnreadCount);

            // Send text -> message added optimistically and transitions to Sent
            roomVm.InputText = "Pong";
            await roomVm.SendTextAsync();

            Assert.Equal(2, roomVm.Messages.Count);
            Assert.Equal("888", roomVm.Messages[1].MessageId);
            Assert.Equal(MessageSendState.Sent, roomVm.Messages[1].SendState);
        }

        [Fact]
        public async Task Runner_TransitionsToReconnectingOnDrop()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            using var runner = new Anna.Core.Transport.ReconnectingWebSocketRunner(wsFactory);

            var states = new System.Collections.Generic.List<ConnectionState>();
            runner.StateChanged += (_, n) => states.Add(n.State);

            await runner.StartAsync(
                new System.Uri("ws://127.0.0.1:3001"),
                null,
                autoReconnect: true,
                heartbeatTimeoutSeconds: 0,
                cancellationToken: System.Threading.CancellationToken.None);

            wsFactory.Latest.SimulateDrop(new System.Exception("Network reset"));
            await Task.Delay(50);

            Assert.Contains(ConnectionState.Connecting, states);
            Assert.Contains(ConnectionState.Connected, states);
            Assert.Contains(ConnectionState.Reconnecting, states);
        }

        [Fact]
        public async Task CoalescedPersistence_FlushAndRamCap_WorkCorrectly()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_login_info") return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":10001,\"nickname\":\"Me\"}}}}";
                return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}";
            };

            var repo = new InMemoryChatRepository();
            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()), repo);
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            for (var i = 1; i <= 310; i++)
            {
                wsFactory.Latest.SimulateIncomingText(new JObject
                {
                    ["post_type"] = "message",
                    ["message_type"] = "group",
                    ["group_id"] = 901,
                    ["user_id"] = 20002,
                    ["message_id"] = i,
                    ["time"] = 1734200000 + i,
                    ["message"] = $"msg {i}"
                }.ToString());
            }

            var inRam = store.GetMessagesSnapshot(new ConversationKey(ConversationType.Group, "901"));
            Assert.True(inRam.Count <= 300);

            await store.FlushPendingPersistenceAsync();
            var persisted = await repo.LoadMessagesAsync(new ConversationKey(ConversationType.Group, "901"), 400);
            Assert.Equal(inRam.Count, persisted.Count);
        }

        [Fact]
        public async Task LoginViewModel_SaveProfile_UpdatesExistingDefaultServerInsteadOfKeepingOldOne()
        {
            var settings = new InMemorySettingsStore();
            var original = new ServerProfile
            {
                Id = "srv-1",
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://old-host:3001",
                AccessToken = "old-token",
                IsDefault = true
            };
            await settings.SaveServersAsync(new[] { original });
            await settings.SavePreferencesAsync(new AppPreferences { AutoLogin = true });

            var wsFactory = new FakeWebSocketTransportFactory();
            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()), new InMemoryChatRepository(), null, settings);
            var vm = new LoginViewModel(store, settings, new InlineUiDispatcher());

            await vm.InitializeAsync(allowAutoLogin: false);
            Assert.Equal("ws://old-host:3001", vm.ServerUrl);
            Assert.Equal("old-token", vm.AccessToken);

            vm.ServerUrl = "wss://new-host:11490";
            vm.AccessToken = "new-token";
            vm.Protocol = BackendProtocol.Milky;
            await vm.SaveProfileAsync();

            var persisted = await settings.GetServersAsync();
            Assert.Single(persisted);
            Assert.Equal("wss://new-host:11490", persisted[0].ServerUrl);
            Assert.Equal("new-token", persisted[0].AccessToken);
            Assert.Equal(BackendProtocol.Milky, persisted[0].Protocol);
            Assert.True(persisted[0].IsDefault);
        }

        [Fact]
        public async Task ChatSessionStore_SwitchingAccounts_IsolatesConversationsAndMessages()
        {
            var currentUserId = "10001";
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_login_info")
                {
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":{currentUserId},\"nickname\":\"User{currentUserId}\"}}}}";
                }
                if (action == "get_friend_list" && currentUserId == "10001")
                {
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[{{\"user_id\":555,\"nickname\":\"OldFriend\"}}]}}";
                }
                return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}";
            };

            var repo = new InMemoryChatRepository();
            var settings = new InMemorySettingsStore();
            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()), repo, null, settings);

            var profile = new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            };

            await store.ConnectAndSyncAsync(profile);
            wsFactory.Latest.SimulateIncomingText(new JObject
            {
                ["post_type"] = "message",
                ["message_type"] = "private",
                ["user_id"] = 555,
                ["message_id"] = 1,
                ["time"] = 1734200001,
                ["message"] = "secret from account 1"
            }.ToString());

            Assert.Single(store.GetConversationsSnapshot());
            Assert.Single(store.GetMessagesSnapshot(new ConversationKey(ConversationType.Private, "555")));

            // Switch to a different QQ account on the same backend URL
            currentUserId = "20002";
            await store.ConnectAndSyncAsync(profile);

            Assert.Empty(store.GetConversationsSnapshot());
            Assert.Empty(store.GetContactsSnapshot());
            Assert.Empty(store.GetMessagesSnapshot(new ConversationKey(ConversationType.Private, "555")));
        }

        [Fact]
        public async Task ChatSessionStore_DualTeamsBridge_RoutesMessagesAndClearsWhenDisabled()
        {
            var qqSent = 0;
            var teamsSent = 0;
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_login_info") return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":10001,\"nickname\":\"QQMe\"}}}}";
                if (action == "get_friends_with_category") return $"{{\"status\":\"failed\",\"retcode\":1404,\"echo\":\"{echo}\",\"data\":null}}";
                if (action == "get_friend_list")
                {
                    // Distinguish primary vs teams by call order or return same dummy friend
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[{{\"user_id\":777,\"nickname\":\"Colleague\"}}]}}";
                }
                if (action == "send_private_msg")
                {
                    var uid = req["params"]?["user_id"]?.Value<long>() ?? 0;
                    if (uid == 777) teamsSent++;
                    else qqSent++;
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"message_id\":99}}}}";
                }
                return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}";
            };

            var settings = new InMemorySettingsStore();
            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()), new InMemoryChatRepository(), null, settings);
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            store.ApplyPreferences(new AppPreferences
            {
                EnableTeamsBridge = true,
                TeamsBridgeUrl = "ws://127.0.0.1:11491"
            });
            await store.RefreshTeamsAsync();

            var teamsContact = store.GetContactsSnapshot().FirstOrDefault(c => c.UserId == "teams:777");
            Assert.NotNull(teamsContact);
            Assert.Equal("Teams", teamsContact.CategoryName);

            var conv = store.GetOrCreateConversation(new ConversationKey(ConversationType.Private, "teams:777"), "[Teams] Colleague");
            await store.SendMessageAsync(conv.Key, new System.Collections.Generic.List<UnifiedSegment> { new TextSegment { Text = "hi teams" } });
            Assert.Equal(1, teamsSent);
            Assert.Equal(0, qqSent);

            // Disable Teams toggle -> Teams contacts and conversations should disappear cleanly
            store.ApplyPreferences(new AppPreferences { EnableTeamsBridge = false, TeamsBridgeUrl = "ws://127.0.0.1:11491" });
            for (var i = 0; i < 20 && store.GetContactsSnapshot().Any(c => c.UserId == "teams:777"); i++)
            {
                await Task.Delay(25);
            }
            Assert.DoesNotContain(store.GetContactsSnapshot(), c => c.UserId == "teams:777");
            Assert.DoesNotContain(store.GetConversationsSnapshot(), c => c.Key.PeerId == "teams:777");
        }
    }
}
