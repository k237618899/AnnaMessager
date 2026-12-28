using System.Linq;
using System.Threading.Tasks;
using Anna.Core.Abstractions;
using Anna.Core.Backends.Common;
using Anna.Core.Domain;
using Anna.Core.State;
using Anna.Core.Tests.Fakes;
using Anna.Core.ViewModels;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Anna.Core.Tests
{
    public sealed class ChatRoomViewModelTests
    {
        [Fact]
        public async Task OnStoreMessageAdded_Increments_PendingBelowCount_When_Not_At_Bottom()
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
                    "get_recent_contact" => $"{{\"status\":\"failed\",\"retcode\":1404,\"echo\":\"{echo}\"}}",
                    _ => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{}}}}"
                };
            };

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            using var mainVm = new MainViewModel(store, new InMemorySettingsStore());
            Assert.True(mainVm.ChatList.ShowNoRecentContactsHint);
            Assert.Equal("Connected", mainVm.ConnectionStatusText);

            var peer = new ConversationKey(ConversationType.Private, "200");
            using var roomVm = new ChatRoomViewModel(store);
            await roomVm.OpenAsync(peer, "Friend 200");

            roomVm.IsAtBottom = false;
            wsFactory.Latest.SimulateIncomingText(new JObject
            {
                ["post_type"] = "message",
                ["message_type"] = "private",
                ["self_id"] = 100,
                ["user_id"] = 200,
                ["message_id"] = 501,
                ["time"] = 1734200010,
                ["message"] = new JArray { new JObject { ["type"] = "text", ["data"] = new JObject { ["text"] = "New below" } } }
            }.ToString());

            Assert.Equal(1, roomVm.PendingBelowCount);
            roomVm.MarkScrolledToBottomCommand.Execute(null);
            Assert.True(roomVm.IsAtBottom);
            Assert.Equal(0, roomVm.PendingBelowCount);
        }

        [Fact]
        public async Task ResolveImageUrlAsync_Deduplicates_Concurrent_Calls()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            var http = new FakeHttpTransport();
            http.ResponsesByAction["get_login_info"] = "{\"status\":\"ok\",\"retcode\":0,\"data\":{\"uin\":100,\"nickname\":\"Me\"}}";
            http.ResponsesByAction["get_friend_list"] = "{\"status\":\"ok\",\"retcode\":0,\"data\":{\"friends\":[]}}";
            http.ResponsesByAction["get_group_list"] = "{\"status\":\"ok\",\"retcode\":0,\"data\":{\"groups\":[]}}";
            http.ResponsesByAction["get_resource_temp_url"] = "{\"status\":\"ok\",\"retcode\":0,\"data\":{\"url\":\"https://cdn.test/resolved.png\"}}";

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, http));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.Milky,
                ServerUrl = "http://127.0.0.1:8080",
                HeartbeatTimeoutSeconds = 0
            });

            using var roomVm = new ChatRoomViewModel(store);
            var seg = new ImageSegment { ResourceId = "res-shared-99" };

            var t1 = roomVm.ResolveImageUrlAsync(seg);
            var t2 = roomVm.ResolveImageUrlAsync(seg);
            var results = await Task.WhenAll(t1, t2);

            Assert.Equal("https://cdn.test/resolved.png", results[0]);
            Assert.Equal("https://cdn.test/resolved.png", results[1]);

            // Subsequent call returns from cache without extra HTTP request
            var cached = await roomVm.ResolveImageUrlAsync(seg);
            Assert.Equal("https://cdn.test/resolved.png", cached);

            var resolveRequests = http.Requests.Count(r => r.Uri.AbsolutePath.EndsWith("get_resource_temp_url"));
            Assert.Equal(1, resolveRequests);
        }

        [Fact]
        public async Task IncomingReply_ResolvesTargetPreviewViaGetMsg()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_login_info") return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":100,\"nickname\":\"Me\"}}}}";
                if (action == "get_friends_with_category" || action == "get_group_list" || action == "get_recent_contact")
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}";
                if (action == "get_msg")
                {
                    return new JObject
                    {
                        ["status"] = "ok",
                        ["retcode"] = 0,
                        ["echo"] = echo,
                        ["data"] = new JObject
                        {
                            ["message_type"] = "group",
                            ["group_id"] = 777,
                            ["message_id"] = 42,
                            ["user_id"] = 222,
                            ["sender"] = new JObject { ["nickname"] = "Alice" },
                            ["message"] = new JArray { new JObject { ["type"] = "text", ["data"] = new JObject { ["text"] = "Original question" } } }
                        }
                    }.ToString();
                }
                return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{}}}}";
            };

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            var peer = new ConversationKey(ConversationType.Group, "777");
            using var roomVm = new ChatRoomViewModel(store);
            await roomVm.OpenAsync(peer, "TestGroup");

            wsFactory.Latest.SimulateIncomingText(new JObject
            {
                ["post_type"] = "message",
                ["message_type"] = "group",
                ["group_id"] = 777,
                ["self_id"] = 100,
                ["user_id"] = 333,
                ["message_id"] = 43,
                ["time"] = 1734200020,
                ["message"] = new JArray
                {
                    new JObject { ["type"] = "reply", ["data"] = new JObject { ["id"] = "42" } },
                    new JObject { ["type"] = "text", ["data"] = new JObject { ["text"] = "Here is the answer" } }
                }
            }.ToString());

            await Task.Delay(100);

            var replySeg = Assert.IsType<ReplySegment>(roomVm.Messages[0].Segments[0]);
            Assert.Equal("Alice", replySeg.SenderName);
            Assert.Equal("Original question", replySeg.QuotedPreview);
        }

        [Fact]
        public async Task ConcurrentMessageSentBeforeRpcReturn_DoesNotDuplicateInRoom()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_login_info") return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":100,\"nickname\":\"Me\"}}}}";
                if (action == "get_friends_with_category" || action == "get_group_list" || action == "get_recent_contact")
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}";
                if (action == "send_group_msg")
                {
                    // Simulate LLOneBot broadcasting message_sent BEFORE RPC echo returns.
                    wsFactory.Latest.SimulateIncomingText(new JObject
                    {
                        ["post_type"] = "message_sent",
                        ["message_type"] = "group",
                        ["group_id"] = 555,
                        ["self_id"] = 100,
                        ["user_id"] = 100,
                        ["message_id"] = 9001,
                        ["time"] = 1734200100,
                        ["message"] = new JArray { new JObject { ["type"] = "text", ["data"] = new JObject { ["text"] = "No dupe" } } }
                    }.ToString());
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"message_id\":9001}}}}";
                }
                return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{}}}}";
            };

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            var peer = new ConversationKey(ConversationType.Group, "555");
            using var roomVm = new ChatRoomViewModel(store);
            await roomVm.OpenAsync(peer, "Group 555");

            roomVm.InputText = "No dupe";
            await roomVm.SendTextAsync();

            Assert.Single(roomVm.Messages);
            Assert.Equal("9001", roomVm.Messages[0].MessageId);
        }

        [Fact]
        public async Task MuteAllGroupsByDefault_SuppressesGroupNotifications()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_login_info") return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":100,\"nickname\":\"Me\"}}}}";
                return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}";
            };

            var notifyCount = 0;
            var notifier = new CountingNotificationService(() => notifyCount++);
            var settings = new InMemorySettingsStore();
            await settings.SavePreferencesAsync(new AppPreferences { EnableNotifications = true, MuteAllGroupsByDefault = true });

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()), notifications: notifier, settings: settings);
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            wsFactory.Latest.SimulateIncomingText(new JObject
            {
                ["post_type"] = "message",
                ["message_type"] = "group",
                ["group_id"] = 801,
                ["self_id"] = 100,
                ["user_id"] = 201,
                ["message_id"] = 11,
                ["time"] = 1734200200,
                ["message"] = new JArray { new JObject { ["type"] = "text", ["data"] = new JObject { ["text"] = "Muted group msg\nline2" } } }
            }.ToString());

            var conv = store.GetConversationsSnapshot().Single();
            Assert.True(conv.IsMuted);
            Assert.Equal(1, conv.UnreadCount);
            Assert.Equal("Muted group msg line2", conv.LastMessagePreview);
            Assert.Equal(0, notifyCount);
        }

        private sealed class CountingNotificationService : Anna.Core.Abstractions.INotificationService
        {
            private readonly System.Action _onNotify;
            public CountingNotificationService(System.Action onNotify) => _onNotify = onNotify;
            public void ShowMessageNotification(ConversationSummary conversation, UnifiedMessage message) => _onNotify();
        }

        [Fact]
        public async Task ChatListViewModel_ReconcilesWithoutReset_AndUpdatesLivePreviewAcrossClockSkew()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_login_info") return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":100,\"nickname\":\"Me\"}}}}";
                return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}";
            };

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            var peer1 = new ConversationKey(ConversationType.Group, "101");
            var peer2 = new ConversationKey(ConversationType.Group, "102");
            // Create conversations where Group B already has a phone-skewed future timestamp (+30s)
            store.GetOrCreateConversation(peer1, "Group A").LastMessageTime = System.DateTimeOffset.UtcNow.AddMinutes(-1);
            store.GetOrCreateConversation(peer2, "Group B").LastMessageTime = System.DateTimeOffset.UtcNow.AddSeconds(30);

            using var listVm = new ChatListViewModel(store);
            var hadReset = false;
            listVm.Conversations.CollectionChanged += (_, e) =>
            {
                if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) hadReset = true;
            };

            // Live incoming message for Group B with an older server timestamp must STILL update preview and move to top without Reset!
            wsFactory.Latest.SimulateIncomingText(new JObject
            {
                ["post_type"] = "message",
                ["message_type"] = "group",
                ["group_id"] = 102,
                ["self_id"] = 100,
                ["user_id"] = 202,
                ["message_id"] = 301,
                ["time"] = System.DateTimeOffset.UtcNow.AddSeconds(-30).ToUnixTimeSeconds(),
                ["message"] = new JArray { new JObject { ["type"] = "text", ["data"] = new JObject { ["text"] = "Fresh live message" } } }
            }.ToString());

            Assert.False(hadReset);
            Assert.Equal(peer2, listVm.Conversations[0].Key);
            Assert.Equal("Fresh live message", listVm.Conversations[0].LastMessagePreview);
            Assert.Equal(1, listVm.Conversations[0].UnreadCount);
        }

        [Fact]
        public async Task LoadStickersAsync_PaginatesAllCustomStickers()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_login_info") return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":100,\"nickname\":\"Me\"}}}}";
                if (action == "fetch_custom_face")
                {
                    var arr = new JArray();
                    for (int i = 0; i < 90; i++) arr.Add($"https://p.qpic.cn/qq_expression/{i}/0");
                    return new JObject { ["status"] = "ok", ["retcode"] = 0, ["echo"] = echo, ["data"] = arr }.ToString();
                }
                return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}";
            };

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            using var roomVm = new ChatRoomViewModel(store);
            await roomVm.LoadStickersCommand.ExecuteAsync();

            Assert.Equal(24, roomVm.CustomStickerUrls.Count);
            Assert.True(roomVm.HasMoreStickers);

            roomVm.LoadMoreStickersCommand.Execute(null);
            Assert.Equal(48, roomVm.CustomStickerUrls.Count);
            Assert.True(roomVm.HasMoreStickers);

            roomVm.LoadMoreStickersCommand.Execute(null);
            Assert.Equal(72, roomVm.CustomStickerUrls.Count);
            Assert.True(roomVm.HasMoreStickers);

            roomVm.LoadMoreStickersCommand.Execute(null);
            Assert.Equal(90, roomVm.CustomStickerUrls.Count);
            Assert.False(roomVm.HasMoreStickers);

            roomVm.TrimStickersOnClose();
            Assert.Empty(roomVm.CustomStickerUrls);
        }

        [Fact]
        public async Task GetForwardDetailsAsync_Loads_And_Caches_OneBot11_Nodes()
        {
            var forwardCalls = 0;
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_forward_msg")
                {
                    forwardCalls++;
                    return new JObject
                    {
                        ["status"] = "ok",
                        ["retcode"] = 0,
                        ["echo"] = echo,
                        ["data"] = new JObject
                        {
                            ["messages"] = new JArray
                            {
                                new JObject
                                {
                                    ["time"] = 1734200100,
                                    ["sender"] = new JObject { ["user_id"] = 301, ["nickname"] = "Alice" },
                                    ["message"] = new JArray { new JObject { ["type"] = "text", ["data"] = new JObject { ["text"] = "Inner quote 1" } } }
                                },
                                new JObject
                                {
                                    ["time"] = 1734200110,
                                    ["sender"] = new JObject { ["user_id"] = 302, ["nickname"] = "Bob" },
                                    ["message"] = new JArray { new JObject { ["type"] = "text", ["data"] = new JObject { ["text"] = "Inner quote 2" } } }
                                }
                            }
                        }
                    }.ToString();
                }

                return action switch
                {
                    "get_login_info" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":100,\"nickname\":\"Me\"}}}}",
                    "get_friends_with_category" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "get_group_list" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "get_recent_contact" => $"{{\"status\":\"failed\",\"retcode\":1404,\"echo\":\"{echo}\"}}",
                    _ => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{}}}}"
                };
            };

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            using var roomVm = new ChatRoomViewModel(store);
            var first = await roomVm.GetForwardDetailsAsync("fwd-900");
            var second = await roomVm.GetForwardDetailsAsync("fwd-900");

            Assert.Equal(2, first.Count);
            Assert.Equal("Alice", first[0].SenderName);
            Assert.Equal("Inner quote 1", first[0].GetPreviewText());
            Assert.Equal(2, second.Count);
            Assert.Equal(1, forwardCalls);
        }

        [Fact]
        public async Task ResolveMediaSegmentUrlAsync_And_FormatBubbleBodyText_Handle_Forward_Audio_Video()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            var http = new FakeHttpTransport();
            http.ResponsesByAction["get_login_info"] = "{\"status\":\"ok\",\"retcode\":0,\"data\":{\"uin\":100,\"nickname\":\"Me\"}}";
            http.ResponsesByAction["get_friend_list"] = "{\"status\":\"ok\",\"retcode\":0,\"data\":{\"friends\":[]}}";
            http.ResponsesByAction["get_group_list"] = "{\"status\":\"ok\",\"retcode\":0,\"data\":{\"groups\":[]}}";
            http.ResponsesByAction["get_resource_temp_url"] = "{\"status\":\"ok\",\"retcode\":0,\"data\":{\"url\":\"https://cdn.test/media.mp4\"}}";

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, http));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.Milky,
                ServerUrl = "http://127.0.0.1:8080",
                HeartbeatTimeoutSeconds = 0
            });

            using var roomVm = new ChatRoomViewModel(store);
            var direct = await roomVm.ResolveMediaSegmentUrlAsync("https://cdn.test/direct.amr", "res-unused");
            var resolved = await roomVm.ResolveMediaSegmentUrlAsync(string.Empty, "res-video-1");
            Assert.Equal("https://cdn.test/direct.amr", direct);
            Assert.Equal("https://cdn.test/media.mp4", resolved);

            var msg = new UnifiedMessage
            {
                Segments =
                {
                    new TextSegment { Text = "Watch this" },
                    new ForwardSegment { ForwardId = "fwd-1", Title = "Chat History" },
                    new AudioSegment { ResourceId = "aud-1", DurationSeconds = 12 },
                    new VideoSegment { ResourceId = "vid-1", DurationSeconds = 5 }
                }
            };

            Assert.Equal("Watch this", SegmentPreviewFormatter.FormatBubbleBodyText(msg));
            Assert.Contains("[Forward: Chat History]", msg.GetPreviewText());
            Assert.Contains("[Audio 12s]", msg.GetPreviewText());
            Assert.Contains("[Video]", msg.GetPreviewText());
        }

        [Fact]
        public async Task OnStoreMessageAdded_Trims_SlidingWindow_And_Only_AutoScrolls_For_Self()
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
                    "get_recent_contact" => $"{{\"status\":\"failed\",\"retcode\":1404,\"echo\":\"{echo}\"}}",
                    _ => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{}}}}"
                };
            };

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            using var roomVm = new ChatRoomViewModel(store);
            await roomVm.OpenAsync(new ConversationKey(ConversationType.Private, "200"), "Friend 200");

            var scrollRequests = 0;
            roomVm.ScrollToBottomRequested += (_, __) => scrollRequests++;

            for (var i = 1; i <= 105; i++)
            {
                wsFactory.Latest.SimulateIncomingText(new JObject
                {
                    ["post_type"] = "message",
                    ["message_type"] = "private",
                    ["self_id"] = 100,
                    ["user_id"] = 200,
                    ["message_id"] = 1000 + i,
                    ["time"] = 1734200000 + i,
                    ["message"] = new JArray { new JObject { ["type"] = "text", ["data"] = new JObject { ["text"] = $"Msg {i}" } } }
                }.ToString());
            }

            Assert.Equal(0, scrollRequests);
            Assert.InRange(roomVm.Messages.Count, 80, 100);
            Assert.True(roomVm.HasMoreHistory);

            wsFactory.Latest.SimulateIncomingText(new JObject
            {
                ["post_type"] = "message_sent",
                ["message_type"] = "private",
                ["self_id"] = 100,
                ["user_id"] = 100,
                ["target_id"] = 200,
                ["message_id"] = 2001,
                ["time"] = 1734200500,
                ["message"] = new JArray { new JObject { ["type"] = "text", ["data"] = new JObject { ["text"] = "From me" } } }
            }.ToString());

            Assert.Equal(1, scrollRequests);
        }

        [Fact]
        public async Task OneBot11Codec_Parses_JsonCard_And_Resolves_Audio_Via_GetRecord_Mp3()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_record")
                {
                    var outFmt = req["params"]?["out_format"]?.ToString();
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"base64\":\"QUJDREVGRw==\",\"out_format\":\"{outFmt}\"}}}}";
                }

                return action switch
                {
                    "get_login_info" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":100,\"nickname\":\"Me\"}}}}",
                    "get_friends_with_category" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "get_group_list" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "get_recent_contact" => $"{{\"status\":\"failed\",\"retcode\":1404,\"echo\":\"{echo}\"}}",
                    _ => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{}}}}"
                };
            };

            var cardSegments = Anna.Core.Backends.OneBot11.OneBot11SegmentCodec.Parse(new JArray
            {
                new JObject
                {
                    ["type"] = "json",
                    ["data"] = new JObject
                    {
                        ["data"] = "{\"prompt\":\"[QQ小程序]嗶哩嗶哩\",\"meta\":{\"detail_1\":{\"title\":\"哔哩哔哩\",\"desc\":\"測試影片\",\"qqdocurl\":\"https://b23.tv/test\"}}}"
                    }
                }
            });

            Assert.Single(cardSegments);
            var preview = SegmentPreviewFormatter.BuildPreviewText(cardSegments);
            Assert.Contains("[QQ小程序]嗶哩嗶哩", preview);
            Assert.Contains("https://b23.tv/test", preview);

            var dupCardSegments = Anna.Core.Backends.OneBot11.OneBot11SegmentCodec.Parse(new JArray
            {
                new JObject
                {
                    ["type"] = "json",
                    ["data"] = new JObject
                    {
                        ["data"] = "{\"prompt\":\"[QQ小程序]QQ餐廳的凌晨三點，地板亮了\",\"meta\":{\"detail_1\":{\"title\":\"QQ小遊戲\",\"desc\":\"QQ餐廳的凌晨三點，地板亮了\"}}}"
                    }
                }
            });
            var dupPreview = SegmentPreviewFormatter.BuildPreviewText(dupCardSegments);
            Assert.Equal("[QQ小程序]QQ餐廳的凌晨三點，地板亮了", dupPreview);

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            using var roomVm = new ChatRoomViewModel(store);
            var audioSeg = new AudioSegment { Url = "https://cdn.test/voice.amr", ResourceId = "voice_1.amr", DurationSeconds = 4 };
            var resolvedAudio = await roomVm.ResolveAudioUrlAsync(audioSeg);
            Assert.Equal("data:audio/mp3;base64,QUJDREVGRw==", resolvedAudio);
        }

        [Fact]
        public async Task LoadOlderHistoryAsync_Allows_AutoLoad_Past_160_And_Trims_Newest_Tail()
        {
            var nextStart = 1000;
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_group_msg_history")
                {
                    var arr = new JArray();
                    var cursorToken = req["params"]?["message_seq"];
                    var endSeq = cursorToken != null ? cursorToken.Value<int>() : nextStart;
                    var startSeq = endSeq - 49;
                    for (int s = startSeq; s <= endSeq; s++)
                    {
                        arr.Add(new JObject
                        {
                            ["post_type"] = "message",
                            ["message_type"] = "group",
                            ["group_id"] = 888,
                            ["user_id"] = 200,
                            ["message_id"] = s,
                            ["message_seq"] = s,
                            ["time"] = 1734200000 + s,
                            ["sender"] = new JObject { ["user_id"] = 200, ["nickname"] = "Peer" },
                            ["message"] = new JArray { new JObject { ["type"] = "text", ["data"] = new JObject { ["text"] = $"Hist {s}" } } }
                        });
                    }
                    return new JObject
                    {
                        ["status"] = "ok",
                        ["retcode"] = 0,
                        ["echo"] = echo,
                        ["data"] = new JObject { ["messages"] = arr }
                    }.ToString();
                }

                return action switch
                {
                    "get_login_info" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":100,\"nickname\":\"Me\"}}}}",
                    "get_friends_with_category" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "get_group_list" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "get_recent_contact" => $"{{\"status\":\"failed\",\"retcode\":1404,\"echo\":\"{echo}\"}}",
                    _ => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{}}}}"
                };
            };

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            using var roomVm = new ChatRoomViewModel(store);
            await roomVm.OpenAsync(new ConversationKey(ConversationType.Group, "888"), "Group 888");
            roomVm.IsAtBottom = false;

            for (int page = 0; page < 4; page++)
            {
                Assert.True(roomVm.CanAutoLoadOlder);
                await roomVm.LoadOlderHistoryAsync();
            }

            Assert.True(roomVm.CanAutoLoadOlder);
            Assert.InRange(roomVm.Messages.Count, 80, 140);

            roomVm.MarkScrolledToBottomCommand.Execute(null);
            Assert.True(roomVm.IsAtBottom);
            Assert.Contains(roomVm.Messages, m => m.MessageId == "1000");
        }

        [Fact]
        public async Task OneBot11Codec_And_ViewModel_Handle_Inline_Nested_Forward_Nodes()
        {
            var segments = Anna.Core.Backends.OneBot11.OneBot11SegmentCodec.Parse(new JArray
            {
                new JObject
                {
                    ["type"] = "forward",
                    ["data"] = new JObject
                    {
                        ["content"] = new JArray
                        {
                            new JObject
                            {
                                ["sender"] = new JObject { ["user_id"] = 401, ["nickname"] = "NestedSender" },
                                ["time"] = 1734200200,
                                ["message"] = new JArray
                                {
                                    new JObject { ["type"] = "image", ["data"] = new JObject { ["url"] = "https://cdn.test/inner.jpg" } }
                                }
                            }
                        }
                    }
                }
            });

            var fwd = Assert.IsType<ForwardSegment>(Assert.Single(segments));
            Assert.NotNull(fwd.InlineMessages);
            Assert.Single(fwd.InlineMessages);
            Assert.Equal("NestedSender", fwd.InlineMessages[0].SenderName);
            Assert.IsType<ImageSegment>(Assert.Single(fwd.InlineMessages[0].Segments));

            using var store = new ChatSessionStore(new ChatBackendFactory(new FakeWebSocketTransportFactory(), new FakeHttpTransport()));
            using var roomVm = new ChatRoomViewModel(store);
            var details = await roomVm.GetForwardDetailsAsync(fwd);
            Assert.Single(details);
            Assert.Equal("NestedSender", details[0].SenderName);
        }

        [Fact]
        public async Task ContactsViewModel_Preserves_Backend_CategorySortOrder()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_friends_with_category")
                {
                    return new JObject
                    {
                        ["status"] = "ok",
                        ["retcode"] = 0,
                        ["echo"] = echo,
                        ["data"] = new JArray
                        {
                            new JObject
                            {
                                ["categoryId"] = 2,
                                ["categorySortId"] = 3,
                                ["categoryName"] = "家",
                                ["buddyList"] = new JArray { new JObject { ["user_id"] = 3, ["nickname"] = "FriendJia" } }
                            },
                            new JObject
                            {
                                ["categoryId"] = 0,
                                ["categorySortId"] = 0,
                                ["categoryName"] = "苟",
                                ["buddyList"] = new JArray { new JObject { ["user_id"] = 1, ["nickname"] = "FriendGou" } }
                            },
                            new JObject
                            {
                                ["categoryId"] = 5,
                                ["categorySortId"] = 2,
                                ["categoryName"] = "国",
                                ["buddyList"] = new JArray { new JObject { ["user_id"] = 2, ["nickname"] = "FriendGuo" } }
                            }
                        }
                    }.ToString();
                }

                return action switch
                {
                    "get_login_info" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":100,\"nickname\":\"Me\"}}}}",
                    "get_group_list" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "get_recent_contact" => $"{{\"status\":\"failed\",\"retcode\":1404,\"echo\":\"{echo}\"}}",
                    _ => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{}}}}"
                };
            };

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            using var contactsVm = new ContactsViewModel(store);
            var headers = contactsVm.Entries.Where(e => e.IsHeader).Select(e => e.CategoryName).ToList();
            Assert.Equal(new[] { "苟", "国", "家" }, headers);
        }

        [Fact]
        public async Task UnifiedMessage_AudioState_And_Voice_File_Send_And_Resolve()
        {
            var sentActions = new System.Collections.Generic.List<string>();
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                sentActions.Add(action ?? string.Empty);
                if (action == "get_group_file_url")
                {
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"url\":\"https://cdn.test/report.pdf\"}}}}";
                }
                if (action == "upload_group_file")
                {
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"file_id\":\"f-999\"}}}}";
                }
                if (action == "send_group_msg")
                {
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"message_id\":999}}}}";
                }

                return action switch
                {
                    "get_login_info" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":100,\"nickname\":\"Me\"}}}}",
                    "get_friends_with_category" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "get_group_list" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "get_recent_contact" => $"{{\"status\":\"failed\",\"retcode\":1404,\"echo\":\"{echo}\"}}",
                    _ => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{}}}}"
                };
            };

            var voiceMsg = new UnifiedMessage
            {
                Segments = { new AudioSegment { DurationSeconds = 12 } }
            };
            Assert.Equal("\uE768", voiceMsg.AudioPlayGlyph);
            Assert.Equal("0:12", voiceMsg.AudioDurationText);
            voiceMsg.UpdateAudioPlaybackState(true, 7);
            Assert.Equal("\uE769", voiceMsg.AudioPlayGlyph);
            Assert.Equal("0:07", voiceMsg.AudioDurationText);
            voiceMsg.UpdateAudioPlaybackState(false, null, null);
            Assert.Equal("\uE768", voiceMsg.AudioPlayGlyph);
            Assert.Equal("0:12", voiceMsg.AudioDurationText);

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            using var roomVm = new ChatRoomViewModel(store);
            await roomVm.OpenAsync(new ConversationKey(ConversationType.Group, "777"), "Group 777");

            await roomVm.SendVoiceAsync("QUFBQQ==", 5);
            await roomVm.SendFileAsync("report.pdf", "QkJCQg==", 4);
            var fileUrl = await roomVm.ResolveFileUrlAsync(new FileSegment { FileId = "fid-1", FileName = "report.pdf" });

            Assert.Contains("send_group_msg", sentActions);
            Assert.Contains("upload_group_file", sentActions);
            Assert.Equal("https://cdn.test/report.pdf", fileUrl);
        }

        [Fact]
        public async Task RefreshImageUrlAsync_Fetches_Fresh_Url_Via_GetMsg_On_Expired_Cache()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_msg")
                {
                    return new JObject
                    {
                        ["status"] = "ok",
                        ["retcode"] = 0,
                        ["echo"] = echo,
                        ["data"] = new JObject
                        {
                            ["message_type"] = "group",
                            ["group_id"] = 777,
                            ["user_id"] = 200,
                            ["message_id"] = 888,
                            ["time"] = 1734200100,
                            ["message"] = new JArray
                            {
                                new JObject
                                {
                                    ["type"] = "image",
                                    ["data"] = new JObject
                                    {
                                        ["file"] = "pic.jpg",
                                        ["url"] = "https://cdn.test/fresh.jpg?rkey=NEW"
                                    }
                                }
                            }
                        }
                    }.ToString();
                }

                if (action == "get_image")
                {
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"url\":\"https://cdn.test/from_get_image.png\"}}}}";
                }

                return action switch
                {
                    "get_login_info" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":100,\"nickname\":\"Me\"}}}}",
                    "get_friends_with_category" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "get_group_list" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "get_recent_contact" => $"{{\"status\":\"failed\",\"retcode\":1404,\"echo\":\"{echo}\"}}",
                    _ => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{}}}}"
                };
            };

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            wsFactory.Latest.SimulateIncomingText(new JObject
            {
                ["post_type"] = "message",
                ["message_type"] = "group",
                ["group_id"] = 777,
                ["self_id"] = 100,
                ["user_id"] = 200,
                ["message_id"] = 888,
                ["time"] = 1734200100,
                ["message"] = new JArray
                {
                    new JObject
                    {
                        ["type"] = "image",
                        ["data"] = new JObject { ["file"] = "pic.jpg", ["url"] = "https://cdn.test/expired.jpg?rkey=OLD" }
                    }
                }
            }.ToString());

            using var roomVm = new ChatRoomViewModel(store);
            await roomVm.OpenAsync(new ConversationKey(ConversationType.Group, "777"), "Group 777");

            var msg = roomVm.FindMessageById("888");
            Assert.NotNull(msg);
            var staleSeg = Assert.IsType<ImageSegment>(Assert.Single(msg.Segments));

            var refreshed = await roomVm.RefreshImageUrlAsync(msg, staleSeg);
            Assert.Equal("https://cdn.test/fresh.jpg?rkey=NEW", refreshed);
            Assert.Equal("https://cdn.test/fresh.jpg?rkey=NEW", staleSeg.Url);

            var noIdSeg = new ImageSegment { FileName = "legacy.png", Url = "https://cdn.test/stale.png" };
            var fallbackRefreshed = await roomVm.RefreshImageUrlAsync(new UnifiedMessage { MessageId = string.Empty }, noIdSeg);
            Assert.Equal("https://cdn.test/from_get_image.png", fallbackRefreshed);
        }

        [Fact]
        public async Task QqFace_Catalog_Formatting_And_SendFaceAsync_Work()
        {
            Assert.Equal("[坚毅]", QqFaceCatalog.GetDisplayText("469"));
            Assert.Equal("[Face:99999]", QqFaceCatalog.GetDisplayText("99999"));
            Assert.Equal(
                "https://cdn.jsdelivr.net/gh/koishijs/QFace@master/public/assets/qq_emoji/469/png/469.png",
                QqFaceCatalog.GetFaceImageUrl("469"));

            var faceOnlyMsg = new UnifiedMessage();
            faceOnlyMsg.Segments.Add(new FaceSegment { FaceId = "469" });
            Assert.Equal(string.Empty, SegmentPreviewFormatter.FormatBubbleBodyText(faceOnlyMsg));
            Assert.Equal("[坚毅]", SegmentPreviewFormatter.FormatFriendlyPreview(faceOnlyMsg));

            var mixedMsg = new UnifiedMessage();
            mixedMsg.Segments.Add(new TextSegment { Text = "hi " });
            mixedMsg.Segments.Add(new FaceSegment { FaceId = "14" });
            Assert.Equal("hi ", SegmentPreviewFormatter.FormatBubbleBodyText(mixedMsg));
            Assert.Equal("hi [微笑]", SegmentPreviewFormatter.FormatFriendlyPreview(mixedMsg));

            var sentRequests = new System.Collections.Generic.List<JObject>();
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "send_group_msg")
                {
                    sentRequests.Add(req);
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"message_id\":9001}}}}";
                }

                return action switch
                {
                    "get_login_info" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":10001,\"nickname\":\"Me\"}}}}",
                    "get_friends_with_category" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "get_group_list" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "get_recent_contact" => $"{{\"status\":\"failed\",\"retcode\":1404,\"echo\":\"{echo}\"}}",
                    _ => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{}}}}"
                };
            };

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            using var roomVm = new ChatRoomViewModel(store);
            await roomVm.OpenAsync(new ConversationKey(ConversationType.Group, "777"), "Group 777");
            await roomVm.SendFaceAsync("469");

            var sent = Assert.Single(sentRequests);
            var segments = sent["params"]?["message"] as JArray;
            Assert.NotNull(segments);
            Assert.Single(segments);
            Assert.Equal("face", segments[0]?["type"]?.ToString());
            Assert.Equal("469", segments[0]?["data"]?["id"]?.ToString());
        }

        [Fact]
        public async Task BackgroundCheckRunner_And_IsInBackground_Notify_Correctly()
        {
            var settings = new InMemorySettingsStore();
            await settings.SaveServersAsync(new[]
            {
                new ServerProfile
                {
                    Protocol = BackendProtocol.OneBot11,
                    ServerUrl = "ws://127.0.0.1:3001",
                    HeartbeatTimeoutSeconds = 0,
                    IsDefault = true
                }
            });

            var repo = new InMemoryChatRepository();
            var baselineTime = System.DateTimeOffset.FromUnixTimeSeconds(1734200000);
            await repo.SaveConversationsAsync(new[]
            {
                new ConversationSummary
                {
                    Key = new ConversationKey(ConversationType.Group, "777"),
                    Title = "Active Group",
                    LastMessageId = "100",
                    LastMessageTime = baselineTime,
                    IsMuted = false
                },
                new ConversationSummary
                {
                    Key = new ConversationKey(ConversationType.Group, "888"),
                    Title = "Muted Group",
                    LastMessageId = "200",
                    LastMessageTime = baselineTime,
                    IsMuted = true
                }
            });

            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_login_info")
                {
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":10001,\"nickname\":\"Me\"}}}}";
                }
                if (action == "get_recent_contact")
                {
                    return $"{{\"status\":\"failed\",\"retcode\":1404,\"echo\":\"{echo}\"}}";
                }
                if (action == "get_group_msg_history")
                {
                    var gid = req["params"]?["group_id"]?.ToString();
                    if (gid == "777")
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
                                    new JObject
                                    {
                                        ["message_type"] = "group",
                                        ["group_id"] = 777,
                                        ["user_id"] = 20002,
                                        ["message_id"] = 100,
                                        ["time"] = 1734200000,
                                        ["sender"] = new JObject { ["nickname"] = "Alice" },
                                        ["message"] = "old message"
                                    },
                                    new JObject
                                    {
                                        ["message_type"] = "group",
                                        ["group_id"] = 777,
                                        ["user_id"] = 10001,
                                        ["message_id"] = 101,
                                        ["time"] = 1734200010,
                                        ["sender"] = new JObject { ["nickname"] = "Me" },
                                        ["message"] = "self echo"
                                    },
                                    new JObject
                                    {
                                        ["message_type"] = "group",
                                        ["group_id"] = 777,
                                        ["user_id"] = 20002,
                                        ["message_id"] = 102,
                                        ["time"] = 1734200020,
                                        ["sender"] = new JObject { ["nickname"] = "Alice" },
                                        ["message"] = "new ping"
                                    }
                                }
                            }
                        }.ToString();
                    }
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"messages\":[]}}}}";
                }
                return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{}}}}";
            };

            var notifyCount = 0;
            var notifier = new CountingNotificationService(() => notifyCount++);
            var factory = new ChatBackendFactory(wsFactory, new FakeHttpTransport());

            // Option A active => Option B runner should skip
            await settings.SavePreferencesAsync(new AppPreferences { EnableNotifications = true, KeepBackgroundConnection = true });
            var skipped = await BackgroundCheckRunner.CheckForNewMessagesAsync(settings, repo, factory, notifier);
            Assert.Equal(0, skipped);
            Assert.Equal(0, notifyCount);

            // Option B active => notifies once for msg 102, skips muted 888 and self 101
            await settings.SavePreferencesAsync(new AppPreferences { EnableNotifications = true, KeepBackgroundConnection = false });
            var firstRun = await BackgroundCheckRunner.CheckForNewMessagesAsync(settings, repo, factory, notifier);
            Assert.Equal(1, firstRun);
            Assert.Equal(1, notifyCount);

            // Consecutive run with no newer messages => does not double-notify
            var secondRun = await BackgroundCheckRunner.CheckForNewMessagesAsync(settings, repo, factory, notifier);
            Assert.Equal(0, secondRun);
            Assert.Equal(1, notifyCount);

            // Foreground vs Background notification behavior on active chat
            var liveCount = 0;
            using var store = new ChatSessionStore(factory, repo, new CountingNotificationService(() => liveCount++), settings);
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });
            store.SetActiveConversation(new ConversationKey(ConversationType.Group, "777"));

            store.IsInBackground = true;
            wsFactory.Latest.SimulateIncomingText(new JObject
            {
                ["post_type"] = "message",
                ["message_type"] = "group",
                ["group_id"] = 777,
                ["user_id"] = 20002,
                ["message_id"] = 103,
                ["time"] = 1734200030,
                ["sender"] = new JObject { ["nickname"] = "Alice" },
                ["message"] = "screen locked msg"
            }.ToString());

            Assert.Equal(1, liveCount);
        }

        [Fact]
        public async Task SelfSent_Image_And_Voice_Hydrate_And_ResolveAudioUrl_Works()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "get_login_info") return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":100,\"nickname\":\"Me\"}}}}";
                if (action == "send_group_msg") return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"message_id\":5001}}}}";
                if (action == "get_msg")
                {
                    return new JObject
                    {
                        ["status"] = "ok",
                        ["retcode"] = 0,
                        ["echo"] = echo,
                        ["data"] = new JObject
                        {
                            ["message_type"] = "group",
                            ["group_id"] = 777,
                            ["user_id"] = 100,
                            ["message_id"] = 5001,
                            ["time"] = 1734200500,
                            ["message"] = new JArray
                            {
                                new JObject
                                {
                                    ["type"] = "record",
                                    ["data"] = new JObject
                                    {
                                        ["file"] = "voice_5001.amr",
                                        ["url"] = "https://cdn.test/voice_5001.amr"
                                    }
                                }
                            }
                        }
                    }.ToString();
                }
                if (action == "get_record")
                {
                    return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"url\":\"https://cdn.test/voice_5001.mp3\"}}}}";
                }
                return $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}";
            };

            using var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            using var roomVm = new ChatRoomViewModel(store);
            await roomVm.OpenAsync(new ConversationKey(ConversationType.Group, "777"), "Group 777");
            await roomVm.SendVoiceAsync("QUFBQQ==", 4);

            var sentMsg = System.Linq.Enumerable.Last(roomVm.Messages);
            var audSeg = System.Linq.Enumerable.First(System.Linq.Enumerable.OfType<AudioSegment>(sentMsg.Segments));
            Assert.Equal("voice_5001.amr", audSeg.ResourceId);
            Assert.Null(audSeg.Base64Data);

            var resolved = await roomVm.ResolveAudioUrlAsync(sentMsg, audSeg);
            Assert.Equal("https://cdn.test/voice_5001.mp3", resolved);

            var localOnlySeg = new AudioSegment { Base64Data = "QkJCQg==" };
            var localFallback = await roomVm.ResolveAudioUrlAsync(new UnifiedMessage { MessageId = "local_99" }, localOnlySeg);
            Assert.Equal("base64://QkJCQg==", localFallback);
        }
    }
}
