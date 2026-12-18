using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Anna.Core.Abstractions;
using Anna.Core.Backends.Common;
using Anna.Core.Domain;
using Anna.Core.Transport;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Anna.Core.Backends.OneBot11
{
    /// <summary>
    /// OneBot v11 WebSocket driver compatible with LuckyLilliaBot, Lagrange.OneBot, and legacy NapCat setups.
    /// </summary>
    public sealed class OneBot11Backend : IChatBackend
    {
        private readonly ReconnectingWebSocketRunner _runner;
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JObject>> _pendingEchoes =
            new ConcurrentDictionary<string, TaskCompletionSource<JObject>>(StringComparer.Ordinal);

        private ServerProfile _profile;
        private long _selfUserId;
        private bool _disposed;

        public OneBot11Backend(IWebSocketTransportFactory wsFactory)
        {
            _runner = new ReconnectingWebSocketRunner(wsFactory);
            _runner.StateChanged += OnRunnerStateChanged;
            _runner.TextMessageReceived += OnTextMessageReceived;
        }

        public BackendProtocol Protocol => BackendProtocol.OneBot11;

        public BackendCapabilities Capabilities { get; } = new BackendCapabilities
        {
            SupportsRecentContacts = true,
            SupportsRemoteHistory = true,
            SupportsMarkAsRead = true,
            SupportsRecallMessage = true,
            SupportsSelfSentSync = true,
            SupportsForwardedMessages = true,
            SupportsFileResolution = false,
            SupportsCustomStickers = true
        };

        public ConnectionState ConnectionState => _runner.State;
        public SelfProfile CurrentUser { get; private set; }

        public event EventHandler<ConnectionChangedNotice> ConnectionStateChanged;
        public event EventHandler<UnifiedMessage> MessageReceived;
        public event EventHandler<MessageRecalledNotice> MessageRecalled;

        public async Task ConnectAsync(ServerProfile profile, CancellationToken cancellationToken = default(CancellationToken))
        {
            _profile = profile ?? throw new ArgumentNullException(nameof(profile));
            if (string.IsNullOrWhiteSpace(profile.ServerUrl))
                throw new ArgumentException("ServerUrl is required.", nameof(profile));

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(profile.AccessToken))
            {
                headers["Authorization"] = $"Bearer {profile.AccessToken}";
            }

            await _runner.StartAsync(
                new Uri(profile.ServerUrl),
                headers,
                profile.AutoReconnect,
                profile.HeartbeatTimeoutSeconds,
                cancellationToken).ConfigureAwait(false);
        }

        public async Task DisconnectAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            CancelAllPendingEchoes();
            await _runner.StopAsync().ConfigureAwait(false);
        }

        public async Task<SelfProfile> GetSelfProfileAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            var resp = await InvokeAsync("get_login_info", null, cancellationToken).ConfigureAwait(false);
            var data = resp["data"] as JObject;
            var userId = data?["user_id"]?.ToString() ?? string.Empty;
            var nickname = data?["nickname"]?.ToString() ?? userId;

            if (long.TryParse(userId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
            {
                _selfUserId = parsedId;
            }

            var profile = new SelfProfile
            {
                UserId = userId,
                Nickname = nickname,
                AvatarUrl = !string.IsNullOrEmpty(userId) ? $"https://q1.qlogo.cn/g?b=qq&nk={userId}&s=640" : string.Empty
            };

            if (parsedId > 0)
            {
                try
                {
                    var strangerResp = await TryInvokeAsync(
                        "get_stranger_info",
                        new JObject
                        {
                            ["user_id"] = parsedId,
                            ["no_cache"] = false
                        },
                        cancellationToken).ConfigureAwait(false);
                    var info = strangerResp?["data"] as JObject;
                    if (strangerResp != null && IsOk(strangerResp) && info != null)
                    {
                        var detailedNick = info["nickname"]?.ToString() ?? info["nick"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(detailedNick))
                        {
                            profile.Nickname = detailedNick;
                        }

                        var sign = info["long_nick"]?.ToString()
                            ?? info["longNick"]?.ToString()
                            ?? info["sign"]?.ToString()
                            ?? info["signature"]?.ToString()
                            ?? info["personal_sign"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(sign))
                        {
                            profile.Signature = sign.Trim();
                        }

                        var qid = info["qid"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(qid))
                        {
                            profile.Qid = qid.Trim();
                        }

                        var lvl = info["qqLevel"]?.Value<int?>() ?? info["level"]?.Value<int?>();
                        if (lvl.HasValue && lvl.Value > 0)
                        {
                            profile.Level = lvl.Value;
                        }

                        var sex = info["sex"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(sex))
                        {
                            profile.Gender = sex;
                        }

                        var customAvatar = info["avatar"]?.ToString() ?? info["avatar_url"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(customAvatar) &&
                            (customAvatar.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                             customAvatar.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                        {
                            profile.AvatarUrl = customAvatar;
                        }
                    }
                }
                catch
                {
                }
            }

            CurrentUser = profile;
            return CurrentUser;
        }

        public async Task<IList<ConversationSummary>> GetRecentConversationsAsync(int limit = 50, CancellationToken cancellationToken = default(CancellationToken))
        {
            var result = new List<ConversationSummary>();
            var resp = await TryInvokeAsync("get_recent_contact", new JObject { ["count"] = limit }, cancellationToken).ConfigureAwait(false);
            if (resp == null) return result;
            if (!IsOk(resp))
            {
                // Non-NapCat OB11 backends (e.g., LLOneBot) return 1404 for get_recent_contact; degrade cleanly without misclassifying timeouts.
                if (resp["retcode"]?.Value<int?>() == 1404)
                {
                    Capabilities.SupportsRecentContacts = false;
                }
                return result;
            }

            if (!(resp["data"] is JArray items)) return result;

            foreach (var item in items)
            {
                if (!(item is JObject obj)) continue;
                var peerId = obj["peerUin"]?.ToString() ?? obj["peer_id"]?.ToString() ?? string.Empty;
                var chatType = obj["chatType"]?.Value<int?>() ?? 1;
                var isGroup = chatType == 2;
                var convType = isGroup ? ConversationType.Group : ConversationType.Private;
                if (string.IsNullOrEmpty(peerId)) continue;

                var lastMsg = obj["lastestMsg"] as JObject ?? obj["last_message"] as JObject;
                var preview = string.Empty;
                var msgTime = TimeUtilities.FromUnixSeconds(obj["msgTime"]?.Value<long?>() ?? 0);
                if (lastMsg != null)
                {
                    var segs = OneBot11SegmentCodec.Parse(lastMsg["message"], lastMsg["raw_message"]?.ToString());
                    preview = SegmentPreviewFormatter.BuildPreviewText(segs);
                    if (lastMsg["time"] != null)
                    {
                        msgTime = TimeUtilities.FromUnixSeconds(lastMsg["time"].Value<long>());
                    }
                }

                result.Add(new ConversationSummary
                {
                    Key = new ConversationKey(convType, peerId),
                    Title = obj["remark"]?.ToString() ?? obj["peerName"]?.ToString() ?? peerId,
                    AvatarUrl = BuildAvatarUrl(convType, peerId),
                    LastMessagePreview = preview,
                    LastMessageTime = msgTime,
                    LastMessageId = obj["msgId"]?.ToString() ?? string.Empty
                });
            }

            return result;
        }

        public async Task<IList<ContactInfo>> GetFriendsAsync(bool forceRefresh = false, CancellationToken cancellationToken = default(CancellationToken))
        {
            var list = new List<ContactInfo>();
            var catResp = await TryInvokeAsync("get_friends_with_category", null, cancellationToken).ConfigureAwait(false);
            if (catResp != null && IsOk(catResp) && catResp["data"] is JArray categories)
            {
                var catIdx = 0;
                foreach (var cat in categories)
                {
                    var categoryName = cat["categoryName"]?.ToString() ?? "Friends";
                    var categoryOrder = cat["categorySortId"]?.Value<int?>() ?? cat["categoryId"]?.Value<int?>() ?? catIdx;
                    catIdx++;
                    if (!(cat["buddyList"] is JArray buddies)) continue;
                    foreach (var buddy in buddies)
                    {
                        if (!(buddy is JObject b)) continue;
                        var uid = b["user_id"]?.ToString() ?? string.Empty;
                        if (string.IsNullOrEmpty(uid)) continue;
                        list.Add(new ContactInfo
                        {
                            UserId = uid,
                            Nickname = b["nickname"]?.ToString() ?? uid,
                            Remark = b["remark"]?.ToString() ?? string.Empty,
                            CategoryName = categoryName,
                            CategoryOrder = categoryOrder,
                            AvatarUrl = BuildAvatarUrl(ConversationType.Private, uid)
                        });
                    }
                }
                return list;
            }

            var flatResp = await InvokeAsync("get_friend_list", new JObject { ["no_cache"] = forceRefresh }, cancellationToken).ConfigureAwait(false);
            if (flatResp["data"] is JArray friends)
            {
                foreach (var friend in friends)
                {
                    if (!(friend is JObject f)) continue;
                    var uid = f["user_id"]?.ToString() ?? string.Empty;
                    if (string.IsNullOrEmpty(uid)) continue;
                    list.Add(new ContactInfo
                    {
                        UserId = uid,
                        Nickname = f["nickname"]?.ToString() ?? uid,
                        Remark = f["remark"]?.ToString() ?? string.Empty,
                        AvatarUrl = BuildAvatarUrl(ConversationType.Private, uid)
                    });
                }
            }
            return list;
        }

        public async Task<IList<GroupInfo>> GetGroupsAsync(bool forceRefresh = false, CancellationToken cancellationToken = default(CancellationToken))
        {
            var resp = await InvokeAsync("get_group_list", new JObject { ["no_cache"] = forceRefresh }, cancellationToken).ConfigureAwait(false);
            var list = new List<GroupInfo>();
            if (!(resp["data"] is JArray groups)) return list;

            foreach (var gToken in groups)
            {
                if (!(gToken is JObject g)) continue;
                var gid = g["group_id"]?.ToString() ?? string.Empty;
                if (string.IsNullOrEmpty(gid)) continue;
                list.Add(new GroupInfo
                {
                    GroupId = gid,
                    Name = g["group_name"]?.ToString() ?? gid,
                    MemberCount = g["member_count"]?.Value<int?>() ?? 0,
                    MaxMemberCount = g["max_member_count"]?.Value<int?>() ?? 0,
                    AvatarUrl = BuildAvatarUrl(ConversationType.Group, gid)
                });
            }
            return list;
        }

        public async Task<IList<GroupMemberInfo>> GetGroupMembersAsync(string groupId, bool forceRefresh = false, CancellationToken cancellationToken = default(CancellationToken))
        {
            var resp = await InvokeAsync(
                "get_group_member_list",
                new JObject { ["group_id"] = ToInt64OrString(groupId), ["no_cache"] = forceRefresh },
                cancellationToken).ConfigureAwait(false);

            var list = new List<GroupMemberInfo>();
            if (!(resp["data"] is JArray members)) return list;

            foreach (var mToken in members)
            {
                if (!(mToken is JObject m)) continue;
                var uid = m["user_id"]?.ToString() ?? string.Empty;
                list.Add(new GroupMemberInfo
                {
                    GroupId = groupId,
                    UserId = uid,
                    Nickname = m["nickname"]?.ToString() ?? uid,
                    Card = m["card"]?.ToString() ?? string.Empty,
                    Role = m["role"]?.ToString() ?? "member",
                    AvatarUrl = BuildAvatarUrl(ConversationType.Private, uid)
                });
            }
            return list;
        }

        public async Task<HistoryPage> GetHistoryAsync(
            ConversationKey conversation,
            string cursor = null,
            int count = 20,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var action = conversation.Type == ConversationType.Group ? "get_group_msg_history" : "get_friend_msg_history";
            var paramObj = new JObject
            {
                [conversation.Type == ConversationType.Group ? "group_id" : "user_id"] = ToInt64OrString(conversation.PeerId),
                ["count"] = count
            };
            if (!string.IsNullOrEmpty(cursor))
            {
                if (cursor.StartsWith("seq:", StringComparison.Ordinal) &&
                    long.TryParse(cursor.Substring(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seqVal))
                {
                    paramObj["message_seq"] = seqVal;
                }
                else if (cursor.StartsWith("id:", StringComparison.Ordinal) &&
                         long.TryParse(cursor.Substring(3), NumberStyles.Integer, CultureInfo.InvariantCulture, out var idVal))
                {
                    paramObj["message_seq"] = idVal;
                }
                else if (long.TryParse(cursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var legacySeq))
                {
                    paramObj["message_seq"] = legacySeq;
                }
            }

            var resp = await TryInvokeAsync(action, paramObj, cancellationToken).ConfigureAwait(false);
            if (resp == null || !IsOk(resp))
            {
                return new HistoryPage { HasMore = false };
            }

            var dataObj = resp["data"] as JObject;
            var messagesArray = dataObj?["messages"] as JArray ?? resp["data"] as JArray;
            if (messagesArray == null) return new HistoryPage { HasMore = false };

            var page = new HistoryPage();
            UnifiedMessage earliestMsg = null;
            string earliestCursor = null;

            foreach (var item in messagesArray)
            {
                if (!(item is JObject msgObj)) continue;
                var mapped = MapMessageObject(msgObj, isMessageSentEvent: false, fallbackConversation: conversation);
                if (mapped == null) continue;
                mapped.Conversation = conversation;
                page.Messages.Add(mapped);

                string itemCursor = null;
                if (TryParseInt64Token(msgObj["message_seq"], out var rawMsgSeq) && rawMsgSeq != 0)
                {
                    itemCursor = "seq:" + rawMsgSeq.ToString(CultureInfo.InvariantCulture);
                }
                else if (TryParseInt64Token(msgObj["message_id"], out var rawMsgId) && rawMsgId != 0)
                {
                    itemCursor = "id:" + rawMsgId.ToString(CultureInfo.InvariantCulture);
                }

                if (earliestMsg == null ||
                    mapped.Timestamp < earliestMsg.Timestamp ||
                    (mapped.Timestamp == earliestMsg.Timestamp &&
                     mapped.Sequence > 0 && earliestMsg.Sequence > 0 &&
                     mapped.Sequence < earliestMsg.Sequence))
                {
                    earliestMsg = mapped;
                    earliestCursor = itemCursor;
                }
            }

            var cursorMoved = !string.IsNullOrEmpty(earliestCursor) &&
                              !string.Equals(earliestCursor, cursor, StringComparison.Ordinal);

            page.NextCursor = earliestCursor;
            page.HasMore = page.Messages.Count > 0 && cursorMoved;
            return page;
        }

        public async Task<UnifiedMessage> GetMessageAsync(
            ConversationKey conversation,
            string messageId,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(messageId)) return null;
            var resp = await TryInvokeAsync("get_msg", new JObject { ["message_id"] = ToInt64OrString(messageId) }, cancellationToken).ConfigureAwait(false);
            if (resp == null || !IsOk(resp)) return null;
            if (!(resp["data"] is JObject data)) return null;
            var mapped = MapMessageObject(data, isMessageSentEvent: false);
            if (mapped != null && conversation.IsValid)
            {
                mapped.Conversation = conversation;
            }
            return mapped;
        }

        public async Task<SendMessageResult> SendMessageAsync(
            ConversationKey conversation,
            IList<UnifiedSegment> segments,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var isGroup = conversation.Type == ConversationType.Group;
            var action = isGroup ? "send_group_msg" : "send_private_msg";
            var parameters = new JObject
            {
                [isGroup ? "group_id" : "user_id"] = ToInt64OrString(conversation.PeerId),
                ["message"] = OneBot11SegmentCodec.SerializeOutgoing(segments)
            };

            var resp = await InvokeAsync(action, parameters, cancellationToken).ConfigureAwait(false);
            if (!IsOk(resp))
            {
                return new SendMessageResult
                {
                    Success = false,
                    ErrorMessage = resp["message"]?.ToString() ?? resp["wording"]?.ToString() ?? $"retcode {resp["retcode"]}"
                };
            }

            var msgId = (resp["data"] as JObject)?["message_id"]?.ToString() ?? string.Empty;
            return new SendMessageResult
            {
                Success = true,
                MessageId = msgId,
                Sequence = ParseInt64(msgId),
                Timestamp = DateTimeOffset.UtcNow
            };
        }

        public async Task<bool> RecallMessageAsync(
            ConversationKey conversation,
            string messageId,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var resp = await TryInvokeAsync(
                "delete_msg",
                new JObject { ["message_id"] = ToInt64OrString(messageId) },
                cancellationToken).ConfigureAwait(false);
            return resp != null && IsOk(resp);
        }

        public async Task<bool> MarkAsReadAsync(
            ConversationKey conversation,
            string upToMessageId = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var isGroup = conversation.Type == ConversationType.Group;
            var action = isGroup ? "mark_group_msg_as_read" : "mark_private_msg_as_read";
            var parameters = new JObject
            {
                [isGroup ? "group_id" : "user_id"] = ToInt64OrString(conversation.PeerId)
            };
            var resp = await TryInvokeAsync(action, parameters, cancellationToken).ConfigureAwait(false);
            return resp != null && IsOk(resp);
        }

        public async Task<string> ResolveMediaUrlAsync(string resourceId, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(resourceId)) return resourceId;
            if (resourceId.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                resourceId.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return resourceId;
            }

            if (LooksLikeAudioFile(resourceId))
            {
                var recResp = await TryInvokeAsync(
                    "get_record",
                    new JObject
                    {
                        ["file"] = resourceId,
                        ["out_format"] = "mp3"
                    },
                    cancellationToken).ConfigureAwait(false);
                var resolvedRecord = ExtractMediaResult(recResp, "audio/mp3");
                if (!string.IsNullOrEmpty(resolvedRecord)) return resolvedRecord;
            }

            if (LooksLikeImageFile(resourceId))
            {
                var imgResp = await TryInvokeAsync("get_image", new JObject { ["file"] = resourceId }, cancellationToken).ConfigureAwait(false);
                var resolvedImg = ExtractMediaResult(imgResp, null);
                if (!string.IsNullOrEmpty(resolvedImg)) return resolvedImg;
            }

            var fileResp = await TryInvokeAsync("get_file", new JObject { ["file"] = resourceId }, cancellationToken).ConfigureAwait(false);
            var resolvedFile = ExtractMediaResult(fileResp, null);
            if (!string.IsNullOrEmpty(resolvedFile)) return resolvedFile;

            return resourceId;
        }

        private static bool LooksLikeImageFile(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            var lower = name.ToLowerInvariant();
            return lower.EndsWith(".jpg") || lower.EndsWith(".jpeg") || lower.EndsWith(".png") ||
                   lower.EndsWith(".gif") || lower.EndsWith(".webp") || lower.EndsWith(".bmp");
        }

        private static bool LooksLikeAudioFile(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            var lower = name.ToLowerInvariant();
            return lower.EndsWith(".amr") || lower.EndsWith(".silk") || lower.EndsWith(".slk") ||
                   lower.EndsWith(".wav") || lower.EndsWith(".mp3") || lower.EndsWith(".ogg") ||
                   (!lower.Contains(".") && lower.Length > 0);
        }

        private static string ExtractMediaResult(JObject resp, string base64Mime)
        {
            if (resp == null || !IsOk(resp)) return null;
            var data = resp["data"] as JObject;
            if (data == null) return null;

            var url = data["url"]?.ToString();
            if (!string.IsNullOrEmpty(url) &&
                (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                 url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                return url;
            }

            var b64 = data["base64"]?.ToString();
            if (!string.IsNullOrEmpty(b64))
            {
                return string.IsNullOrEmpty(base64Mime) ? $"base64://{b64}" : $"data:{base64Mime};base64,{b64}";
            }

            return url;
        }

        public async Task<IList<string>> GetCustomStickersAsync(int count = 48, CancellationToken cancellationToken = default(CancellationToken))
        {
            var list = new List<string>();
            var resp = await TryInvokeAsync("fetch_custom_face", new JObject { ["count"] = count }, cancellationToken).ConfigureAwait(false);
            if (resp == null || !IsOk(resp))
            {
                if (resp != null && resp["retcode"]?.Value<int?>() == 1404)
                {
                    Capabilities.SupportsCustomStickers = false;
                }
                return list;
            }

            if (resp["data"] is JArray arr)
            {
                foreach (var token in arr)
                {
                    if (token == null) continue;
                    var url = token.Type == JTokenType.Object ? token["url"]?.ToString() : token.ToString();
                    if (!string.IsNullOrEmpty(url))
                    {
                        list.Add(url);
                        if (count > 0 && list.Count >= count) break;
                    }
                }
            }
            return list;
        }

        public async Task<IList<UnifiedMessage>> GetForwardMessagesAsync(string forwardId, CancellationToken cancellationToken = default(CancellationToken))
        {
            var result = new List<UnifiedMessage>();
            if (string.IsNullOrEmpty(forwardId)) return result;

            var resp = await TryInvokeAsync(
                "get_forward_msg",
                new JObject { ["id"] = forwardId, ["message_id"] = forwardId },
                cancellationToken).ConfigureAwait(false);
            if (resp == null || !IsOk(resp)) return result;

            var dataObj = resp["data"] as JObject;
            var nodes = dataObj?["messages"] as JArray ?? dataObj?["message"] as JArray ?? resp["data"] as JArray;
            if (nodes == null) return result;

            return OneBot11SegmentCodec.ParseForwardNodes(nodes);
        }

        public async Task<string> ResolveFileUrlAsync(
            ConversationKey conversation,
            FileSegment file,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (file == null) return null;
            if (!string.IsNullOrEmpty(file.Url) &&
                (file.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                 file.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                return file.Url;
            }

            if (string.IsNullOrEmpty(file.FileId)) return null;

            if (conversation.Type == ConversationType.Group)
            {
                var resp = await TryInvokeAsync(
                    "get_group_file_url",
                    new JObject
                    {
                        ["group_id"] = ToInt64OrString(conversation.PeerId),
                        ["file_id"] = file.FileId
                    },
                    cancellationToken).ConfigureAwait(false);
                var url = ExtractMediaResult(resp, null);
                if (!string.IsNullOrEmpty(url)) return url;
            }
            else if (conversation.Type == ConversationType.Private)
            {
                var resp = await TryInvokeAsync(
                    "get_private_file_url",
                    new JObject
                    {
                        ["user_id"] = ToInt64OrString(conversation.PeerId),
                        ["file_id"] = file.FileId
                    },
                    cancellationToken).ConfigureAwait(false);
                var url = ExtractMediaResult(resp, null);
                if (!string.IsNullOrEmpty(url)) return url;
            }

            var fallback = await TryInvokeAsync("get_file", new JObject { ["file_id"] = file.FileId, ["file"] = file.FileId }, cancellationToken).ConfigureAwait(false);
            return ExtractMediaResult(fallback, null);
        }

        public async Task<SendMessageResult> UploadFileAsync(
            ConversationKey conversation,
            string fileName,
            string base64Data,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(base64Data) || string.IsNullOrEmpty(fileName))
            {
                return new SendMessageResult { Success = false, ErrorMessage = "Empty file payload." };
            }

            var isGroup = conversation.Type == ConversationType.Group;
            var action = isGroup ? "upload_group_file" : "upload_private_file";
            var parameters = new JObject
            {
                [isGroup ? "group_id" : "user_id"] = ToInt64OrString(conversation.PeerId),
                ["file"] = $"base64://{base64Data}",
                ["name"] = fileName
            };

            var resp = await InvokeAsync(action, parameters, cancellationToken).ConfigureAwait(false);
            if (!IsOk(resp))
            {
                return new SendMessageResult
                {
                    Success = false,
                    ErrorMessage = resp["message"]?.ToString() ?? resp["wording"]?.ToString() ?? $"retcode {resp["retcode"]}"
                };
            }

            return new SendMessageResult
            {
                Success = true,
                MessageId = (resp["data"] as JObject)?["file_id"]?.ToString() ?? $"file_{Guid.NewGuid():N}",
                Timestamp = DateTimeOffset.UtcNow
            };
        }

        private async Task<JObject> InvokeAsync(string action, JObject parameters, CancellationToken ct)
        {
            var echo = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingEchoes[echo] = tcs;

            var payload = new JObject
            {
                ["action"] = action,
                ["params"] = parameters ?? new JObject(),
                ["echo"] = echo
            }.ToString(Formatting.None);

            var timeoutSeconds = _profile?.RequestTimeoutSeconds ?? 30;
            using (var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token))
            using (linked.Token.Register(() => tcs.TrySetCanceled()))
            {
                try
                {
                    await _runner.SendTextAsync(payload, linked.Token).ConfigureAwait(false);
                    return await tcs.Task.ConfigureAwait(false);
                }
                finally
                {
                    _pendingEchoes.TryRemove(echo, out _);
                }
            }
        }

        private async Task<JObject> TryInvokeAsync(string action, JObject parameters, CancellationToken ct)
        {
            try
            {
                return await InvokeAsync(action, parameters, ct).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }

        private void OnTextMessageReceived(object sender, string jsonText)
        {
            if (string.IsNullOrWhiteSpace(jsonText)) return;

            JObject root;
            try
            {
                root = JObject.Parse(jsonText);
            }
            catch
            {
                return;
            }

            var echo = root["echo"]?.ToString();
            if (!string.IsNullOrEmpty(echo))
            {
                if (_pendingEchoes.TryRemove(echo, out var tcs))
                {
                    tcs.TrySetResult(root);
                }
                return;
            }

            var postType = root["post_type"]?.ToString();
            if (postType == "message" || postType == "message_sent")
            {
                var mapped = MapMessageObject(root, postType == "message_sent");
                if (mapped != null)
                {
                    MessageReceived?.Invoke(this, mapped);
                }
            }
            else if (postType == "notice")
            {
                HandleNotice(root);
            }
        }

        private static bool TryParseInt64Token(JToken token, out long value)
        {
            value = 0;
            if (token == null || token.Type == JTokenType.Null) return false;
            if (token.Type == JTokenType.Integer)
            {
                value = token.Value<long>();
                return true;
            }
            var raw = token.ToString();
            return !string.IsNullOrWhiteSpace(raw) &&
                   long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        private UnifiedMessage MapMessageObject(
            JObject obj,
            bool isMessageSentEvent,
            ConversationKey? fallbackConversation = null)
        {
            var msgType = obj["message_type"]?.ToString();
            var selfId = _selfUserId;
            if (TryParseInt64Token(obj["self_id"], out var parsedSelfId) && parsedSelfId > 0)
            {
                selfId = parsedSelfId;
                if (_selfUserId == 0) _selfUserId = parsedSelfId;
            }

            long senderId = 0;
            if (!TryParseInt64Token(obj["user_id"], out senderId))
            {
                TryParseInt64Token(obj["sender"]?["user_id"], out senderId);
            }

            var isGroup = !string.IsNullOrEmpty(msgType)
                ? string.Equals(msgType, "group", StringComparison.OrdinalIgnoreCase)
                : (fallbackConversation.HasValue && fallbackConversation.Value.Type == ConversationType.Group);

            string peerId;
            if (isGroup)
            {
                peerId = obj["group_id"]?.ToString();
                if (string.IsNullOrEmpty(peerId) && fallbackConversation.HasValue)
                {
                    peerId = fallbackConversation.Value.PeerId;
                }
            }
            else if (isMessageSentEvent && obj["target_id"] != null)
            {
                // Crucial fix for multi-device self-sent private messages: target_id is the peer.
                peerId = obj["target_id"].ToString();
            }
            else if (fallbackConversation.HasValue && fallbackConversation.Value.IsValid)
            {
                peerId = fallbackConversation.Value.PeerId;
            }
            else
            {
                peerId = senderId.ToString(CultureInfo.InvariantCulture);
            }

            if (string.IsNullOrEmpty(peerId)) return null;

            var senderObj = obj["sender"] as JObject;
            var senderName = senderObj?["card"]?.ToString();
            if (string.IsNullOrEmpty(senderName))
            {
                senderName = senderObj?["nickname"]?.ToString() ?? senderId.ToString(CultureInfo.InvariantCulture);
            }

            var senderTitle = senderObj?["title"]?.ToString();
            if (string.IsNullOrWhiteSpace(senderTitle) && isGroup)
            {
                var role = senderObj?["role"]?.ToString();
                if (string.Equals(role, "owner", StringComparison.OrdinalIgnoreCase)) senderTitle = "群主";
                else if (string.Equals(role, "admin", StringComparison.OrdinalIgnoreCase)) senderTitle = "管理員";
            }

            var segments = OneBot11SegmentCodec.Parse(obj["message"], obj["raw_message"]?.ToString());
            var msgId = obj["message_id"]?.ToString() ?? string.Empty;
            long seq = 0;
            if (!TryParseInt64Token(obj["message_seq"], out seq))
            {
                TryParseInt64Token(obj["real_seq"], out seq);
            }

            long unixTime = 0;
            TryParseInt64Token(obj["time"], out unixTime);
            var senderIdStr = senderId.ToString(CultureInfo.InvariantCulture);

            return new UnifiedMessage
            {
                MessageId = msgId,
                Sequence = seq,
                Conversation = new ConversationKey(isGroup ? ConversationType.Group : ConversationType.Private, peerId),
                SenderId = senderIdStr,
                SenderName = senderName,
                SenderTitle = senderTitle ?? string.Empty,
                SenderAvatarUrl = BuildAvatarUrl(ConversationType.Private, senderIdStr),
                IsFromSelf = isMessageSentEvent || (selfId > 0 && senderId == selfId),
                Timestamp = TimeUtilities.FromUnixSeconds(unixTime),
                Segments = segments,
                FallbackText = obj["raw_message"]?.ToString() ?? string.Empty
            };
        }

        private void HandleNotice(JObject obj)
        {
            var noticeType = obj["notice_type"]?.ToString();
            if (noticeType == "group_recall")
            {
                var groupId = obj["group_id"]?.ToString() ?? string.Empty;
                var msgId = obj["message_id"]?.ToString() ?? string.Empty;
                if (!string.IsNullOrEmpty(groupId) && !string.IsNullOrEmpty(msgId))
                {
                    MessageRecalled?.Invoke(this, new MessageRecalledNotice
                    {
                        Conversation = new ConversationKey(ConversationType.Group, groupId),
                        MessageId = msgId,
                        OperatorId = obj["operator_id"]?.ToString() ?? string.Empty
                    });
                }
            }
            else if (noticeType == "friend_recall")
            {
                var userId = obj["user_id"]?.ToString() ?? string.Empty;
                var msgId = obj["message_id"]?.ToString() ?? string.Empty;
                if (!string.IsNullOrEmpty(userId) && !string.IsNullOrEmpty(msgId))
                {
                    MessageRecalled?.Invoke(this, new MessageRecalledNotice
                    {
                        Conversation = new ConversationKey(ConversationType.Private, userId),
                        MessageId = msgId,
                        OperatorId = userId
                    });
                }
            }
        }

        private void OnRunnerStateChanged(object sender, ConnectionChangedNotice notice)
        {
            if (notice.State == ConnectionState.Disconnected || notice.State == ConnectionState.Reconnecting)
            {
                CancelAllPendingEchoes();
            }
            ConnectionStateChanged?.Invoke(this, notice);
        }

        private void CancelAllPendingEchoes()
        {
            foreach (var key in _pendingEchoes.Keys)
            {
                if (_pendingEchoes.TryRemove(key, out var tcs))
                {
                    tcs.TrySetCanceled();
                }
            }
        }

        private static bool IsOk(JObject resp)
        {
            var status = resp["status"]?.ToString();
            var retcode = resp["retcode"]?.Value<int?>() ?? -1;
            return string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase) && retcode == 0;
        }

        private static JToken ToInt64OrString(string value)
        {
            return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num)
                ? (JToken)new JValue(num)
                : new JValue(value);
        }

        private static long ParseInt64(string value)
        {
            return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num) ? num : 0;
        }

        private static string BuildAvatarUrl(ConversationType type, string id)
        {
            if (string.IsNullOrEmpty(id)) return string.Empty;
            return type == ConversationType.Group
                ? $"https://p.qlogo.cn/gh/{id}/{id}/100"
                : $"https://q1.qlogo.cn/g?b=qq&nk={id}&s=100";
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _runner.StateChanged -= OnRunnerStateChanged;
            _runner.TextMessageReceived -= OnTextMessageReceived;
            CancelAllPendingEchoes();
            _runner.Dispose();
        }
    }
}
