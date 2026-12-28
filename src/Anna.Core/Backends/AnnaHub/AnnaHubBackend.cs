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
        private static readonly TimeSpan MediaUploadTimeout = TimeSpan.FromSeconds(45);

        private readonly ReconnectingWebSocketRunner _runner;
        private readonly IHttpTransport _injectedHttp;
        private readonly object _httpLock = new object();
        private readonly ConcurrentDictionary<string, TaskCompletionSource<HubResponse>> _pendingRpcs =
            new ConcurrentDictionary<string, TaskCompletionSource<HubResponse>>(StringComparer.Ordinal);
        private readonly List<HubPlatformInfo> _activePlatforms = new List<HubPlatformInfo>();
        private readonly object _platformsLock = new object();

        private IHttpTransport _ownedHttp;
        private ServerProfile _profile;
        private Uri _resolvedHttpOrigin;
        private bool _disposed;

        public AnnaHubBackend(IWebSocketTransportFactory wsFactory)
            : this(wsFactory, null)
        {
        }

        public AnnaHubBackend(IWebSocketTransportFactory wsFactory, IHttpTransport httpTransport)
        {
            _injectedHttp = httpTransport;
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
        public event EventHandler<UnifiedMessage> MessageUpdated;
        public event EventHandler<ConversationKey> ChatRead;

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
            var platforms = (resp.Data is JArray ? resp.Data.ToObject<List<HubPlatformInfo>>() : null)
                ?? new List<HubPlatformInfo>();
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
            else if (resp.Data is JObject dataObj && dataObj["items"] != null)
            {
                var page = dataObj.ToObject<HubPageResult<HubChatDto>>();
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
            var dtos = (resp.Data is JArray ? resp.Data.ToObject<List<HubContactDto>>() : null)
                ?? new List<HubContactDto>();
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
            var dtos = (resp.Data is JArray ? resp.Data.ToObject<List<HubGroupDto>>() : null)
                ?? new List<HubGroupDto>();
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
            if (!(resp.Data is JObject)) return page;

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
                var dto = resp.Data is JObject ? resp.Data.ToObject<HubMessageDto>() : null;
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

            var wireSegments = await PrepareWireSegmentsAsync(segments, cancellationToken).ConfigureAwait(false);
            var hubSegments = AnnaHubSegmentMapper.ToHubSegments(wireSegments);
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
            string messageId = null;
            long? ts = null;
            IList<UnifiedSegment> returnedSegments = null;
            if (resp.Data is JObject dataObj)
            {
                messageId = dataObj["message_id"]?.ToString();
                ts = dataObj["timestamp"]?.Value<long?>();
                if (dataObj["segments"] is JArray segsArr)
                {
                    var dtoSegs = segsArr.ToObject<List<HubSegmentDto>>();
                    if (dtoSegs != null && dtoSegs.Count > 0)
                    {
                        returnedSegments = AnnaHubSegmentMapper.ToUnifiedSegments(dtoSegs, url => ResolveMediaUri(url, false));
                    }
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
                else if (resourceId.StartsWith("tg:", StringComparison.OrdinalIgnoreCase))
                {
                    platform = HubPlatforms.Telegram;
                }

                var parameters = new JObject { ["resource_id"] = resourceId };
                var resp = await InvokeAsync("media.resolve", platform, parameters, cancellationToken).ConfigureAwait(false);
                var url = (resp.Data as JObject)?["url"]?.ToString();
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
                var dtos = resp.Data is JArray ? resp.Data.ToObject<List<HubMessageDto>>() : null;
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
                var url = (resp.Data as JObject)?["url"]?.ToString();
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

        public async Task<SendMessageResult> UploadFileAsync(ConversationKey conversation, string fileName, string base64Data, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(base64Data))
            {
                return new SendMessageResult
                {
                    Success = false,
                    ErrorMessage = "Cannot upload file: payload is empty."
                };
            }

            var effectiveName = !string.IsNullOrWhiteSpace(fileName) ? fileName.Trim() : "file";
            var explicitMime = InferMimeFromFileName(effectiveName);
            var uploaded = await UploadBase64MediaAsync(
                base64Data,
                effectiveName,
                explicitMime,
                "file",
                cancellationToken).ConfigureAwait(false);

            var fileSeg = new FileSegment
            {
                Url = uploaded.Url,
                FileId = uploaded.MediaId,
                FileName = !string.IsNullOrWhiteSpace(uploaded.FileName) ? uploaded.FileName : effectiveName,
                MimeType = uploaded.MimeType,
                FileSizeBytes = uploaded.SizeBytes
            };

            return await SendMessageAsync(conversation, new List<UnifiedSegment> { fileSeg }, cancellationToken)
                .ConfigureAwait(false);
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
                if (evt.Data is JObject msgDataObj)
                {
                    var msgDto = msgDataObj.ToObject<HubMessageDto>();
                    if (msgDto != null)
                    {
                        var convId = msgDto.ChatId ?? string.Empty;
                        var key = new ConversationKey(InferConversationType(convId), convId);
                        var unified = MapMessage(msgDto, key);
                        MessageReceived?.Invoke(this, unified);
                    }
                }
            }
            else if (string.Equals(eventName, "message.updated", StringComparison.Ordinal))
            {
                if (evt.Data is JObject updDataObj)
                {
                    var msgDto = updDataObj.ToObject<HubMessageDto>();
                    if (msgDto != null)
                    {
                        var convId = msgDto.ChatId ?? string.Empty;
                        var key = new ConversationKey(InferConversationType(convId), convId);
                        var unified = MapMessage(msgDto, key);
                        MessageUpdated?.Invoke(this, unified);
                    }
                }
            }
            else if (string.Equals(eventName, "message.recalled", StringComparison.Ordinal))
            {
                if (evt.Data is JObject recallDataObj)
                {
                    var chatId = recallDataObj["chat_id"]?.ToString() ?? string.Empty;
                    var msgId = recallDataObj["message_id"]?.ToString() ?? string.Empty;
                    MessageRecalled?.Invoke(this, new MessageRecalledNotice
                    {
                        Conversation = new ConversationKey(InferConversationType(chatId), chatId),
                        MessageId = msgId
                    });
                }
            }
            else if (string.Equals(eventName, "chat.read", StringComparison.Ordinal))
            {
                if (evt.Data is JObject readDataObj)
                {
                    var chatId = readDataObj["chat_id"]?.ToString() ?? string.Empty;
                    if (!string.IsNullOrEmpty(chatId))
                    {
                        ChatRead?.Invoke(this, new ConversationKey(InferConversationType(chatId), chatId));
                    }
                }
            }
            else if (string.Equals(eventName, "message.read", StringComparison.Ordinal))
            {
                if (evt.Data is JObject msgReadObj)
                {
                    var chatId = msgReadObj["chat_id"]?.ToString() ?? string.Empty;
                    var stillUnread = msgReadObj["still_unread_count"];
                    if (!string.IsNullOrEmpty(chatId) && stillUnread != null &&
                        stillUnread.Type == JTokenType.Integer && stillUnread.Value<int>() == 0)
                    {
                        ChatRead?.Invoke(this, new ConversationKey(InferConversationType(chatId), chatId));
                    }
                }
            }
            else if (string.Equals(eventName, "platform.status", StringComparison.Ordinal) ||
                     string.Equals(eventName, "platforms.updated", StringComparison.Ordinal))
            {
                if (evt.Data is JArray platformsArr)
                {
                    var platforms = platformsArr.ToObject<List<HubPlatformInfo>>();
                    if (platforms != null)
                    {
                        UpdatePlatforms(platforms);
                    }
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
                 chatId.IndexOf(":channel:", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 chatId.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase) ||
                 chatId.EndsWith("@thread.v2", StringComparison.OrdinalIgnoreCase) ||
                 chatId.EndsWith("@thread.tacv2", StringComparison.OrdinalIgnoreCase) ||
                 chatId.IndexOf(":19:meeting_", StringComparison.OrdinalIgnoreCase) >= 0))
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
            if (string.Equals(chatType, "group", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(chatType, "channel", StringComparison.OrdinalIgnoreCase))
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

        private IHttpTransport GetHttpTransport()
        {
            if (_injectedHttp != null) return _injectedHttp;
            lock (_httpLock)
            {
                if (_ownedHttp == null)
                {
                    _ownedHttp = new DefaultHttpTransport();
                }
                return _ownedHttp;
            }
        }

        private async Task<IList<UnifiedSegment>> PrepareWireSegmentsAsync(
            IList<UnifiedSegment> segments,
            CancellationToken cancellationToken)
        {
            if (segments == null || segments.Count == 0) return segments;

            List<UnifiedSegment> cloned = null;
            for (int i = 0; i < segments.Count; i++)
            {
                var seg = segments[i];
                UnifiedSegment replacement = null;

                if (seg is ImageSegment img &&
                    !string.IsNullOrWhiteSpace(img.Base64Data) &&
                    string.IsNullOrEmpty(img.Url) &&
                    string.IsNullOrEmpty(img.ResourceId))
                {
                    var uploaded = await UploadBase64MediaAsync(
                        img.Base64Data,
                        img.FileName,
                        img.MimeType,
                        "image",
                        cancellationToken).ConfigureAwait(false);

                    replacement = new ImageSegment
                    {
                        Url = uploaded.Url,
                        ResourceId = uploaded.MediaId,
                        FileName = !string.IsNullOrWhiteSpace(img.FileName) ? img.FileName : uploaded.FileName,
                        MimeType = uploaded.MimeType,
                        Summary = img.Summary,
                        Width = img.Width,
                        Height = img.Height,
                        IsSticker = img.IsSticker
                    };
                }
                else if (seg is AudioSegment aud &&
                    !string.IsNullOrWhiteSpace(aud.Base64Data) &&
                    string.IsNullOrEmpty(aud.Url) &&
                    string.IsNullOrEmpty(aud.ResourceId))
                {
                    var uploaded = await UploadBase64MediaAsync(
                        aud.Base64Data,
                        aud.FileName,
                        aud.MimeType,
                        "audio",
                        cancellationToken).ConfigureAwait(false);

                    replacement = new AudioSegment
                    {
                        Url = uploaded.Url,
                        ResourceId = uploaded.MediaId,
                        FileName = !string.IsNullOrWhiteSpace(aud.FileName) ? aud.FileName : uploaded.FileName,
                        MimeType = uploaded.MimeType,
                        DurationSeconds = aud.DurationSeconds
                    };
                }

                if (replacement != null)
                {
                    if (cloned == null)
                    {
                        cloned = new List<UnifiedSegment>(segments);
                    }
                    cloned[i] = replacement;
                }
            }

            return cloned ?? segments;
        }

        private sealed class UploadedMediaInfo
        {
            public string MediaId { get; set; }
            public string Url { get; set; }
            public string MimeType { get; set; }
            public string FileName { get; set; }
            public long SizeBytes { get; set; }
        }

        private async Task<UploadedMediaInfo> UploadBase64MediaAsync(
            string base64Data,
            string explicitFileName,
            string explicitMimeType,
            string kind,
            CancellationToken cancellationToken)
        {
            var origin = GetHubMediaOrigin();
            if (origin == null)
            {
                throw new InvalidOperationException("Cannot upload media: AnnaHub HTTP origin is not resolved.");
            }

            string dataUriMime;
            var rawBase64 = StripDataUriPrefix(base64Data, out dataUriMime);
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(rawBase64);
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException("Cannot upload media: invalid Base64 payload.", ex);
            }

            if (bytes == null || bytes.Length == 0)
            {
                throw new InvalidOperationException("Cannot upload media: decoded payload is empty.");
            }

            string detectedMime;
            string detectedExt;
            InferMimeAndExtension(bytes, kind, dataUriMime, explicitMimeType, out detectedMime, out detectedExt);

            var defaultBaseName = string.Equals(kind, "audio", StringComparison.Ordinal)
                ? "voice"
                : (string.Equals(kind, "file", StringComparison.Ordinal) ? "file" : "upload");
            var defaultFileName = defaultBaseName + detectedExt;
            var fileName = !string.IsNullOrWhiteSpace(explicitFileName) ? explicitFileName.Trim() : defaultFileName;
            var headerFileName = IsPrintableAscii(fileName) ? fileName : defaultFileName;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-File-Name"] = headerFileName
            };
            if (_profile != null && !string.IsNullOrWhiteSpace(_profile.AccessToken))
            {
                headers["Authorization"] = $"Bearer {_profile.AccessToken}";
            }

            var uploadUri = new Uri(origin, "/media/client-upload");
            var http = GetHttpTransport();
            HttpResponseData resp;
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeoutCts.CancelAfter(MediaUploadTimeout);
                resp = await http.PostBytesAsync(uploadUri, bytes, detectedMime, headers, timeoutCts.Token)
                    .ConfigureAwait(false);
            }

            if (resp == null)
            {
                throw new InvalidOperationException("AnnaHub media upload failed: empty HTTP response.");
            }
            if (!resp.IsSuccessStatusCode)
            {
                var detail = ExtractUploadErrorDetail(resp.Body);
                throw new InvalidOperationException(
                    string.IsNullOrEmpty(detail)
                        ? $"AnnaHub media upload failed with HTTP {resp.StatusCode}."
                        : $"AnnaHub media upload failed with HTTP {resp.StatusCode}: {detail}");
            }

            JObject json;
            try
            {
                json = string.IsNullOrWhiteSpace(resp.Body) ? null : JObject.Parse(resp.Body);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("AnnaHub media upload returned invalid JSON.", ex);
            }

            var mediaIdToken = json?["media_id"];
            var urlToken = json?["url"];
            var mediaId = mediaIdToken != null && mediaIdToken.Type == JTokenType.String
                ? mediaIdToken.Value<string>()
                : null;
            var url = urlToken != null && urlToken.Type == JTokenType.String
                ? urlToken.Value<string>()
                : null;
            if (string.IsNullOrEmpty(mediaId) && string.IsNullOrEmpty(url))
            {
                throw new InvalidOperationException("AnnaHub media upload response did not include media_id or url.");
            }

            return new UploadedMediaInfo
            {
                MediaId = mediaId,
                Url = url,
                MimeType = detectedMime,
                FileName = fileName,
                SizeBytes = bytes.Length
            };
        }

        private static string StripDataUriPrefix(string input, out string mimeType)
        {
            mimeType = null;
            var trimmed = (input ?? string.Empty).Trim();
            if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var marker = ";base64,";
                var idx = trimmed.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    var header = trimmed.Substring(5, idx - 5).Trim();
                    var semi = header.IndexOf(';');
                    if (semi >= 0) header = header.Substring(0, semi).Trim();
                    if (!string.IsNullOrEmpty(header)) mimeType = header;
                    return trimmed.Substring(idx + marker.Length).Trim();
                }
            }
            return trimmed;
        }

        private static void InferMimeAndExtension(
            byte[] bytes,
            string kind,
            string dataUriMime,
            string explicitMime,
            out string mimeType,
            out string extension)
        {
            var isFileKind = string.Equals(kind, "file", StringComparison.Ordinal);
            var candidateMime = !string.IsNullOrWhiteSpace(dataUriMime) ? dataUriMime.Trim() : (explicitMime ?? string.Empty).Trim();
            if (isFileKind &&
                !string.IsNullOrEmpty(candidateMime) &&
                !string.Equals(candidateMime, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                mimeType = candidateMime;
                extension = ExtensionForMime(mimeType, kind);
                return;
            }

            if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            {
                mimeType = "image/jpeg";
                extension = ".jpg";
                return;
            }
            if (bytes.Length >= 8 &&
                bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
                bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            {
                mimeType = "image/png";
                extension = ".png";
                return;
            }
            if (bytes.Length >= 4 &&
                bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38)
            {
                mimeType = "image/gif";
                extension = ".gif";
                return;
            }
            if (bytes.Length >= 12 &&
                bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46)
            {
                if (bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
                {
                    mimeType = "image/webp";
                    extension = ".webp";
                    return;
                }
                if (bytes[8] == 0x57 && bytes[9] == 0x41 && bytes[10] == 0x56 && bytes[11] == 0x45)
                {
                    mimeType = "audio/wav";
                    extension = ".wav";
                    return;
                }
            }
            if (bytes.Length >= 2 && bytes[0] == 0x42 && bytes[1] == 0x4D)
            {
                mimeType = "image/bmp";
                extension = ".bmp";
                return;
            }
            if (bytes.Length >= 4 &&
                bytes[0] == 0x4F && bytes[1] == 0x67 && bytes[2] == 0x67 && bytes[3] == 0x53)
            {
                mimeType = "audio/ogg";
                extension = ".ogg";
                return;
            }
            if (bytes.Length >= 3 && bytes[0] == 0x49 && bytes[1] == 0x44 && bytes[2] == 0x33)
            {
                mimeType = "audio/mpeg";
                extension = ".mp3";
                return;
            }
            if (bytes.Length >= 2 && bytes[0] == 0xFF && (bytes[1] & 0xF6) == 0xF0)
            {
                mimeType = "audio/aac";
                extension = ".aac";
                return;
            }
            if (bytes.Length >= 2 && bytes[0] == 0xFF && (bytes[1] & 0xE0) == 0xE0)
            {
                mimeType = "audio/mpeg";
                extension = ".mp3";
                return;
            }
            if (bytes.Length >= 12 &&
                bytes[4] == 0x66 && bytes[5] == 0x74 && bytes[6] == 0x79 && bytes[7] == 0x70)
            {
                var brand = Encoding.ASCII.GetString(bytes, 8, 4);
                if (string.Equals(kind, "audio", StringComparison.Ordinal) ||
                    brand.StartsWith("M4A", StringComparison.OrdinalIgnoreCase) ||
                    brand.StartsWith("M4B", StringComparison.OrdinalIgnoreCase) ||
                    brand.StartsWith("M4P", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(brand, "mp4a", StringComparison.OrdinalIgnoreCase))
                {
                    mimeType = "audio/mp4";
                    extension = ".m4a";
                    return;
                }
                mimeType = "video/mp4";
                extension = ".mp4";
                return;
            }

            var fallbackMime = !string.IsNullOrWhiteSpace(dataUriMime)
                ? dataUriMime
                : explicitMime;
            if (!string.IsNullOrWhiteSpace(fallbackMime))
            {
                mimeType = fallbackMime.Trim();
                extension = ExtensionForMime(mimeType, kind);
                return;
            }

            if (string.Equals(kind, "audio", StringComparison.Ordinal))
            {
                mimeType = "audio/mp4";
                extension = ".m4a";
            }
            else if (string.Equals(kind, "video", StringComparison.Ordinal))
            {
                mimeType = "video/mp4";
                extension = ".mp4";
            }
            else if (string.Equals(kind, "file", StringComparison.Ordinal))
            {
                mimeType = "application/octet-stream";
                extension = ".bin";
            }
            else
            {
                mimeType = "image/jpeg";
                extension = ".jpg";
            }
        }

        private static string InferMimeFromFileName(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return null;
            var ext = System.IO.Path.GetExtension(fileName.Trim());
            if (string.IsNullOrEmpty(ext)) return null;
            switch (ext.ToLowerInvariant())
            {
                case ".png": return "image/png";
                case ".jpg":
                case ".jpeg": return "image/jpeg";
                case ".gif": return "image/gif";
                case ".webp": return "image/webp";
                case ".bmp": return "image/bmp";
                case ".pdf": return "application/pdf";
                case ".txt": return "text/plain";
                case ".csv": return "text/csv";
                case ".json": return "application/json";
                case ".zip": return "application/zip";
                case ".7z": return "application/x-7z-compressed";
                case ".rar": return "application/vnd.rar";
                case ".doc": return "application/msword";
                case ".docx": return "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
                case ".xls": return "application/vnd.ms-excel";
                case ".xlsx": return "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                case ".ppt": return "application/vnd.ms-powerpoint";
                case ".pptx": return "application/vnd.openxmlformats-officedocument.presentationml.presentation";
                case ".mp3": return "audio/mpeg";
                case ".m4a": return "audio/mp4";
                case ".wav": return "audio/wav";
                case ".ogg": return "audio/ogg";
                case ".mp4": return "video/mp4";
                case ".mov": return "video/quicktime";
                case ".webm": return "video/webm";
                default: return null;
            }
        }

        private static string ExtensionForMime(string mimeType, string kind)
        {
            switch ((mimeType ?? string.Empty).ToLowerInvariant())
            {
                case "image/jpeg":
                case "image/jpg": return ".jpg";
                case "image/png": return ".png";
                case "image/gif": return ".gif";
                case "image/webp": return ".webp";
                case "image/bmp": return ".bmp";
                case "audio/mp4":
                case "audio/x-m4a":
                case "audio/m4a": return ".m4a";
                case "audio/aac": return ".aac";
                case "audio/ogg": return ".ogg";
                case "audio/wav":
                case "audio/x-wav": return ".wav";
                case "audio/mpeg":
                case "audio/mp3": return ".mp3";
                case "video/mp4": return ".mp4";
                case "video/quicktime": return ".mov";
                case "video/webm": return ".webm";
                case "application/pdf": return ".pdf";
                case "text/plain": return ".txt";
                case "text/csv": return ".csv";
                case "application/json": return ".json";
                case "application/zip": return ".zip";
                case "application/x-7z-compressed": return ".7z";
                case "application/vnd.rar": return ".rar";
                case "application/msword": return ".doc";
                case "application/vnd.openxmlformats-officedocument.wordprocessingml.document": return ".docx";
                case "application/vnd.ms-excel": return ".xls";
                case "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet": return ".xlsx";
                case "application/vnd.ms-powerpoint": return ".ppt";
                case "application/vnd.openxmlformats-officedocument.presentationml.presentation": return ".pptx";
                case "application/octet-stream": return ".bin";
                default:
                    if (string.Equals(kind, "audio", StringComparison.Ordinal)) return ".m4a";
                    if (string.Equals(kind, "video", StringComparison.Ordinal)) return ".mp4";
                    if (string.Equals(kind, "file", StringComparison.Ordinal)) return ".bin";
                    return ".jpg";
            }
        }

        private static bool IsPrintableAscii(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            for (int i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (c < 0x20 || c > 0x7E) return false;
            }
            return true;
        }

        private static string ExtractUploadErrorDetail(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return string.Empty;
            var trimmed = body.Trim();
            try
            {
                var obj = JObject.Parse(trimmed);
                var err = obj["error"]?.ToString();
                if (!string.IsNullOrWhiteSpace(err)) return err;
            }
            catch
            {
            }
            return trimmed.Length > 200 ? trimmed.Substring(0, 200) : trimmed;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CancelAllPendingRpcs();
            _runner.StateChanged -= OnRunnerStateChanged;
            _runner.TextMessageReceived -= OnTextMessageReceived;
            _runner.Dispose();
            lock (_httpLock)
            {
                if (_ownedHttp != null)
                {
                    _ownedHttp.Dispose();
                    _ownedHttp = null;
                }
            }
        }
    }
}
