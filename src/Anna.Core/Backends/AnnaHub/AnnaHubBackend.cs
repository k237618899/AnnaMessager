using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Anna.Core.Abstractions;
using Anna.Core.Domain;
using Anna.Core.Transport;
using AnnaHub.Contracts;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Anna.Core.Backends.AnnaHub
{
    /// <summary>
    /// AnnaHub multi-IM gateway backend driver over WebSocket RPC + HTTP media proxy.
    /// </summary>
    public sealed class AnnaHubBackend : IChatBackend
    {
        private readonly ReconnectingWebSocketRunner _runner;
        private readonly ConcurrentDictionary<string, TaskCompletionSource<HubResponse>> _pendingRpcs =
            new ConcurrentDictionary<string, TaskCompletionSource<HubResponse>>(StringComparer.Ordinal);
        private readonly List<HubPlatformInfo> _activePlatforms = new List<HubPlatformInfo>();
        private readonly object _platformsLock = new object();

        private ServerProfile _profile;
        private Uri _resolvedHttpOrigin;
        private bool _disposed;

        public AnnaHubBackend(IWebSocketTransportFactory wsFactory)
        {
            _runner = new ReconnectingWebSocketRunner(wsFactory);
            _runner.StateChanged += OnRunnerStateChanged;
            _runner.TextMessageReceived += OnTextMessageReceived;
        }

        public BackendProtocol Protocol => BackendProtocol.AnnaHub;

        public BackendCapabilities Capabilities { get; } = new BackendCapabilities
        {
            SupportsRecentContacts = true,
            SupportsRemoteHistory = true,
            SupportsMarkAsRead = true,
            SupportsRecallMessage = true,
            SupportsSelfSentSync = true,
            SupportsForwardedMessages = true,
            SupportsFileResolution = true,
            SupportsCustomStickers = true
        };

        public ConnectionState ConnectionState => _runner.State;
        public SelfProfile CurrentUser { get; private set; }
        public string MediaProxyBaseUrl => _resolvedHttpOrigin != null
            ? $"{_resolvedHttpOrigin.AbsoluteUri.TrimEnd('/')}/media/proxy"
            : string.Empty;

        public IReadOnlyList<HubPlatformInfo> ActivePlatforms
        {
            get
            {
                lock (_platformsLock)
                {
                    return _activePlatforms.ToArray();
                }
            }
        }

        public event EventHandler PlatformsChanged;
        public event EventHandler<ConnectionChangedNotice> ConnectionStateChanged;
        public event EventHandler<UnifiedMessage> MessageReceived;
        public event EventHandler<MessageRecalledNotice> MessageRecalled;

        public async Task ConnectAsync(ServerProfile profile, CancellationToken cancellationToken = default(CancellationToken))
        {
            _profile = profile ?? throw new ArgumentNullException(nameof(profile));
            if (string.IsNullOrWhiteSpace(profile.ServerUrl))
            {
                throw new ArgumentException("ServerUrl is required.", nameof(profile));
            }

            var rawUri = new Uri(profile.ServerUrl);
            var resolvedWsUri = await RedirectResolver.ResolveWebSocketUriAsync(rawUri, cancellationToken).ConfigureAwait(false)
                ?? RedirectResolver.ToWebSocketScheme(rawUri, rawUri.Scheme);

            var httpUri = RedirectResolver.ToHttpScheme(resolvedWsUri);
            _resolvedHttpOrigin = new Uri($"{httpUri.Scheme}://{httpUri.Authority}");

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(profile.AccessToken))
            {
                headers["Authorization"] = $"Bearer {profile.AccessToken}";
            }

            await _runner.StartAsync(
                resolvedWsUri,
                headers,
                profile.AutoReconnect,
                profile.HeartbeatTimeoutSeconds,
                cancellationToken).ConfigureAwait(false);
        }

        public async Task DisconnectAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            CancelAllPendingRpcs();
            await _runner.StopAsync().ConfigureAwait(false);
        }

        public string ResolveMediaUri(string relativeOrAbsolutePath, bool lowBandwidth = false)
        {
            if (string.IsNullOrWhiteSpace(relativeOrAbsolutePath))
            {
                return string.Empty;
            }

            var origin = GetHubMediaOrigin();
            Uri targetUri;
            if (Uri.TryCreate(relativeOrAbsolutePath, UriKind.Absolute, out var absUri) &&
                (string.Equals(absUri.Scheme, "http", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(absUri.Scheme, "https", StringComparison.OrdinalIgnoreCase)))
            {
                // Never attach the Hub user token to a third-party host. If the Hub origin is not
                // known yet, leave absolute URLs untouched rather than guessing where they belong.
                if (origin == null ||
                    !string.Equals(absUri.Authority, origin.Authority, StringComparison.OrdinalIgnoreCase))
                {
                    return lowBandwidth
                        ? HubMediaUrlBuilder.AppendQuery(absUri.AbsoluteUri, "thumb=1&w=256")
                        : absUri.AbsoluteUri;
                }
                targetUri = absUri;
            }
            else
            {
                if (origin == null)
                {
                    return relativeOrAbsolutePath;
                }

                // Only map AnnaHub server media routes (/media/...) onto the Hub origin;
                // never turn bare QQ/platform filenames (e.g., ABC.jpg) into HTTP 404 URLs.
                if (!relativeOrAbsolutePath.StartsWith("/media/", StringComparison.OrdinalIgnoreCase) &&
                    !relativeOrAbsolutePath.StartsWith("media/", StringComparison.OrdinalIgnoreCase))
                {
                    return string.Empty;
                }

                targetUri = new Uri(origin, relativeOrAbsolutePath.StartsWith("/", StringComparison.Ordinal)
                    ? relativeOrAbsolutePath
                    : "/" + relativeOrAbsolutePath);
            }

            // The Hub user session travels as access_token; the per-file HMAC "token" already in
            // the URL (if any) must be preserved exactly as issued by the server/adapter.
            var url = targetUri.AbsoluteUri;
            if (origin != null && _profile != null && !string.IsNullOrWhiteSpace(_profile.AccessToken))
            {
                url = HubMediaUrlBuilder.EnsureAccessToken(url, origin.AbsoluteUri, _profile.AccessToken);
            }

            if (lowBandwidth)
            {
                url = HubMediaUrlBuilder.AppendQuery(url, "thumb=1&w=256");
            }

            return url;
        }

        /// <summary>
        /// Adds the Hub user token to a same-origin Hub media URL no matter where the URL came
        /// from (server mapping, media cache or persisted message). Third-party hosts and
        /// non-media routes are returned unchanged.
        /// </summary>
        public string EnsureMediaUrlAuth(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return url;
            var origin = GetHubMediaOrigin();
            if (origin == null || _profile == null || string.IsNullOrWhiteSpace(_profile.AccessToken))
            {
                return url;
            }
            return HubMediaUrlBuilder.EnsureAccessToken(url, origin.AbsoluteUri, _profile.AccessToken);
        }

        private Uri GetHubMediaOrigin()
        {
            if (_resolvedHttpOrigin != null) return _resolvedHttpOrigin;
            if (_profile != null && !string.IsNullOrWhiteSpace(_profile.ServerUrl) &&
                Uri.TryCreate(_profile.ServerUrl, UriKind.Absolute, out var rawUri))
            {
                try
                {
                    var httpBase = RedirectResolver.ToHttpScheme(rawUri);
                    return new Uri($"{httpBase.Scheme}://{httpBase.Authority}");
                }
                catch (UriFormatException)
                {
                    return null;
                }
            }
            return null;
        }

        private string NormalizeResolvedMediaUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return string.Empty;
            if (url.StartsWith("/media/", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("media/", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return ResolveMediaUri(url, false);
            }
            // Non-media relative values (e.g. an opaque token) are not Hub media routes.
            return url;
        }

        public async Task<SelfProfile> GetSelfProfileAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            var resp = await InvokeAsync("hub.platforms", null, null, cancellationToken).ConfigureAwait(false);
            var platforms = resp.Data?.ToObject<List<HubPlatformInfo>>() ?? new List<HubPlatformInfo>();
            UpdatePlatforms(platforms);

            HubPlatformInfo primary = null;
            foreach (var p in platforms)
            {
                if (p != null && p.Connected)
                {
                    primary = p;
                    break;
                }
            }
            if (primary == null && platforms.Count > 0)
            {
                primary = platforms[0];
            }

            var selfId = primary?.SelfId ?? "annahub";
            var selfAvatar = string.Empty;
            if (primary != null &&
                string.Equals(primary.Platform, "qq", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(primary.SelfId))
            {
                var rawUid = ExtractNumericSuffix(primary.SelfId);
                if (!string.IsNullOrEmpty(rawUid))
                {
                    selfAvatar = $"https://q1.qlogo.cn/g?b=qq&nk={rawUid}&s=640";
                }
            }

            var profile = new SelfProfile
            {
                UserId = selfId,
                Nickname = primary?.SelfName ?? primary?.DisplayName ?? "AnnaHub",
                AvatarUrl = selfAvatar
            };
            CurrentUser = profile;
            return profile;
        }

        public Task<IList<ConversationSummary>> GetRecentConversationsAsync(int limit = 50, CancellationToken cancellationToken = default(CancellationToken))
        {
            return GetRecentConversationsByPlatformAsync(HubPlatforms.All, null, limit, cancellationToken);
        }

        public async Task<IList<ConversationSummary>> GetRecentConversationsByPlatformAsync(
            string platform,
            string cursor,
            int limit,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var parameters = new JObject
            {
                ["limit"] = limit
            };
            if (!string.IsNullOrEmpty(cursor))
            {
                parameters["cursor"] = cursor;
            }

            var resp = await InvokeAsync("chat.list", string.IsNullOrEmpty(platform) ? HubPlatforms.All : platform, parameters, cancellationToken)
                .ConfigureAwait(false);

            var list = new List<ConversationSummary>();
            if (resp.Data == null) return list;

            List<HubChatDto> items = null;
            if (resp.Data.Type == JTokenType.Array)
            {
                items = resp.Data.ToObject<List<HubChatDto>>();
            }
            else if (resp.Data["items"] != null)
            {
                var page = resp.Data.ToObject<HubPageResult<HubChatDto>>();
                items = page?.Items;
            }

            if (items == null) return list;

            foreach (var dto in items)
            {
                if (dto == null) continue;
                var convType = ParseConversationType(dto.ChatType);
                list.Add(new ConversationSummary
                {
                    Key = new ConversationKey(convType, dto.ChatId ?? string.Empty),
                    Title = dto.Title ?? dto.ChatId ?? string.Empty,
                    AvatarUrl = ResolveMediaUri(dto.AvatarUrl, true),
                    LastMessageId = dto.LastMessageId ?? string.Empty,
                    LastMessagePreview = dto.LastMessagePreview ?? string.Empty,
                    LastMessageTime = dto.LastMessageTime > 0
                        ? DateTimeOffset.FromUnixTimeMilliseconds(dto.LastMessageTime)
                        : DateTimeOffset.MinValue,
                    UnreadCount = dto.UnreadCount,
                    IsPinned = dto.IsPinned,
                    IsMuted = dto.IsMuted,
                    PlatformCode = dto.Platform ?? string.Empty
                });
            }

            return list;
        }

        public async Task<IList<ContactInfo>> GetFriendsAsync(bool forceRefresh = false, CancellationToken cancellationToken = default(CancellationToken))
        {
            var parameters = new JObject { ["force_refresh"] = forceRefresh };
            var resp = await InvokeAsync("contact.list", HubPlatforms.All, parameters, cancellationToken).ConfigureAwait(false);
            var dtos = resp.Data?.ToObject<List<HubContactDto>>() ?? new List<HubContactDto>();
            var result = new List<ContactInfo>(dtos.Count);
            foreach (var dto in dtos)
            {
                if (dto == null) continue;
                result.Add(new ContactInfo
                {
                    UserId = dto.UserId ?? string.Empty,
                    Nickname = dto.DisplayName ?? string.Empty,
                    Remark = dto.Remark ?? string.Empty,
                    CategoryName = !string.IsNullOrWhiteSpace(dto.CategoryName)
                        ? dto.CategoryName
                        : (string.IsNullOrEmpty(dto.Platform) ? "Default" : dto.Platform.ToUpperInvariant()),
                    CategoryOrder = dto.CategoryOrder,
                    AvatarUrl = ResolveMediaUri(dto.AvatarUrl, true)
                });
            }
            return result;
        }

        public async Task<IList<GroupInfo>> GetGroupsAsync(bool forceRefresh = false, CancellationToken cancellationToken = default(CancellationToken))
        {
            var parameters = new JObject { ["force_refresh"] = forceRefresh };
            var resp = await InvokeAsync("group.list", HubPlatforms.All, parameters, cancellationToken).ConfigureAwait(false);
            var dtos = resp.Data?.ToObject<List<HubGroupDto>>() ?? new List<HubGroupDto>();
            var result = new List<GroupInfo>(dtos.Count);
            foreach (var dto in dtos)
            {
                if (dto == null) continue;
                result.Add(new GroupInfo
                {
                    GroupId = dto.GroupId ?? string.Empty,
                    Name = dto.Name ?? string.Empty,
                    MemberCount = dto.MemberCount,
                    AvatarUrl = ResolveMediaUri(dto.AvatarUrl, true)
                });
            }
            return result;
        }

        public Task<IList<GroupMemberInfo>> GetGroupMembersAsync(string groupId, bool forceRefresh = false, CancellationToken cancellationToken = default(CancellationToken))
        {
            return Task.FromResult<IList<GroupMemberInfo>>(new List<GroupMemberInfo>());
        }

        public async Task<HistoryPage> GetHistoryAsync(
            ConversationKey conversation,
            string cursor = null,
            int count = 20,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var parameters = new JObject
            {
                ["chat_id"] = conversation.PeerId,
                ["limit"] = count
            };
            if (!string.IsNullOrEmpty(cursor))
            {
                parameters["cursor"] = cursor;
            }

            var resp = await InvokeAsync("message.history", null, parameters, cancellationToken).ConfigureAwait(false);
            var page = new HistoryPage();
            if (resp.Data == null) return page;

            var dtoPage = resp.Data.ToObject<HubPageResult<HubMessageDto>>();
            if (dtoPage == null) return page;

            page.NextCursor = dtoPage.NextCursor;
            page.HasMore = dtoPage.HasMore;
            page.Retryable = dtoPage.Retryable ?? false;
            page.Complete = dtoPage.Complete ?? !page.Retryable;
            page.Error = dtoPage.Error;
            if (dtoPage.Items != null)
            {
                foreach (var msgDto in dtoPage.Items)
                {
                    if (msgDto == null) continue;
                    page.Messages.Add(MapMessage(msgDto, conversation));
                }
            }

            return page;
        }

        public async Task<UnifiedMessage> GetMessageAsync(ConversationKey conversation, string messageId, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(messageId)) return null;
            try
            {
                var parameters = new JObject
                {
                    ["chat_id"] = conversation.PeerId ?? string.Empty,
                    ["message_id"] = messageId
                };
                var resp = await InvokeAsync("message.get", null, parameters, cancellationToken).ConfigureAwait(false);
                var dto = resp.Data?.ToObject<HubMessageDto>();
                return dto != null ? MapMessage(dto, conversation) : null;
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
            var clientMsgId = Guid.NewGuid().ToString("N");
            string replyToMessageId = null;
            if (segments != null)
            {
                foreach (var s in segments)
                {
                    if (s is ReplySegment r && !string.IsNullOrEmpty(r.TargetMessageId))
                    {
                        replyToMessageId = r.TargetMessageId;
                        break;
                    }
                }
            }

            var hubSegments = AnnaHubSegmentMapper.ToHubSegments(segments);
            var parameters = new JObject
            {
                ["chat_id"] = conversation.PeerId,
                ["client_msg_id"] = clientMsgId,
                ["segments"] = JArray.FromObject(hubSegments)
            };
            if (!string.IsNullOrEmpty(replyToMessageId))
            {
                parameters["reply_to_message_id"] = replyToMessageId;
            }

            var resp = await InvokeAsync("message.send", null, parameters, cancellationToken).ConfigureAwait(false);
            var messageId = resp.Data?["message_id"]?.ToString();
            var ts = resp.Data?["timestamp"]?.Value<long?>();
            IList<UnifiedSegment> returnedSegments = null;
            if (resp.Data?["segments"] != null)
            {
                var dtoSegs = resp.Data["segments"].ToObject<List<HubSegmentDto>>();
                if (dtoSegs != null && dtoSegs.Count > 0)
                {
                    returnedSegments = AnnaHubSegmentMapper.ToUnifiedSegments(dtoSegs, url => ResolveMediaUri(url, false));
                }
            }

            return new SendMessageResult
            {
                Success = true,
                MessageId = !string.IsNullOrEmpty(messageId) ? messageId : clientMsgId,
                Timestamp = ts.HasValue && ts.Value > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(ts.Value)
                    : DateTimeOffset.UtcNow,
                Segments = returnedSegments
            };
        }

        public async Task<bool> RecallMessageAsync(
            ConversationKey conversation,
            string messageId,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var parameters = new JObject
            {
                ["chat_id"] = conversation.PeerId,
                ["message_id"] = messageId
            };
            var resp = await InvokeAsync("message.recall", null, parameters, cancellationToken).ConfigureAwait(false);
            return resp.Ok;
        }

        public async Task<bool> MarkAsReadAsync(
            ConversationKey conversation,
            string upToMessageId = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var parameters = new JObject
            {
                ["chat_id"] = conversation.PeerId
            };
            if (!string.IsNullOrEmpty(upToMessageId))
            {
                parameters["message_id"] = upToMessageId;
            }
            var resp = await InvokeAsync("chat.mark_read", null, parameters, cancellationToken).ConfigureAwait(false);
            return resp.Ok;
        }

        public async Task<string> ResolveMediaUrlAsync(string resourceId, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(resourceId)) return string.Empty;
            if (resourceId.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                resourceId.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return ResolveMediaUri(resourceId, false);
            }
            if (resourceId.StartsWith("/media/", StringComparison.OrdinalIgnoreCase) ||
                resourceId.StartsWith("media/", StringComparison.OrdinalIgnoreCase))
            {
                return ResolveMediaUri(resourceId, false);
            }

            try
            {
                var platform = HubPlatforms.Qq;
                var active = ActivePlatforms;
                if (active != null && active.Count > 0 && !string.IsNullOrEmpty(active[0].Platform))
                {
                    platform = active[0].Platform;
                }
                // History media is uploaded by its originating adapter. The active
                // platform list is ordered by connection, not by the chat's platform.
                if (resourceId.StartsWith("whatsapp-history:", StringComparison.OrdinalIgnoreCase))
                {
                    platform = HubPlatforms.WhatsApp;
                }

                var parameters = new JObject { ["resource_id"] = resourceId };
                var resp = await InvokeAsync("media.resolve", platform, parameters, cancellationToken).ConfigureAwait(false);
                var url = resp.Data?["url"]?.ToString();
                if (!string.IsNullOrEmpty(url))
                {
                    return NormalizeResolvedMediaUrl(url);
                }
            }
            catch
            {
            }

            return string.Empty;
        }

        public async Task<IList<string>> GetCustomStickersAsync(int count = 48, CancellationToken cancellationToken = default(CancellationToken))
        {
            var result = new List<string>();
            try
            {
                var parameters = new JObject { ["count"] = count };
                var resp = await InvokeAsync("stickers.list", HubPlatforms.Qq, parameters, cancellationToken).ConfigureAwait(false);
                if (resp.Data is JArray arr)
                {
                    foreach (var token in arr)
                    {
                        var url = token?.ToString();
                        if (!string.IsNullOrEmpty(url))
                        {
                            result.Add(ResolveMediaUri(url, false));
                        }
                    }
                }
            }
            catch
            {
                // Return empty if server does not support stickers.list
            }
            return result;
        }

        public async Task<IList<UnifiedMessage>> GetForwardMessagesAsync(string forwardId, CancellationToken cancellationToken = default(CancellationToken))
        {
            var result = new List<UnifiedMessage>();
            if (string.IsNullOrEmpty(forwardId)) return result;

            try
            {
                var parameters = new JObject { ["forward_id"] = forwardId };
                var resp = await InvokeAsync("forward.get", HubPlatforms.Qq, parameters, cancellationToken).ConfigureAwait(false);
                var dtos = resp.Data?.ToObject<List<HubMessageDto>>();
                if (dtos != null)
                {
                    foreach (var dto in dtos)
                    {
                        if (dto == null) continue;
                        result.Add(MapMessage(dto, new ConversationKey(ConversationType.Private, string.Empty)));
                    }
                }
            }
            catch
            {
            }

            return result;
        }

        public async Task<string> ResolveFileUrlAsync(ConversationKey conversation, FileSegment file, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (file == null) return string.Empty;
            if (!string.IsNullOrEmpty(file.Url) &&
                (file.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                 file.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                return ResolveMediaUri(file.Url, false);
            }

            var fileId = !string.IsNullOrEmpty(file.FileId) ? file.FileId : file.FileName;
            if (string.IsNullOrEmpty(fileId)) return string.Empty;

            try
            {
                var parameters = new JObject
                {
                    ["chat_id"] = conversation.PeerId ?? string.Empty,
                    ["file_id"] = fileId
                };
                var resp = await InvokeAsync("file.resolve", null, parameters, cancellationToken).ConfigureAwait(false);
                var url = resp.Data?["url"]?.ToString();
                if (!string.IsNullOrEmpty(url))
                {
                    return NormalizeResolvedMediaUrl(url);
                }
            }
            catch
            {
            }

            return string.Empty;
        }

        public Task<SendMessageResult> UploadFileAsync(ConversationKey conversation, string fileName, string base64Data, CancellationToken cancellationToken = default(CancellationToken))
        {
            return Task.FromResult(new SendMessageResult
            {
                Success = false,
                ErrorMessage = "UploadFileAsync is not yet supported on AnnaHub."
            });
        }

        private async Task<HubResponse> InvokeAsync(string action, string platform, JObject parameters, CancellationToken cancellationToken)
        {
            var id = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<HubResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingRpcs[id] = tcs;

            var req = new HubRequest
            {
                Id = id,
                Action = action,
                Platform = platform,
                Params = parameters ?? new JObject()
            };

            using (cancellationToken.Register(() =>
            {
                if (_pendingRpcs.TryRemove(id, out var pending))
                {
                    pending.TrySetCanceled();
                }
            }))
            {
                var json = JsonConvert.SerializeObject(req);
                await _runner.SendTextAsync(json, cancellationToken).ConfigureAwait(false);
                var resp = await tcs.Task.ConfigureAwait(false);
                if (!resp.Ok)
                {
                    throw new InvalidOperationException(resp.Error ?? $"AnnaHub RPC '{action}' failed.");
                }
                return resp;
            }
        }

        private void OnRunnerStateChanged(object sender, ConnectionChangedNotice e)
        {
            ConnectionStateChanged?.Invoke(this, e);
        }

        private void OnTextMessageReceived(object sender, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            JObject obj;
            try
            {
                obj = JObject.Parse(text);
            }
            catch
            {
                return;
            }

            var idToken = obj["id"];
            if (idToken != null && obj["ok"] != null)
            {
                var resp = obj.ToObject<HubResponse>();
                if (resp != null && !string.IsNullOrEmpty(resp.Id) &&
                    _pendingRpcs.TryRemove(resp.Id, out var tcs))
                {
                    tcs.TrySetResult(resp);
                }
                return;
            }

            var eventName = obj["event"]?.ToString();
            if (string.IsNullOrEmpty(eventName)) return;

            var evt = obj.ToObject<HubEvent>();
            if (evt == null) return;

            if (string.Equals(eventName, "message.created", StringComparison.Ordinal))
            {
                var msgDto = evt.Data?.ToObject<HubMessageDto>();
                if (msgDto != null)
                {
                    var convId = msgDto.ChatId ?? string.Empty;
                    var key = new ConversationKey(InferConversationType(convId), convId);
                    var unified = MapMessage(msgDto, key);
                    MessageReceived?.Invoke(this, unified);
                }
            }
            else if (string.Equals(eventName, "message.recalled", StringComparison.Ordinal))
            {
                var chatId = evt.Data?["chat_id"]?.ToString() ?? string.Empty;
                var msgId = evt.Data?["message_id"]?.ToString() ?? string.Empty;
                MessageRecalled?.Invoke(this, new MessageRecalledNotice
                {
                    Conversation = new ConversationKey(InferConversationType(chatId), chatId),
                    MessageId = msgId
                });
            }
            else if (string.Equals(eventName, "platform.status", StringComparison.Ordinal) ||
                     string.Equals(eventName, "platforms.updated", StringComparison.Ordinal))
            {
                var platforms = evt.Data?.ToObject<List<HubPlatformInfo>>();
                if (platforms != null)
                {
                    UpdatePlatforms(platforms);
                }
            }
        }

        private UnifiedMessage MapMessage(HubMessageDto dto, ConversationKey fallbackKey)
        {
            var segments = AnnaHubSegmentMapper.ToUnifiedSegments(dto.Segments, url => ResolveMediaUri(url, false));
            if (!string.IsNullOrEmpty(dto.ReplyToMessageId))
            {
                bool hasReply = false;
                for (int i = 0; i < segments.Count; i++)
                {
                    if (segments[i] is ReplySegment)
                    {
                        hasReply = true;
                        break;
                    }
                }
                if (!hasReply)
                {
                    segments.Insert(0, new ReplySegment { TargetMessageId = dto.ReplyToMessageId });
                }
            }
            var senderAvatar = ResolveMediaUri(dto.SenderAvatarUrl, true);
            if (string.IsNullOrEmpty(senderAvatar) &&
                string.Equals(dto.Platform, "qq", StringComparison.OrdinalIgnoreCase))
            {
                var rawSender = ExtractNumericSuffix(dto.SenderId);
                if (!string.IsNullOrEmpty(rawSender))
                {
                    senderAvatar = $"https://q1.qlogo.cn/g?b=qq&nk={rawSender}&s=100";
                }
            }
            var chatId = !string.IsNullOrEmpty(dto.ChatId) ? dto.ChatId : fallbackKey.PeerId;
            return new UnifiedMessage
            {
                MessageId = dto.MessageId ?? string.Empty,
                Conversation = new ConversationKey(
                    !string.IsNullOrEmpty(dto.ChatId) ? InferConversationType(chatId) : fallbackKey.Type,
                    chatId),
                SenderId = dto.SenderId ?? string.Empty,
                SenderName = dto.SenderName ?? dto.SenderId ?? string.Empty,
                SenderAvatarUrl = senderAvatar,
                IsFromSelf = dto.IsOutgoing,
                Timestamp = dto.Timestamp > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(dto.Timestamp)
                    : DateTimeOffset.UtcNow,
                SendState = dto.IsRecalled ? MessageSendState.Recalled : MessageSendState.Sent,
                Segments = segments,
                FallbackText = SegmentPreviewFormatter.BuildPreviewText(segments)
            };
        }

        private static ConversationType InferConversationType(string chatId)
        {
            if (!string.IsNullOrEmpty(chatId) &&
                (chatId.IndexOf(":group:", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 chatId.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase)))
            {
                return ConversationType.Group;
            }
            return ConversationType.Private;
        }

        private static string ExtractNumericSuffix(string id)
        {
            if (string.IsNullOrEmpty(id)) return string.Empty;
            var idx = id.LastIndexOf(':');
            var part = idx >= 0 ? id.Substring(idx + 1) : id;
            for (var i = 0; i < part.Length; i++)
            {
                if (part[i] < '0' || part[i] > '9') return string.Empty;
            }
            return part;
        }

        private void UpdatePlatforms(List<HubPlatformInfo> platforms)
        {
            lock (_platformsLock)
            {
                _activePlatforms.Clear();
                if (platforms != null)
                {
                    _activePlatforms.AddRange(platforms);
                }
            }
            PlatformsChanged?.Invoke(this, EventArgs.Empty);
        }

        private static ConversationType ParseConversationType(string chatType)
        {
            if (string.Equals(chatType, "group", StringComparison.OrdinalIgnoreCase))
            {
                return ConversationType.Group;
            }
            if (string.Equals(chatType, "temp", StringComparison.OrdinalIgnoreCase))
            {
                return ConversationType.Temp;
            }
            return ConversationType.Private;
        }

        private void CancelAllPendingRpcs()
        {
            foreach (var kvp in _pendingRpcs)
            {
                if (_pendingRpcs.TryRemove(kvp.Key, out var tcs))
                {
                    tcs.TrySetCanceled();
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CancelAllPendingRpcs();
            _runner.StateChanged -= OnRunnerStateChanged;
            _runner.TextMessageReceived -= OnTextMessageReceived;
            _runner.Dispose();
        }
    }
}
