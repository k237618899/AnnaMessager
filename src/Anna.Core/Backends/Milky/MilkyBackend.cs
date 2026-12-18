using System;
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

namespace Anna.Core.Backends.Milky
{
    /// <summary>
    /// Milky protocol driver (HTTP POST /api/{action} + WebSocket /event) for LuckyLilliaBot / Lagrange.Milky.
    /// </summary>
    public sealed class MilkyBackend : IChatBackend
    {
        private readonly IHttpTransport _http;
        private readonly ReconnectingWebSocketRunner _runner;

        private ServerProfile _profile;
        private string _httpBaseUrl = string.Empty;
        private long _selfUserId;
        private bool _disposed;

        public MilkyBackend(IWebSocketTransportFactory wsFactory, IHttpTransport httpTransport)
        {
            _http = httpTransport ?? throw new ArgumentNullException(nameof(httpTransport));
            _runner = new ReconnectingWebSocketRunner(wsFactory);
            _runner.StateChanged += OnRunnerStateChanged;
            _runner.TextMessageReceived += OnEventMessageReceived;
        }

        public BackendProtocol Protocol => BackendProtocol.Milky;

        public BackendCapabilities Capabilities { get; } = new BackendCapabilities
        {
            SupportsRecentContacts = false,
            SupportsRemoteHistory = true,
            SupportsMarkAsRead = true,
            SupportsRecallMessage = true,
            SupportsSelfSentSync = true,
            SupportsForwardedMessages = true,
            SupportsFileResolution = true,
            SupportsCustomStickers = false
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

            _httpBaseUrl = NormalizeHttpBase(profile.ServerUrl);
            try
            {
                var resolvedHttp = await RedirectResolver.ResolveHttpUriAsync(new Uri(_httpBaseUrl), cancellationToken).ConfigureAwait(false);
                if (resolvedHttp != null)
                {
                    _httpBaseUrl = resolvedHttp.ToString().TrimEnd('/');
                }
            }
            catch
            {
            }
            var wsUri = ResolveEventWebSocketUri(profile, _httpBaseUrl);
            var headers = BuildAuthHeaders();

            await _runner.StartAsync(
                wsUri,
                headers,
                profile.AutoReconnect,
                profile.HeartbeatTimeoutSeconds,
                cancellationToken).ConfigureAwait(false);
        }

        public async Task DisconnectAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            await _runner.StopAsync().ConfigureAwait(false);
        }

        public async Task<SelfProfile> GetSelfProfileAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            var data = await CallApiAsync("get_login_info", new JObject(), cancellationToken).ConfigureAwait(false);
            var uin = data?["uin"]?.ToString() ?? string.Empty;
            var nickname = data?["nickname"]?.ToString() ?? uin;

            if (long.TryParse(uin, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
            {
                _selfUserId = parsedId;
            }

            var profile = new SelfProfile
            {
                UserId = uin,
                Nickname = nickname,
                AvatarUrl = !string.IsNullOrEmpty(uin) ? $"https://q1.qlogo.cn/g?b=qq&nk={uin}&s=640" : string.Empty
            };

            if (parsedId > 0)
            {
                try
                {
                    var detail = await CallApiAsync("get_user_profile", new JObject { ["user_id"] = parsedId }, cancellationToken).ConfigureAwait(false);
                    if (detail != null)
                    {
                        var detailedNick = detail["nickname"]?.ToString() ?? detail["nick"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(detailedNick))
                        {
                            profile.Nickname = detailedNick;
                        }

                        var bio = detail["bio"]?.ToString()
                            ?? detail["signature"]?.ToString()
                            ?? detail["long_nick"]?.ToString()
                            ?? detail["sign"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(bio))
                        {
                            profile.Signature = bio.Trim();
                        }

                        var qid = detail["qid"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(qid))
                        {
                            profile.Qid = qid.Trim();
                        }

                        var lvl = detail["level"]?.Value<int?>();
                        if (lvl.HasValue && lvl.Value > 0)
                        {
                            profile.Level = lvl.Value;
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

        public Task<IList<ConversationSummary>> GetRecentConversationsAsync(int limit = 50, CancellationToken cancellationToken = default(CancellationToken))
        {
            // Milky specification relies on local conversation cache + live incoming messages.
            IList<ConversationSummary> empty = new List<ConversationSummary>();
            return Task.FromResult(empty);
        }

        public async Task<IList<ContactInfo>> GetFriendsAsync(bool forceRefresh = false, CancellationToken cancellationToken = default(CancellationToken))
        {
            var data = await CallApiAsync("get_friend_list", new JObject { ["no_cache"] = forceRefresh }, cancellationToken).ConfigureAwait(false);
            var result = new List<ContactInfo>();
            if (!(data?["friends"] is JArray friends)) return result;

            foreach (var item in friends)
            {
                if (!(item is JObject f)) continue;
                var uid = f["user_id"]?.ToString() ?? string.Empty;
                if (string.IsNullOrEmpty(uid)) continue;

                var category = f["category"]?["category_name"]?.ToString() ?? "Friends";
                var catOrder = f["category"]?["category_id"]?.Value<int?>() ?? int.MaxValue;
                result.Add(new ContactInfo
                {
                    UserId = uid,
                    Nickname = f["nickname"]?.ToString() ?? uid,
                    Remark = f["remark"]?.ToString() ?? string.Empty,
                    CategoryName = category,
                    CategoryOrder = catOrder,
                    AvatarUrl = BuildAvatarUrl(ConversationType.Private, uid)
                });
            }
            return result;
        }

        public async Task<IList<GroupInfo>> GetGroupsAsync(bool forceRefresh = false, CancellationToken cancellationToken = default(CancellationToken))
        {
            var data = await CallApiAsync("get_group_list", new JObject { ["no_cache"] = forceRefresh }, cancellationToken).ConfigureAwait(false);
            var result = new List<GroupInfo>();
            if (!(data?["groups"] is JArray groups)) return result;

            foreach (var item in groups)
            {
                if (!(item is JObject g)) continue;
                var gid = g["group_id"]?.ToString() ?? string.Empty;
                if (string.IsNullOrEmpty(gid)) continue;

                result.Add(new GroupInfo
                {
                    GroupId = gid,
                    Name = g["group_name"]?.ToString() ?? gid,
                    MemberCount = g["member_count"]?.Value<int?>() ?? 0,
                    MaxMemberCount = g["max_member_count"]?.Value<int?>() ?? 0,
                    AvatarUrl = BuildAvatarUrl(ConversationType.Group, gid)
                });
            }
            return result;
        }

        public async Task<IList<GroupMemberInfo>> GetGroupMembersAsync(string groupId, bool forceRefresh = false, CancellationToken cancellationToken = default(CancellationToken))
        {
            var data = await CallApiAsync(
                "get_group_member_list",
                new JObject
                {
                    ["group_id"] = ParseInt64(groupId),
                    ["no_cache"] = forceRefresh
                },
                cancellationToken).ConfigureAwait(false);

            var result = new List<GroupMemberInfo>();
            if (!(data?["members"] is JArray members)) return result;

            foreach (var item in members)
            {
                if (!(item is JObject m)) continue;
                var uid = m["user_id"]?.ToString() ?? string.Empty;
                result.Add(new GroupMemberInfo
                {
                    GroupId = groupId,
                    UserId = uid,
                    Nickname = m["nickname"]?.ToString() ?? uid,
                    Card = m["card"]?.ToString() ?? string.Empty,
                    Role = m["role"]?.ToString() ?? "member",
                    AvatarUrl = BuildAvatarUrl(ConversationType.Private, uid)
                });
            }
            return result;
        }

        public async Task<HistoryPage> GetHistoryAsync(
            ConversationKey conversation,
            string cursor = null,
            int count = 20,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var clampedLimit = Math.Max(1, Math.Min(30, count));
            var parameters = new JObject
            {
                ["message_scene"] = ToMessageScene(conversation.Type),
                ["peer_id"] = ParseInt64(conversation.PeerId),
                ["limit"] = clampedLimit
            };

            if (!string.IsNullOrEmpty(cursor) && long.TryParse(cursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var startSeq))
            {
                parameters["start_message_seq"] = startSeq;
            }

            var data = await CallApiAsync("get_history_messages", parameters, cancellationToken).ConfigureAwait(false);
            var page = new HistoryPage();
            if (!(data?["messages"] is JArray messages)) return page;

            foreach (var token in messages)
            {
                if (!(token is JObject msgObj)) continue;
                var mapped = MapIncomingMessage(msgObj, _selfUserId);
                if (mapped != null)
                {
                    page.Messages.Add(mapped);
                }
            }

            var nextSeq = data?["next_message_seq"]?.Value<long?>();
            if (nextSeq.HasValue && nextSeq.Value > 0)
            {
                page.NextCursor = nextSeq.Value.ToString(CultureInfo.InvariantCulture);
                page.HasMore = true;
            }

            return page;
        }

        public async Task<UnifiedMessage> GetMessageAsync(
            ConversationKey conversation,
            string messageId,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (!conversation.IsValid || string.IsNullOrEmpty(messageId)) return null;
            try
            {
                var data = await CallApiAsync("get_message", new JObject
                {
                    ["message_scene"] = ToMessageScene(conversation.Type),
                    ["peer_id"] = ParseInt64(conversation.PeerId),
                    ["message_seq"] = ParseInt64(messageId)
                }, cancellationToken).ConfigureAwait(false);
                var msgObj = data?["message"] as JObject ?? data;
                return msgObj != null ? MapIncomingMessage(msgObj, _selfUserId) : null;
            }
            catch
            {
                return null;
            }
        }

        public async Task<SendMessageResult> SendMessageAsync(
            ConversationKey conversation,
            IList<UnifiedSegment> segments,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var isGroup = conversation.Type == ConversationType.Group;
            var action = isGroup ? "send_group_message" : "send_private_message";
            var payload = new JObject
            {
                [isGroup ? "group_id" : "user_id"] = ParseInt64(conversation.PeerId),
                ["message"] = MilkySegmentCodec.SerializeOutgoing(segments)
            };

            try
            {
                var data = await CallApiAsync(action, payload, cancellationToken).ConfigureAwait(false);
                var seq = data?["message_seq"]?.Value<long?>() ?? 0;
                var time = TimeUtilities.FromUnixSeconds(data?["time"]?.Value<long?>() ?? 0);

                return new SendMessageResult
                {
                    Success = true,
                    MessageId = seq.ToString(CultureInfo.InvariantCulture),
                    Sequence = seq,
                    Timestamp = time
                };
            }
            catch (Exception ex)
            {
                return new SendMessageResult
                {
                    Success = false,
                    ErrorMessage = ex.Message
                };
            }
        }

        public async Task<bool> RecallMessageAsync(
            ConversationKey conversation,
            string messageId,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var isGroup = conversation.Type == ConversationType.Group;
            var action = isGroup ? "recall_group_message" : "recall_private_message";
            var payload = new JObject
            {
                [isGroup ? "group_id" : "user_id"] = ParseInt64(conversation.PeerId),
                ["message_seq"] = ParseInt64(messageId)
            };

            try
            {
                await CallApiAsync(action, payload, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> MarkAsReadAsync(
            ConversationKey conversation,
            string upToMessageId = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var payload = new JObject
            {
                ["message_scene"] = ToMessageScene(conversation.Type),
                ["peer_id"] = ParseInt64(conversation.PeerId),
                ["message_seq"] = ParseInt64(upToMessageId ?? "0")
            };

            try
            {
                await CallApiAsync("mark_message_as_read", payload, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public async Task<string> ResolveMediaUrlAsync(string resourceId, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(resourceId)) return null;
            try
            {
                var data = await CallApiAsync("get_resource_temp_url", new JObject { ["resource_id"] = resourceId }, cancellationToken).ConfigureAwait(false);
                return data?["url"]?.ToString();
            }
            catch
            {
                return null;
            }
        }

        public async Task<string> ResolveFileUrlAsync(
            ConversationKey conversation,
            FileSegment file,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (file == null) return null;
            if (!string.IsNullOrEmpty(file.Url)) return file.Url;
            if (string.IsNullOrEmpty(file.FileId)) return null;

            try
            {
                var isGroup = conversation.Type == ConversationType.Group;
                var action = isGroup ? "get_group_file_download_url" : "get_private_file_download_url";
                var payload = new JObject
                {
                    [isGroup ? "group_id" : "user_id"] = ParseInt64(conversation.PeerId),
                    ["file_id"] = file.FileId
                };
                var data = await CallApiAsync(action, payload, cancellationToken).ConfigureAwait(false);
                var url = data?["download_url"]?.ToString() ?? data?["url"]?.ToString();
                if (!string.IsNullOrEmpty(url)) return url;
            }
            catch
            {
            }

            return await ResolveMediaUrlAsync(file.FileId, cancellationToken).ConfigureAwait(false);
        }

        public async Task<SendMessageResult> UploadFileAsync(
            ConversationKey conversation,
            string fileName,
            string base64Data,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var isGroup = conversation.Type == ConversationType.Group;
            var action = isGroup ? "upload_group_file" : "upload_private_file";
            var payload = new JObject
            {
                [isGroup ? "group_id" : "user_id"] = ParseInt64(conversation.PeerId),
                ["file_uri"] = $"base64://{base64Data}",
                ["file_name"] = fileName
            };
            try
            {
                var data = await CallApiAsync(action, payload, cancellationToken).ConfigureAwait(false);
                return new SendMessageResult
                {
                    Success = true,
                    MessageId = data?["file_id"]?.ToString() ?? $"file_{Guid.NewGuid():N}",
                    Timestamp = DateTimeOffset.UtcNow
                };
            }
            catch (Exception ex)
            {
                return new SendMessageResult { Success = false, ErrorMessage = ex.Message };
            }
        }

        public Task<IList<string>> GetCustomStickersAsync(int count = 48, CancellationToken cancellationToken = default(CancellationToken))
        {
            IList<string> empty = new List<string>();
            return Task.FromResult(empty);
        }

        public async Task<IList<UnifiedMessage>> GetForwardMessagesAsync(string forwardId, CancellationToken cancellationToken = default(CancellationToken))
        {
            var list = new List<UnifiedMessage>();
            if (string.IsNullOrEmpty(forwardId)) return list;
            try
            {
                var data = await CallApiAsync("get_forwarded_messages", new JObject { ["forward_id"] = forwardId }, cancellationToken).ConfigureAwait(false);
                if (data?["messages"] is JArray msgs)
                {
                    foreach (var token in msgs)
                    {
                        if (!(token is JObject m)) continue;
                        var senderId = m["sender_id"]?.ToString() ?? string.Empty;
                        var senderName = m["sender_name"]?.ToString() ?? senderId;
                        var segs = MilkySegmentCodec.ParseIncoming(m["segments"] as JArray);
                        list.Add(new UnifiedMessage
                        {
                            MessageId = m["message_seq"]?.ToString() ?? Guid.NewGuid().ToString("N"),
                            SenderId = senderId,
                            SenderName = senderName,
                            SenderAvatarUrl = BuildAvatarUrl(ConversationType.Private, senderId),
                            Timestamp = TimeUtilities.FromUnixSeconds(m["time"]?.Value<long?>() ?? 0),
                            Segments = segs,
                            FallbackText = SegmentPreviewFormatter.BuildPreviewText(segs)
                        });
                    }
                }
            }
            catch
            {
            }
            return list;
        }

        private async Task<JObject> CallApiAsync(string action, JObject parameters, CancellationToken cancellationToken)
        {
            var uri = new Uri($"{_httpBaseUrl}/api/{action}");
            var timeoutSeconds = _profile?.RequestTimeoutSeconds ?? 30;
            using (var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token))
            {
                var resp = await _http.PostJsonAsync(
                    uri,
                    parameters.ToString(Formatting.None),
                    BuildAuthHeaders(),
                    linked.Token).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(resp.Body))
                {
                    throw new InvalidOperationException($"Milky API '{action}' returned empty body (HTTP {resp.StatusCode}).");
                }

                var root = JObject.Parse(resp.Body);
                var status = root["status"]?.ToString();
                var retcode = root["retcode"]?.Value<int?>() ?? -1;
                if (!string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase) || retcode != 0)
                {
                    var errMsg = root["message"]?.ToString() ?? $"retcode={retcode}";
                    throw new InvalidOperationException($"Milky API '{action}' failed: {errMsg}");
                }

                return root["data"] as JObject;
            }
        }

        private void OnEventMessageReceived(object sender, string jsonText)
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

            var selfId = root["self_id"]?.Value<long?>() ?? _selfUserId;
            if (selfId > 0 && _selfUserId == 0) _selfUserId = selfId;

            var eventType = root["event_type"]?.ToString();
            var data = root["data"] as JObject;
            if (data == null) return;

            if (eventType == "message_receive")
            {
                var mapped = MapIncomingMessage(data, selfId);
                if (mapped != null)
                {
                    MessageReceived?.Invoke(this, mapped);
                }
            }
            else if (eventType == "message_recall")
            {
                var scene = FromMessageScene(data["message_scene"]?.ToString());
                var peerId = data["peer_id"]?.ToString() ?? string.Empty;
                var msgSeq = data["message_seq"]?.ToString() ?? string.Empty;
                if (!string.IsNullOrEmpty(peerId) && !string.IsNullOrEmpty(msgSeq))
                {
                    MessageRecalled?.Invoke(this, new MessageRecalledNotice
                    {
                        Conversation = new ConversationKey(scene, peerId),
                        MessageId = msgSeq,
                        OperatorId = data["operator_id"]?.ToString() ?? string.Empty
                    });
                }
            }
        }

        private static UnifiedMessage MapIncomingMessage(JObject data, long selfId)
        {
            var scene = FromMessageScene(data["message_scene"]?.ToString());
            var peerId = data["peer_id"]?.ToString() ?? string.Empty;
            if (string.IsNullOrEmpty(peerId)) return null;

            var senderId = data["sender_id"]?.Value<long?>() ?? 0;
            var senderIdStr = senderId.ToString(CultureInfo.InvariantCulture);
            var msgSeq = data["message_seq"]?.Value<long?>() ?? 0;
            var msgSeqStr = msgSeq.ToString(CultureInfo.InvariantCulture);

            var senderName = data["group_member"]?["card"]?.ToString();
            if (string.IsNullOrEmpty(senderName))
            {
                senderName = data["group_member"]?["nickname"]?.ToString()
                    ?? data["friend"]?["remark"]?.ToString()
                    ?? data["friend"]?["nickname"]?.ToString()
                    ?? senderIdStr;
            }

            var senderTitle = data["group_member"]?["title"]?.ToString();
            if (string.IsNullOrWhiteSpace(senderTitle) && scene == ConversationType.Group)
            {
                var role = data["group_member"]?["role"]?.ToString();
                if (string.Equals(role, "owner", StringComparison.OrdinalIgnoreCase)) senderTitle = "群主";
                else if (string.Equals(role, "admin", StringComparison.OrdinalIgnoreCase)) senderTitle = "管理員";
            }

            var segments = MilkySegmentCodec.ParseIncoming(data["segments"] as JArray);

            return new UnifiedMessage
            {
                MessageId = msgSeqStr,
                Sequence = msgSeq,
                Conversation = new ConversationKey(scene, peerId),
                SenderId = senderIdStr,
                SenderName = senderName,
                SenderTitle = senderTitle ?? string.Empty,
                SenderAvatarUrl = BuildAvatarUrl(ConversationType.Private, senderIdStr),
                IsFromSelf = selfId > 0 && senderId == selfId,
                Timestamp = TimeUtilities.FromUnixSeconds(data["time"]?.Value<long?>() ?? 0),
                Segments = segments,
                FallbackText = SegmentPreviewFormatter.BuildPreviewText(segments)
            };
        }

        private Dictionary<string, string> BuildAuthHeaders()
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(_profile?.AccessToken))
            {
                headers["Authorization"] = $"Bearer {_profile.AccessToken}";
            }
            return headers;
        }

        private static string NormalizeHttpBase(string rawUrl)
        {
            var trimmed = rawUrl.Trim().TrimEnd('/');
            if (trimmed.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
            {
                return "http://" + trimmed.Substring(5);
            }
            if (trimmed.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            {
                return "https://" + trimmed.Substring(6);
            }
            return trimmed;
        }

        private static Uri ResolveEventWebSocketUri(ServerProfile profile, string httpBase)
        {
            if (!string.IsNullOrWhiteSpace(profile.EventWebSocketUrl))
            {
                return new Uri(profile.EventWebSocketUrl.Trim());
            }

            string wsBase;
            if (httpBase.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                wsBase = "wss://" + httpBase.Substring(8);
            }
            else if (httpBase.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                wsBase = "ws://" + httpBase.Substring(7);
            }
            else
            {
                wsBase = "ws://" + httpBase;
            }

            return new Uri($"{wsBase.TrimEnd('/')}/event");
        }

        private static string ToMessageScene(ConversationType type)
        {
            switch (type)
            {
                case ConversationType.Group: return "group";
                case ConversationType.Temp: return "temp";
                default: return "friend";
            }
        }

        private static ConversationType FromMessageScene(string scene)
        {
            if (string.Equals(scene, "group", StringComparison.OrdinalIgnoreCase)) return ConversationType.Group;
            if (string.Equals(scene, "temp", StringComparison.OrdinalIgnoreCase)) return ConversationType.Temp;
            return ConversationType.Private;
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

        private void OnRunnerStateChanged(object sender, ConnectionChangedNotice notice)
        {
            ConnectionStateChanged?.Invoke(this, notice);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _runner.StateChanged -= OnRunnerStateChanged;
            _runner.TextMessageReceived -= OnEventMessageReceived;
            _runner.Dispose();
        }
    }
}
