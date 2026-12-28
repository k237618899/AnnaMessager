using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Anna.Core.Abstractions;
using Anna.Core.Backends.AnnaHub;
using Anna.Core.Backends.Common;
using Anna.Core.Domain;
using Anna.Core.State;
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

        [Fact]
        public async Task ChatSessionStore_SendMessageAsync_MarksOptimisticFailed_WhenUploadThrows()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var id = req["id"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "hub.platforms")
                {
                    return new JObject { ["id"] = id, ["ok"] = true, ["data"] = new JArray() }.ToString();
                }
                if (action == "chat.list" || action == "contact.list" || action == "group.list")
                {
                    return new JObject { ["id"] = id, ["ok"] = true, ["data"] = new JArray() }.ToString();
                }
                return new JObject { ["id"] = id, ["ok"] = true, ["data"] = new JObject() }.ToString();
            };
            var http = new FakeHttpTransport
            {
                PostBytesHandler = (_, __, ___, ____) => new HttpResponseData
                {
                    StatusCode = 503,
                    Body = "{\"error\":\"gateway unavailable\"}"
                }
            };

            var backendFactory = new ChatBackendFactory(wsFactory, http);
            using (var store = new ChatSessionStore(backendFactory))
            {
                await store.ConnectAndSyncAsync(new ServerProfile
                {
                    Protocol = BackendProtocol.AnnaHub,
                    ServerUrl = "ws://127.0.0.1:9500/ws",
                    AccessToken = "tok"
                });

                var conv = new ConversationKey(ConversationType.Private, "telegram:999");
                var notifiedCount = 0;
                UnifiedMessage? addedMsg = null;
                store.MessageAdded += (_, m) => addedMsg = m;
                store.MessageUpdated += (_, __) => notifiedCount++;

                var validPng = Convert.ToBase64String(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    store.SendMessageAsync(conv, new List<UnifiedSegment>
                    {
                        new ImageSegment { Base64Data = validPng }
                    }));

                Assert.NotNull(addedMsg);
                Assert.Equal(MessageSendState.Failed, addedMsg!.SendState);
                Assert.True(notifiedCount > 0);
            }
        }

        [Theory]
        [InlineData("{\"media_id\":123,\"url\":true}")]
        [InlineData("{\"media_id\":{},\"url\":[]}")]
        [InlineData("not-json{")]
        [InlineData("")]
        public async Task UploadBase64MediaAsync_RejectsInvalidOrNonStringResponse(string responseBody)
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            var http = new FakeHttpTransport
            {
                PostBytesHandler = (_, __, ___, ____) => new HttpResponseData
                {
                    StatusCode = 200,
                    Body = responseBody
                }
            };

            using (var backend = new AnnaHubBackend(wsFactory, http))
            {
                await backend.ConnectAsync(new ServerProfile
                {
                    Protocol = BackendProtocol.AnnaHub,
                    ServerUrl = "ws://127.0.0.1:9500/ws"
                });

                var validJpg = Convert.ToBase64String(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 });
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    backend.SendMessageAsync(
                        new ConversationKey(ConversationType.Private, "line:u1"),
                        new List<UnifiedSegment> { new ImageSegment { Base64Data = validJpg } }));
            }
        }

        [Theory]
        [InlineData(401, "{\"error\":\"unauthorized\"}")]
        [InlineData(413, "{\"error\":\"payload too large\"}")]
        [InlineData(503, "{\"error\":\"unavailable\"}")]
        public async Task UploadBase64MediaAsync_RejectsHttpErrorStatuses(int statusCode, string responseBody)
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            var http = new FakeHttpTransport
            {
                PostBytesHandler = (_, __, ___, ____) => new HttpResponseData
                {
                    StatusCode = statusCode,
                    Body = responseBody
                }
            };

            using (var backend = new AnnaHubBackend(wsFactory, http))
            {
                await backend.ConnectAsync(new ServerProfile
                {
                    Protocol = BackendProtocol.AnnaHub,
                    ServerUrl = "ws://127.0.0.1:9500/ws"
                });

                var validJpg = Convert.ToBase64String(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 });
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    backend.SendMessageAsync(
                        new ConversationKey(ConversationType.Private, "line:u1"),
                        new List<UnifiedSegment> { new ImageSegment { Base64Data = validJpg } }));

                Assert.Contains($"HTTP {statusCode}", ex.Message);
            }
        }

        [Fact]
        public async Task UploadBase64MediaAsync_RejectsInvalidBase64()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            var http = new FakeHttpTransport();

            using (var backend = new AnnaHubBackend(wsFactory, http))
            {
                await backend.ConnectAsync(new ServerProfile
                {
                    Protocol = BackendProtocol.AnnaHub,
                    ServerUrl = "ws://127.0.0.1:9500/ws"
                });

                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    backend.SendMessageAsync(
                        new ConversationKey(ConversationType.Private, "line:u1"),
                        new List<UnifiedSegment> { new ImageSegment { Base64Data = "%%%NOT-BASE64%%%" } }));

                Assert.Empty(http.Requests);
            }
        }

        [Fact]
        public async Task IncomingEvents_HandleJValueData_WithoutThrowing()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            var msgReceivedCount = 0;
            var recalledCount = 0;
            var platformsChangedCount = 0;

            using (var backend = new AnnaHubBackend(wsFactory))
            {
                backend.MessageReceived += (_, __) => msgReceivedCount++;
                backend.MessageRecalled += (_, __) => recalledCount++;
                backend.PlatformsChanged += (_, __) => platformsChangedCount++;

                await backend.ConnectAsync(new ServerProfile
                {
                    Protocol = BackendProtocol.AnnaHub,
                    ServerUrl = "ws://127.0.0.1:9500/ws"
                });

                var events = new[] { "message.created", "message.recalled", "platform.status" };
                var payloads = new JToken[] { JValue.CreateNull(), new JValue("bad"), new JValue(42) };
                foreach (var evt in events)
                {
                    foreach (var data in payloads)
                    {
                        wsFactory.Latest.SimulateIncomingText(new JObject
                        {
                            ["event"] = evt,
                            ["data"] = data
                        }.ToString());
                    }
                }

                Assert.Equal(0, msgReceivedCount);
                Assert.Equal(0, recalledCount);
                Assert.Equal(0, platformsChangedCount);
            }
        }

        [Fact]
        public async Task UploadFileAsync_UploadsXlsxAndSendsFileSegment()
        {
            var xlsxBytes = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x06, 0x00 };
            var http = new FakeHttpTransport();
            http.PostBytesHandler = (uri, body, contentType, headers) => new HttpResponseData
            {
                StatusCode = 200,
                Body = new JObject
                {
                    ["media_id"] = "abc123.xlsx",
                    ["url"] = "/media/abc123.xlsx?token=sig"
                }.ToString()
            };

            JArray? capturedSegments = null;
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                if (req["action"]?.ToString() == "message.send")
                {
                    capturedSegments = req["params"]?["segments"] as JArray;
                    return new JObject
                    {
                        ["id"] = req["id"],
                        ["ok"] = true,
                        ["data"] = new JObject
                        {
                            ["message_id"] = "srv-file-1",
                            ["timestamp"] = 1798188900000L,
                            ["segments"] = capturedSegments
                        }
                    }.ToString();
                }
                return new JObject { ["id"] = req["id"], ["ok"] = true, ["data"] = new JObject() }.ToString();
            };

            using (var backend = new AnnaHubBackend(wsFactory, http))
            {
                await backend.ConnectAsync(new ServerProfile
                {
                    Protocol = BackendProtocol.AnnaHub,
                    ServerUrl = "ws://127.0.0.1:9500/ws",
                    AccessToken = "user-token"
                });

                var res = await backend.UploadFileAsync(
                    new ConversationKey(ConversationType.Private, "teams:chat1"),
                    "Mechanical Drill SOW.xlsx",
                    Convert.ToBase64String(xlsxBytes));

                Assert.True(res.Success);
                Assert.Equal("srv-file-1", res.MessageId);
            }

            Assert.Single(http.Requests);
            Assert.Equal("http://127.0.0.1:9500/media/client-upload", http.Requests[0].Uri.AbsoluteUri);
            Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", http.Requests[0].ContentType);
            Assert.Equal("Mechanical Drill SOW.xlsx", http.Requests[0].Headers!["X-File-Name"]);
            Assert.Equal(xlsxBytes, http.Requests[0].RawBytes);

            Assert.NotNull(capturedSegments);
            Assert.Single(capturedSegments!);
            Assert.Equal("file", capturedSegments![0]["type"]?.ToString());
            Assert.Equal("abc123.xlsx", capturedSegments[0]["file_id"]?.ToString());
            Assert.Equal("/media/abc123.xlsx?token=sig", capturedSegments[0]["url"]?.ToString());
            Assert.Equal("Mechanical Drill SOW.xlsx", capturedSegments[0]["file_name"]?.ToString());
            Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", capturedSegments[0]["mime_type"]?.ToString());
            Assert.Equal((long)xlsxBytes.Length, capturedSegments[0]["file_size"]?.Value<long>());
        }

        [Fact]
        public async Task UploadFileAsync_NonAsciiAndUnknownBinary_UseSafeFallbackHeaders()
        {
            var rawBytes = new byte[] { 0x01, 0x02, 0x03, 0x04 };
            var http = new FakeHttpTransport();
            var idx = 0;
            http.PostBytesHandler = (uri, body, contentType, headers) =>
            {
                idx++;
                return new HttpResponseData
                {
                    StatusCode = 200,
                    Body = new JObject
                    {
                        ["media_id"] = $"f{idx}.bin",
                        ["url"] = $"/media/f{idx}.bin?token=t{idx}"
                    }.ToString()
                };
            };

            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                return new JObject { ["id"] = req["id"], ["ok"] = true, ["data"] = new JObject { ["message_id"] = "m" } }.ToString();
            };

            using (var backend = new AnnaHubBackend(wsFactory, http))
            {
                await backend.ConnectAsync(new ServerProfile
                {
                    Protocol = BackendProtocol.AnnaHub,
                    ServerUrl = "ws://127.0.0.1:9500/ws"
                });

                await backend.UploadFileAsync(
                    new ConversationKey(ConversationType.Private, "teams:chat1"),
                    "報表.xlsx",
                    Convert.ToBase64String(new byte[] { 0x50, 0x4B, 0x03, 0x04 }));

                await backend.UploadFileAsync(
                    new ConversationKey(ConversationType.Private, "teams:chat1"),
                    "資料.dat",
                    Convert.ToBase64String(rawBytes));
            }

            Assert.Equal(2, http.Requests.Count);
            Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", http.Requests[0].ContentType);
            Assert.Equal("file.xlsx", http.Requests[0].Headers!["X-File-Name"]);
            Assert.Equal("application/octet-stream", http.Requests[1].ContentType);
            Assert.Equal("file.bin", http.Requests[1].Headers!["X-File-Name"]);
        }

        [Fact]
        public async Task IncomingReadEvents_FireChatReadOnlyWhenZeroUnread()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            var readKeys = new List<ConversationKey>();

            using (var backend = new AnnaHubBackend(wsFactory))
            {
                backend.ChatRead += (_, k) => readKeys.Add(k);
                await backend.ConnectAsync(new ServerProfile
                {
                    Protocol = BackendProtocol.AnnaHub,
                    ServerUrl = "ws://127.0.0.1:9500/ws"
                });

                wsFactory.Latest.SimulateIncomingText(new JObject
                {
                    ["event"] = "chat.read",
                    ["data"] = new JObject { ["chat_id"] = "qq:group:123", ["unread_count"] = 0 }
                }.ToString());

                wsFactory.Latest.SimulateIncomingText(new JObject
                {
                    ["event"] = "message.read",
                    ["data"] = new JObject { ["chat_id"] = "telegram:456", ["still_unread_count"] = 3 }
                }.ToString());

                wsFactory.Latest.SimulateIncomingText(new JObject
                {
                    ["event"] = "message.read",
                    ["data"] = new JObject { ["chat_id"] = "telegram:456", ["still_unread_count"] = 0 }
                }.ToString());
            }

            Assert.Equal(2, readKeys.Count);
            Assert.Equal("qq:group:123", readKeys[0].PeerId);
            Assert.Equal(ConversationType.Group, readKeys[0].Type);
            Assert.Equal("telegram:456", readKeys[1].PeerId);
        }
    }
}
