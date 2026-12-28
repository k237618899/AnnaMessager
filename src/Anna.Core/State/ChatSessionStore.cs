using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anna.Core.Abstractions;
using Anna.Core.Backends.AnnaHub;
using Anna.Core.Domain;
using AnnaHub.Contracts;

namespace Anna.Core.State
{
    /// <summary>
    /// Central thread-safe reactive store managing active backend session, conversations, deduplicated messages, and contacts.
    /// </summary>
    public sealed class ChatSessionStore : IDisposable
    {
        private const int MaxStoredMessagesPerChat = 300;
        private const int StoredMessagesTrimTarget = 240;
        private const string TeamsPeerPrefix = "teams:";

        private readonly IChatBackendFactory _backendFactory;
        private readonly IChatRepository _repository;
        private readonly INotificationService _notifications;
        private readonly ISettingsStore _settings;
        private readonly object _syncRoot = new object();
        private readonly HashSet<ConversationKey> _dirtyMessageChats = new HashSet<ConversationKey>();
        private readonly Timer _persistTimer;
        private bool _dirtyConversations;

        private readonly Dictionary<ConversationKey, ConversationSummary> _conversations = new Dictionary<ConversationKey, ConversationSummary>();
        private readonly Dictionary<ConversationKey, List<UnifiedMessage>> _messagesByChat = new Dictionary<ConversationKey, List<UnifiedMessage>>();
        private readonly Dictionary<ConversationKey, HashSet<string>> _messageIdsByChat = new Dictionary<ConversationKey, HashSet<string>>();
        private readonly Dictionary<string, ContactInfo> _contactsById = new Dictionary<string, ContactInfo>(StringComparer.Ordinal);
        private readonly Dictionary<string, GroupInfo> _groupsById = new Dictionary<string, GroupInfo>(StringComparer.Ordinal);

        private static readonly BackendCapabilities DefaultCapabilities = new BackendCapabilities
        {
            SupportsRecentContacts = true
        };

        private IChatBackend _backend;
        private IChatBackend _teamsBackend;
        private readonly SemaphoreSlim _resumeLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _teamsLock = new SemaphoreSlim(1, 1);
        private string _loadedAccountScope;
        private string _activeTeamsConfigKey = string.Empty;
        private bool _enableTeamsBridge;
        private string _teamsBridgeUrl = string.Empty;
        private string _teamsBridgeToken = string.Empty;
        private bool _enableNotifications = true;
        private bool _muteAllGroupsByDefault;
        private volatile bool _isInBackground;
        private bool _disposed;

        public ChatSessionStore(
            IChatBackendFactory backendFactory,
            IChatRepository repository = null,
            INotificationService notifications = null,
            ISettingsStore settings = null)
        {
            _backendFactory = backendFactory ?? throw new ArgumentNullException(nameof(backendFactory));
            _repository = repository ?? new InMemoryChatRepository();
            _notifications = notifications;
            _settings = settings;
            _persistTimer = new Timer(_ => { var __ = FlushPendingPersistenceAsync(); }, null, Timeout.Infinite, Timeout.Infinite);
        }

        public ServerProfile ActiveProfile { get; private set; }
        public SelfProfile SelfProfile { get; private set; }
        public ConversationKey? ActiveConversation { get; private set; }

        public bool IsInBackground
        {
            get => _isInBackground;
            set => _isInBackground = value;
        }

        public ConnectionState ConnectionState => _backend?.ConnectionState ?? ConnectionState.Disconnected;
        public string LastConnectionReason { get; private set; }
        public BackendCapabilities Capabilities => _backend?.Capabilities ?? DefaultCapabilities;

        public bool IsHubMode => _backend is AnnaHubBackend;
        public string EffectiveMediaProxyUrl => _backend is AnnaHubBackend hub ? hub.MediaProxyBaseUrl : string.Empty;
        public IReadOnlyList<HubPlatformInfo> ActiveHubPlatforms => (_backend as AnnaHubBackend)?.ActivePlatforms ?? Array.Empty<HubPlatformInfo>();
        public string PlatformQrAlertText { get; private set; } = string.Empty;
        public event EventHandler HubPlatformsChanged;

        public async Task<IList<ConversationSummary>> LoadHubChatsAsync(string platform, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (!(_backend is AnnaHubBackend hub))
            {
                return Array.Empty<ConversationSummary>();
            }

            var items = await hub.GetRecentConversationsByPlatformAsync(platform, null, 50, cancellationToken).ConfigureAwait(false);
            if (items != null && items.Count > 0)
            {
                lock (_syncRoot)
                {
                    foreach (var item in items)
                    {
                        if (item == null || !item.Key.IsValid) continue;
                        if (_conversations.TryGetValue(item.Key, out var existing))
                        {
                            existing.SyncFrom(item);
                        }
                        else
                        {
                            _conversations[item.Key] = item;
                        }
                    }
                }
                ConversationsChanged?.Invoke(this, EventArgs.Empty);
            }
            return items ?? Array.Empty<ConversationSummary>();
        }

        public event EventHandler<ConnectionChangedNotice> ConnectionStateChanged;
        public event EventHandler ConversationsChanged;
        public event EventHandler<UnifiedMessage> MessageAdded;
        public event EventHandler<UnifiedMessage> MessageUpdated;
        public event EventHandler<MessageRecalledNotice> MessageRecalled;
        public event EventHandler<MessageRemovedNotice> MessageRemoved;
        public event EventHandler DirectoryUpdated;
        public event EventHandler CapabilitiesChanged;
        public event EventHandler<AppPreferences> PreferencesApplied;
        public event EventHandler SelfProfileUpdated;
        public event EventHandler TeamsStateChanged;

        public bool IsTeamsConnected => _teamsBackend != null && _teamsBackend.ConnectionState == ConnectionState.Connected;
        public string TeamsStatusText { get; private set; } = string.Empty;
        public string SelectedHubPlatformFilter { get; set; } = "all";

        public void ApplyPreferences(AppPreferences preferences)
        {
            if (preferences == null) return;
            var changed = false;
            lock (_syncRoot)
            {
                _enableNotifications = preferences.EnableNotifications;
                var newlyEnabledMuteGroups = !_muteAllGroupsByDefault && preferences.MuteAllGroupsByDefault;
                _muteAllGroupsByDefault = preferences.MuteAllGroupsByDefault;
                _enableTeamsBridge = preferences.EnableTeamsBridge;
                _teamsBridgeUrl = (preferences.TeamsBridgeUrl ?? string.Empty).Trim();
                _teamsBridgeToken = (preferences.TeamsBridgeToken ?? string.Empty).Trim();
                if (newlyEnabledMuteGroups)
                {
                    foreach (var conv in _conversations.Values)
                    {
                        if (conv.Key.Type == ConversationType.Group && !conv.IsMuted)
                        {
                            conv.IsMuted = true;
                            changed = true;
                        }
                    }
                }
            }

            if (changed)
            {
                _ = PersistConversationsAsync();
                ConversationsChanged?.Invoke(this, EventArgs.Empty);
            }

            PreferencesApplied?.Invoke(this, preferences);
            _ = ReconcileTeamsBridgeAsync();
        }

        public async Task RefreshSelfProfileAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            var backend = _backend;
            if (backend == null) return;
            var updated = await backend.GetSelfProfileAsync(cancellationToken).ConfigureAwait(false);
            if (updated != null)
            {
                SelfProfile = updated;
                SelfProfileUpdated?.Invoke(this, EventArgs.Empty);
            }
        }

        public async Task EnsureConnectedAfterResumeAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            var profile = ActiveProfile;
            if (profile == null || _disposed) return;

            await _resumeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_disposed || ActiveProfile == null) return;
                if (ConnectionState == ConnectionState.Connected) return;
                await ConnectAndSyncAsync(ActiveProfile, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                _resumeLock.Release();
            }
        }

        public async Task ConnectAndSyncAsync(ServerProfile profile, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));

            await FlushPendingPersistenceAsync().ConfigureAwait(false);
            await DisconnectAsync().ConfigureAwait(false);

            AppPreferences prefs = null;
            if (_settings != null)
            {
                prefs = await _settings.GetPreferencesAsync(cancellationToken).ConfigureAwait(false);
                ApplyPreferences(prefs);
            }

            var sameServer = ActiveProfile != null &&
                ActiveProfile.Protocol == profile.Protocol &&
                string.Equals(ActiveProfile.ServerUrl?.Trim(), profile.ServerUrl?.Trim(), StringComparison.OrdinalIgnoreCase);

            var initialScope = (sameServer || ActiveProfile == null) && !string.IsNullOrWhiteSpace(prefs?.LastAccountId)
                ? prefs.LastAccountId.Trim()
                : BuildServerScopeKey(profile);

            if (!sameServer || !string.Equals(_loadedAccountScope, initialScope, StringComparison.Ordinal))
            {
                ClearInMemorySessionData();
            }

            ApplyRepositoryScope(initialScope);
            await LoadCachedStateAsync(cancellationToken).ConfigureAwait(false);

            ActiveProfile = profile;
            var backend = _backendFactory.Create(profile.Protocol);
            backend.ConnectionStateChanged += OnBackendConnectionChanged;
            backend.MessageReceived += OnBackendMessageReceived;
            backend.MessageRecalled += OnBackendMessageRecalled;
            if (backend is Anna.Core.Backends.AnnaHub.AnnaHubBackend hubSub)
            {
                hubSub.MessageUpdated += OnBackendMessageUpdated;
                hubSub.ChatRead += OnBackendChatRead;
            }
            _backend = backend;
            CapabilitiesChanged?.Invoke(this, EventArgs.Empty);

            await backend.ConnectAsync(profile, cancellationToken).ConfigureAwait(false);
            SelfProfile = await backend.GetSelfProfileAsync(cancellationToken).ConfigureAwait(false);

            var actualScope = !string.IsNullOrWhiteSpace(SelfProfile?.UserId)
                ? SelfProfile.UserId.Trim()
                : initialScope;

            if (!string.Equals(_loadedAccountScope, actualScope, StringComparison.Ordinal))
            {
                var currentSelf = SelfProfile;
                ClearInMemorySessionData();
                SelfProfile = currentSelf;
                ApplyRepositoryScope(actualScope);
                await LoadCachedStateAsync(cancellationToken).ConfigureAwait(false);
            }

            if (_settings != null && prefs != null && !string.Equals(prefs.LastAccountId, actualScope, StringComparison.Ordinal))
            {
                prefs.LastAccountId = actualScope;
                try { await _settings.SavePreferencesAsync(prefs, cancellationToken).ConfigureAwait(false); } catch { }
            }

            SelfProfileUpdated?.Invoke(this, EventArgs.Empty);

            await RefreshDirectoryAsync(cancellationToken).ConfigureAwait(false);
            await RefreshRecentConversationsAsync(cancellationToken).ConfigureAwait(false);
        }

        private void ApplyRepositoryScope(string scopeKey)
        {
            _loadedAccountScope = scopeKey;
            if (_repository is IScopedChatRepository scoped)
            {
                scoped.SetAccountScope(scopeKey);
            }
        }

        private static string BuildServerScopeKey(ServerProfile profile)
        {
            var raw = $"{profile?.Protocol}_{profile?.ServerUrl?.Trim()}";
            unchecked
            {
                var hash = 23;
                foreach (var ch in raw) hash = hash * 31 + ch;
                return $"srv_{(uint)hash:x8}";
            }
        }

        private void ClearInMemorySessionData()
        {
            lock (_syncRoot)
            {
                _conversations.Clear();
                _messagesByChat.Clear();
                _messageIdsByChat.Clear();
                _contactsById.Clear();
                _groupsById.Clear();
                _dirtyMessageChats.Clear();
                _dirtyConversations = false;
                ActiveConversation = null;
                SelfProfile = null;
            }
            ConversationsChanged?.Invoke(this, EventArgs.Empty);
            DirectoryUpdated?.Invoke(this, EventArgs.Empty);
        }

        public async Task DisconnectAsync()
        {
            var backend = _backend;
            _backend = null;
            if (backend != null)
            {
                backend.ConnectionStateChanged -= OnBackendConnectionChanged;
                backend.MessageReceived -= OnBackendMessageReceived;
                backend.MessageRecalled -= OnBackendMessageRecalled;
                if (backend is Anna.Core.Backends.AnnaHub.AnnaHubBackend hubUnsub)
                {
                    hubUnsub.MessageUpdated -= OnBackendMessageUpdated;
                    hubUnsub.ChatRead -= OnBackendChatRead;
                }
                try { await backend.DisconnectAsync().ConfigureAwait(false); } catch { }
                try { backend.Dispose(); } catch { }
            }
        }

        public void SetActiveConversation(ConversationKey? key)
        {
            ConversationSummary clearedConv = null;
            lock (_syncRoot)
            {
                ActiveConversation = key;
                if (key.HasValue && _conversations.TryGetValue(key.Value, out var summary) && summary.UnreadCount > 0)
                {
                    summary.UnreadCount = 0;
                    clearedConv = summary;
                }
            }

            if (clearedConv != null)
            {
                ConversationsChanged?.Invoke(this, EventArgs.Empty);
                SchedulePersistence(clearedConv.Key);
                _ = MarkRemoteReadSafeAsync(clearedConv);
            }
        }

        public IList<ConversationSummary> GetConversationsSnapshot()
        {
            lock (_syncRoot)
            {
                return _conversations.Values
                    .OrderByDescending(c => c.IsPinned)
                    .ThenByDescending(c => c.LastMessageTime)
                    .Select(c => c.Clone(suppressNotifications: false))
                    .ToList();
            }
        }

        public IList<UnifiedMessage> GetMessagesSnapshot(ConversationKey key)
        {
            lock (_syncRoot)
            {
                if (!_messagesByChat.TryGetValue(key, out var list))
                {
                    return new List<UnifiedMessage>();
                }
                if (key.Type == ConversationType.Private &&
                    _conversations.TryGetValue(key, out var conv) &&
                    !string.IsNullOrEmpty(conv.AvatarUrl))
                {
                    foreach (var m in list)
                    {
                        if (!m.IsFromSelf && string.IsNullOrEmpty(m.SenderAvatarUrl))
                        {
                            m.SenderAvatarUrl = conv.AvatarUrl;
                        }
                    }
                }
                return list.OrderBy(m => m.Timestamp).ThenBy(m => m.Sequence).ToList();
            }
        }

        public UnifiedMessage TryGetMessage(ConversationKey key, string messageId)
        {
            if (!key.IsValid || string.IsNullOrEmpty(messageId)) return null;
            lock (_syncRoot)
            {
                if (_messagesByChat.TryGetValue(key, out var list))
                {
                    return list.FirstOrDefault(m => string.Equals(m.MessageId, messageId, StringComparison.Ordinal));
                }
                return null;
            }
        }

        public async Task<UnifiedMessage> ResolveMessageAsync(
            ConversationKey key,
            string messageId,
            CancellationToken cancellationToken = default(CancellationToken),
            bool forceRemote = false)
        {
            if (!forceRemote)
            {
                var local = TryGetMessage(key, messageId);
                if (local != null) return local;
            }

            var backend = ResolveBackendFor(key, out var targetKey);
            if (backend == null || string.IsNullOrEmpty(messageId)) return null;
            var resolved = await backend.GetMessageAsync(targetKey, messageId, cancellationToken).ConfigureAwait(false);
            if (resolved != null && !IsHubMode && IsTeamsKey(key))
            {
                resolved.Conversation = ToTeamsKey(resolved.Conversation);
            }
            return resolved;
        }

        public IList<ContactInfo> GetContactsSnapshot()
        {
            lock (_syncRoot)
            {
                return _contactsById.Values.OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
            }
        }

        public IList<GroupInfo> GetGroupsSnapshot()
        {
            lock (_syncRoot)
            {
                return _groupsById.Values.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
            }
        }

        public ConversationSummary GetOrCreateConversation(ConversationKey key, string fallbackTitle = null)
        {
            lock (_syncRoot)
            {
                if (_conversations.TryGetValue(key, out var existing))
                {
                    return existing.Clone(suppressNotifications: false);
                }

                var title = !string.IsNullOrEmpty(fallbackTitle) ? fallbackTitle : ResolveDisplayTitleLocked(key);
                var created = new ConversationSummary
                {
                    SuppressNotifications = true,
                    Key = key,
                    Title = title,
                    AvatarUrl = BuildAvatarUrl(key),
                    LastMessageTime = DateTimeOffset.UtcNow,
                    IsMuted = key.Type == ConversationType.Group && _muteAllGroupsByDefault
                };
                _conversations[key] = created;
                return created.Clone(suppressNotifications: false);
            }
        }

        public async Task RefreshDirectoryAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            var backend = _backend;
            if (backend == null) return;

            var friends = await backend.GetFriendsAsync(false, cancellationToken).ConfigureAwait(false);
            var groups = await backend.GetGroupsAsync(false, cancellationToken).ConfigureAwait(false);

            lock (_syncRoot)
            {
                if (friends != null && friends.Count > 0)
                {
                    foreach (var k in _contactsById.Keys.Where(id => !id.StartsWith(TeamsPeerPrefix, StringComparison.Ordinal)).ToList())
                    {
                        _contactsById.Remove(k);
                    }
                    foreach (var f in friends) _contactsById[f.UserId] = f;
                }

                if (groups != null && groups.Count > 0)
                {
                    foreach (var k in _groupsById.Keys.Where(id => !id.StartsWith(TeamsPeerPrefix, StringComparison.Ordinal)).ToList())
                    {
                        _groupsById.Remove(k);
                    }
                    foreach (var g in groups) _groupsById[g.GroupId] = g;
                }

                foreach (var conv in _conversations.Values)
                {
                    var resolved = ResolveDisplayTitleLocked(conv.Key);
                    if (!string.IsNullOrEmpty(resolved) && resolved != conv.Key.PeerId)
                    {
                        conv.Title = resolved;
                    }
                    var resolvedAvatar = ResolveAvatarUrlLocked(conv.Key);
                    if (!string.IsNullOrEmpty(resolvedAvatar))
                    {
                        conv.AvatarUrl = resolvedAvatar;
                    }
                }
            }

            if (friends != null && friends.Count > 0)
            {
                await _repository.SaveContactsAsync(friends, cancellationToken).ConfigureAwait(false);
            }
            if (groups != null && groups.Count > 0)
            {
                await _repository.SaveGroupsAsync(groups, cancellationToken).ConfigureAwait(false);
            }
            DirectoryUpdated?.Invoke(this, EventArgs.Empty);
            ConversationsChanged?.Invoke(this, EventArgs.Empty);
        }

        public async Task RefreshRecentConversationsAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            var backend = _backend;
            if (backend == null) return;

            var prevRecent = backend.Capabilities.SupportsRecentContacts;
            var recents = await backend.GetRecentConversationsAsync(IsHubMode ? 200 : 50, cancellationToken).ConfigureAwait(false);
            if (prevRecent != backend.Capabilities.SupportsRecentContacts)
            {
                CapabilitiesChanged?.Invoke(this, EventArgs.Empty);
            }
            if (recents.Count == 0)
            {
                ConversationsChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            lock (_syncRoot)
            {
                foreach (var item in recents)
                {
                    if (_conversations.TryGetValue(item.Key, out var existing))
                    {
                        existing.Title = string.IsNullOrEmpty(item.Title) ? existing.Title : item.Title;
                        if (!string.IsNullOrEmpty(item.AvatarUrl))
                        {
                            existing.AvatarUrl = item.AvatarUrl;
                        }
                        else if (string.IsNullOrEmpty(existing.AvatarUrl))
                        {
                            var dirAvatar = ResolveAvatarUrlLocked(item.Key);
                            if (!string.IsNullOrEmpty(dirAvatar)) existing.AvatarUrl = dirAvatar;
                        }
                        if (string.IsNullOrEmpty(existing.PlatformCode))
                        {
                            existing.PlatformCode = !string.IsNullOrEmpty(item.PlatformCode)
                                ? item.PlatformCode
                                : ExtractPlatformCode(item.Key.PeerId);
                        }
                        if (item.LastMessageTime >= existing.LastMessageTime)
                        {
                            existing.LastMessagePreview = SegmentPreviewFormatter.ToSingleLinePreview(item.LastMessagePreview);
                            existing.LastMessageTime = item.LastMessageTime;
                            existing.LastMessageId = item.LastMessageId;
                        }
                        if (IsHubMode && !(ActiveConversation == item.Key && !_isInBackground))
                        {
                            existing.UnreadCount = item.UnreadCount;
                        }
                    }
                    else
                    {
                        if (string.IsNullOrEmpty(item.Title) || item.Title == item.Key.PeerId)
                        {
                            item.Title = ResolveDisplayTitleLocked(item.Key);
                        }
                        if (string.IsNullOrEmpty(item.AvatarUrl))
                        {
                            var dirAvatar = ResolveAvatarUrlLocked(item.Key);
                            if (!string.IsNullOrEmpty(dirAvatar)) item.AvatarUrl = dirAvatar;
                        }
                        if (item.Key.Type == ConversationType.Group && _muteAllGroupsByDefault)
                        {
                            item.IsMuted = true;
                        }
                        item.SuppressNotifications = true;
                        item.LastMessagePreview = SegmentPreviewFormatter.ToSingleLinePreview(item.LastMessagePreview);
                        _conversations[item.Key] = item;
                    }
                }
            }

            await PersistConversationsAsync().ConfigureAwait(false);
            ConversationsChanged?.Invoke(this, EventArgs.Empty);
        }

        public async Task<HistoryPage> LoadMoreHistoryAsync(
            ConversationKey key,
            string cursor = null,
            int count = 20,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var cached = string.IsNullOrEmpty(cursor)
                ? await _repository.LoadMessagesAsync(key, Math.Max(count, 50), cancellationToken).ConfigureAwait(false)
                : (IList<UnifiedMessage>)new List<UnifiedMessage>();
            if (cached.Count > 0)
            {
                MergeMessages(key, cached);
            }

            var backend = ResolveBackendFor(key, out var targetKey);
            if (backend == null || !backend.Capabilities.SupportsRemoteHistory)
            {
                return new HistoryPage { Messages = cached, HasMore = false };
            }

            var page = await backend.GetHistoryAsync(targetKey, cursor, count, cancellationToken).ConfigureAwait(false);
            if (page.Messages.Count > 0)
            {
                if (IsTeamsKey(key))
                {
                    foreach (var m in page.Messages)
                    {
                        m.Conversation = key;
                        m.SenderAvatarUrl = string.Empty;
                    }
                }
                MergeMessages(key, page.Messages);
                await PersistMessagesAsync(key).ConfigureAwait(false);
            }
            return page;
        }

        public async Task<UnifiedMessage> SendMessageAsync(
            ConversationKey key,
            IList<UnifiedSegment> segments,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var tempId = $"local_{Guid.NewGuid():N}";
            var selfId = SelfProfile?.UserId ?? string.Empty;
            var selfName = SelfProfile?.Nickname ?? "Me";

            var optimistic = new UnifiedMessage
            {
                MessageId = tempId,
                Sequence = 0,
                Conversation = key,
                SenderId = selfId,
                SenderName = selfName,
                SenderAvatarUrl = (!IsHubMode && IsTeamsKey(key)) ? string.Empty : (SelfProfile?.AvatarUrl ?? string.Empty),
                IsFromSelf = true,
                Timestamp = DateTimeOffset.UtcNow,
                SendState = MessageSendState.Sending,
                Segments = segments,
                FallbackText = SegmentPreviewFormatter.BuildPreviewText(segments)
            };

            UpsertMessage(optimistic, incrementUnread: false, isLiveMessage: true);
            MessageAdded?.Invoke(this, optimistic);
            ConversationsChanged?.Invoke(this, EventArgs.Empty);

            var backend = ResolveBackendFor(key, out var targetKey);
            if (backend == null)
            {
                optimistic.SendState = MessageSendState.Failed;
                MessageUpdated?.Invoke(this, optimistic);
                return optimistic;
            }

            SendMessageResult result;
            try
            {
                result = await backend.SendMessageAsync(targetKey, segments, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                optimistic.SendState = MessageSendState.Failed;
                MessageUpdated?.Invoke(this, optimistic);
                throw;
            }
            if (result.Success)
            {
                var duplicateRemoved = false;
                lock (_syncRoot)
                {
                    if (_messageIdsByChat.TryGetValue(key, out var idSet))
                    {
                        idSet.Remove(tempId);
                        if (!string.IsNullOrEmpty(result.MessageId))
                        {
                            // Remove duplicate if echo/message_sent arrived concurrently before HTTP/API returned.
                            if (idSet.Contains(result.MessageId) && _messagesByChat.TryGetValue(key, out var list))
                            {
                                duplicateRemoved = list.Remove(optimistic);
                            }
                            else
                            {
                                idSet.Add(result.MessageId);
                                optimistic.MessageId = result.MessageId;
                            }
                        }
                    }
                    if (!duplicateRemoved)
                    {
                        optimistic.Sequence = result.Sequence;
                        optimistic.SendState = MessageSendState.Sent;
                        if (result.Timestamp != default(DateTimeOffset))
                        {
                            optimistic.Timestamp = result.Timestamp;
                        }
                        if (IsTeamsKey(key) && result.Segments != null && result.Segments.Count > 0)
                        {
                            optimistic.Segments = result.Segments;
                            optimistic.FallbackText = SegmentPreviewFormatter.BuildPreviewText(result.Segments);
                        }
                    }
                }
                if (duplicateRemoved)
                {
                    MessageRemoved?.Invoke(this, new MessageRemovedNotice { Conversation = key, MessageId = tempId });
                }
                else
                {
                    if (IsTeamsKey(key) && result.Segments != null && result.Segments.Count > 0)
                    {
                        MessageUpdated?.Invoke(this, optimistic);
                    }
                    if (!string.IsNullOrEmpty(result.MessageId) && HasInlineBase64Media(optimistic))
                    {
                        await HydrateSentMediaMetadataAsync(backend, key, optimistic, result.MessageId, cancellationToken).ConfigureAwait(false);
                    }
                }
                await PersistMessagesAsync(key).ConfigureAwait(false);
            }
            else
            {
                optimistic.SendState = MessageSendState.Failed;
                MessageUpdated?.Invoke(this, optimistic);
            }

            return optimistic;
        }

        private static bool HasInlineBase64Media(UnifiedMessage msg)
        {
            if (msg?.Segments == null) return false;
            foreach (var seg in msg.Segments)
            {
                if (seg is ImageSegment img && !string.IsNullOrEmpty(img.Base64Data)) return true;
                if (seg is AudioSegment aud && !string.IsNullOrEmpty(aud.Base64Data)) return true;
            }
            return false;
        }

        private static async Task HydrateSentMediaMetadataAsync(
            IChatBackend backend,
            ConversationKey key,
            UnifiedMessage optimistic,
            string messageId,
            CancellationToken cancellationToken)
        {
            if (backend == null || optimistic == null || string.IsNullOrEmpty(messageId)) return;
            try
            {
                var remote = await backend.GetMessageAsync(key, messageId, cancellationToken).ConfigureAwait(false);
                if (remote?.Segments == null) return;

                var localImg = optimistic.Segments.OfType<ImageSegment>().FirstOrDefault();
                var remoteImg = remote.Segments.OfType<ImageSegment>().FirstOrDefault();
                if (localImg != null && remoteImg != null)
                {
                    if (!string.IsNullOrEmpty(remoteImg.ResourceId)) localImg.ResourceId = remoteImg.ResourceId;
                    if (!string.IsNullOrEmpty(remoteImg.Url)) localImg.Url = remoteImg.Url;
                    if (!string.IsNullOrEmpty(remoteImg.FileName)) localImg.FileName = remoteImg.FileName;
                    if (remoteImg.Width > 0) localImg.Width = remoteImg.Width;
                    if (remoteImg.Height > 0) localImg.Height = remoteImg.Height;
                    if (!string.IsNullOrEmpty(localImg.Url) || !string.IsNullOrEmpty(localImg.ResourceId))
                    {
                        localImg.Base64Data = null;
                    }
                }

                var localAud = optimistic.Segments.OfType<AudioSegment>().FirstOrDefault();
                var remoteAud = remote.Segments.OfType<AudioSegment>().FirstOrDefault();
                if (localAud != null && remoteAud != null)
                {
                    if (!string.IsNullOrEmpty(remoteAud.ResourceId)) localAud.ResourceId = remoteAud.ResourceId;
                    if (!string.IsNullOrEmpty(remoteAud.Url)) localAud.Url = remoteAud.Url;
                    if (remoteAud.DurationSeconds > 0 && localAud.DurationSeconds <= 0)
                    {
                        localAud.DurationSeconds = remoteAud.DurationSeconds;
                    }
                    if (!string.IsNullOrEmpty(localAud.Url) || !string.IsNullOrEmpty(localAud.ResourceId))
                    {
                        localAud.Base64Data = null;
                    }
                }
            }
            catch
            {
            }
        }

        public async Task<bool> RecallMessageAsync(ConversationKey key, string messageId, CancellationToken cancellationToken = default(CancellationToken))
        {
            var backend = ResolveBackendFor(key, out var targetKey);
            if (backend == null || !backend.Capabilities.SupportsRecallMessage) return false;

            var ok = await backend.RecallMessageAsync(targetKey, messageId, cancellationToken).ConfigureAwait(false);
            if (ok)
            {
                ApplyMessageRecall(new MessageRecalledNotice
                {
                    Conversation = key,
                    MessageId = messageId,
                    OperatorId = SelfProfile?.UserId ?? string.Empty
                });
            }
            return ok;
        }

        public Task<string> ResolveMediaUrlAsync(string resourceId, CancellationToken cancellationToken = default(CancellationToken))
        {
            var backend = _backend;
            if (backend == null) return Task.FromResult<string>(null);
            return backend.ResolveMediaUrlAsync(resourceId, cancellationToken);
        }

        /// <summary>
        /// Adds the AnnaHub user credential (<c>access_token</c>) to a same-origin Hub media URL
        /// that may have come from persisted message history, a media cache or a segment that was
        /// mapped before the token was available. Third-party hosts, non-media URLs and every
        /// non-Hub backend are returned unchanged.
        /// </summary>
        public string EnsureMediaUrlAuth(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return url;
            var backend = _backend;
            if (backend is AnnaHubBackend hub)
            {
                return hub.EnsureMediaUrlAuth(url);
            }
            return url;
        }

        public async Task<IList<string>> GetCustomStickersAsync(int count = 48, CancellationToken cancellationToken = default(CancellationToken))
        {
            var backend = _backend;
            if (backend == null || !backend.Capabilities.SupportsCustomStickers)
            {
                return new List<string>();
            }

            var prevSupport = backend.Capabilities.SupportsCustomStickers;
            var result = await backend.GetCustomStickersAsync(count, cancellationToken).ConfigureAwait(false);
            if (prevSupport != backend.Capabilities.SupportsCustomStickers)
            {
                CapabilitiesChanged?.Invoke(this, EventArgs.Empty);
            }
            return result ?? new List<string>();
        }

        public Task<IList<UnifiedMessage>> GetForwardMessagesAsync(string forwardId, CancellationToken cancellationToken = default(CancellationToken))
        {
            var backend = _backend;
            if (backend == null || string.IsNullOrEmpty(forwardId))
            {
                IList<UnifiedMessage> empty = new List<UnifiedMessage>();
                return Task.FromResult(empty);
            }
            return backend.GetForwardMessagesAsync(forwardId, cancellationToken);
        }

        public Task<string> ResolveFileUrlAsync(ConversationKey key, FileSegment file, CancellationToken cancellationToken = default(CancellationToken))
        {
            var backend = _backend;
            if (backend == null || file == null) return Task.FromResult<string>(null);
            return backend.ResolveFileUrlAsync(key, file, cancellationToken);
        }

        public async Task<UnifiedMessage> UploadFileAsync(
            ConversationKey key,
            string fileName,
            string base64Data,
            long fileSizeBytes,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var fileSeg = new FileSegment
            {
                FileName = fileName ?? "file",
                FileSizeBytes = fileSizeBytes
            };
            var segments = new List<UnifiedSegment> { fileSeg };
            var tempId = $"local_{Guid.NewGuid():N}";
            var optimistic = new UnifiedMessage
            {
                MessageId = tempId,
                Conversation = key,
                SenderId = SelfProfile?.UserId ?? string.Empty,
                SenderName = SelfProfile?.Nickname ?? "Me",
                SenderAvatarUrl = SelfProfile?.AvatarUrl ?? string.Empty,
                IsFromSelf = true,
                Timestamp = DateTimeOffset.UtcNow,
                SendState = MessageSendState.Sending,
                Segments = segments,
                FallbackText = SegmentPreviewFormatter.BuildPreviewText(segments)
            };

            UpsertMessage(optimistic, incrementUnread: false, isLiveMessage: true);
            MessageAdded?.Invoke(this, optimistic);
            ConversationsChanged?.Invoke(this, EventArgs.Empty);

            var backend = ResolveBackendFor(key, out var targetKey);
            if (backend == null)
            {
                optimistic.SendState = MessageSendState.Failed;
                MessageUpdated?.Invoke(this, optimistic);
                return optimistic;
            }

            SendMessageResult result;
            try
            {
                result = await backend.UploadFileAsync(targetKey, fileName, base64Data, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                optimistic.SendState = MessageSendState.Failed;
                MessageUpdated?.Invoke(this, optimistic);
                throw;
            }

            if (result.Success)
            {
                var duplicateRemoved = false;
                lock (_syncRoot)
                {
                    if (_messageIdsByChat.TryGetValue(key, out var idSet))
                    {
                        idSet.Remove(tempId);
                        if (!string.IsNullOrEmpty(result.MessageId))
                        {
                            if (idSet.Contains(result.MessageId) && _messagesByChat.TryGetValue(key, out var list))
                            {
                                duplicateRemoved = list.Remove(optimistic);
                            }
                            else
                            {
                                idSet.Add(result.MessageId);
                                optimistic.MessageId = result.MessageId;
                            }
                        }
                    }
                    if (!duplicateRemoved)
                    {
                        optimistic.Sequence = result.Sequence;
                        optimistic.SendState = MessageSendState.Sent;
                        if (result.Timestamp != default(DateTimeOffset))
                        {
                            optimistic.Timestamp = result.Timestamp;
                        }
                        if (result.Segments != null && result.Segments.Count > 0)
                        {
                            optimistic.Segments = result.Segments;
                            optimistic.FallbackText = SegmentPreviewFormatter.BuildPreviewText(result.Segments);
                        }
                    }
                }
                if (duplicateRemoved)
                {
                    MessageRemoved?.Invoke(this, new MessageRemovedNotice { Conversation = key, MessageId = tempId });
                }
                else
                {
                    MessageUpdated?.Invoke(this, optimistic);
                }
                await PersistMessagesAsync(key).ConfigureAwait(false);
            }
            else
            {
                optimistic.SendState = MessageSendState.Failed;
                MessageUpdated?.Invoke(this, optimistic);
            }
            return optimistic;
        }

        public void TogglePin(ConversationKey key)
        {
            lock (_syncRoot)
            {
                if (_conversations.TryGetValue(key, out var conv))
                {
                    conv.IsPinned = !conv.IsPinned;
                }
            }
            _ = PersistConversationsAsync();
            ConversationsChanged?.Invoke(this, EventArgs.Empty);
        }

        public void ToggleMute(ConversationKey key)
        {
            lock (_syncRoot)
            {
                if (_conversations.TryGetValue(key, out var conv))
                {
                    conv.IsMuted = !conv.IsMuted;
                }
            }
            _ = PersistConversationsAsync();
            ConversationsChanged?.Invoke(this, EventArgs.Empty);
        }

        public async Task LoadCachedStateAsync(CancellationToken ct = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(_loadedAccountScope) && _settings != null)
            {
                try
                {
                    var prefs = await _settings.GetPreferencesAsync(ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(prefs?.LastAccountId))
                    {
                        ApplyRepositoryScope(prefs.LastAccountId.Trim());
                    }
                }
                catch
                {
                }
            }

            var convs = await _repository.LoadConversationsAsync(ct).ConfigureAwait(false);
            var contacts = await _repository.LoadContactsAsync(ct).ConfigureAwait(false);
            var groups = await _repository.LoadGroupsAsync(ct).ConfigureAwait(false);

            lock (_syncRoot)
            {
                foreach (var c in convs)
                {
                    c.SuppressNotifications = true;
                    c.LastMessagePreview = SegmentPreviewFormatter.ToSingleLinePreview(c.LastMessagePreview);
                    if (!IsHubMode && IsTeamsKey(c.Key))
                    {
                        c.AvatarUrl = string.Empty;
                    }
                    if (c.Key.Type == ConversationType.Group && _muteAllGroupsByDefault)
                    {
                        c.IsMuted = true;
                    }
                    _conversations[c.Key] = c;
                }
                foreach (var f in contacts) _contactsById[f.UserId] = f;
                foreach (var g in groups) _groupsById[g.GroupId] = g;
            }

            ConversationsChanged?.Invoke(this, EventArgs.Empty);
            DirectoryUpdated?.Invoke(this, EventArgs.Empty);
        }

        private void OnBackendConnectionChanged(object sender, ConnectionChangedNotice notice)
        {
            LastConnectionReason = notice?.Reason;
            ConnectionStateChanged?.Invoke(this, notice);
        }

        private void OnBackendMessageReceived(object sender, UnifiedMessage message)
        {
            var isNew = UpsertMessage(message, incrementUnread: ShouldIncrementUnread(message), isLiveMessage: true);
            if (!isNew) return;

            MessageAdded?.Invoke(this, message);
            ConversationsChanged?.Invoke(this, EventArgs.Empty);
            SchedulePersistence(message.Conversation);

            if (!message.IsFromSelf && _enableNotifications && ShouldIncrementUnread(message) && _notifications != null)
            {
                ConversationSummary summary = null;
                lock (_syncRoot)
                {
                    if (_conversations.TryGetValue(message.Conversation, out var raw))
                    {
                        summary = raw.Clone(suppressNotifications: true);
                    }
                }
                if (summary != null && !summary.IsMuted)
                {
                    _notifications.ShowMessageNotification(summary, message);
                }
            }
        }

        private void OnBackendChatRead(object sender, ConversationKey key)
        {
            bool changed = false;
            lock (_syncRoot)
            {
                if (_conversations.TryGetValue(key, out var summary) && summary.UnreadCount != 0)
                {
                    summary.UnreadCount = 0;
                    changed = true;
                }
            }
            if (changed)
            {
                ConversationsChanged?.Invoke(this, EventArgs.Empty);
                SchedulePersistence(key);
            }
        }

        private void OnBackendMessageUpdated(object sender, UnifiedMessage message)
        {
            if (message == null || string.IsNullOrEmpty(message.MessageId)) return;
            UnifiedMessage existing = null;
            lock (_syncRoot)
            {
                if (_messagesByChat.TryGetValue(message.Conversation, out var list))
                {
                    existing = list.FirstOrDefault(m => string.Equals(m.MessageId, message.MessageId, StringComparison.Ordinal));
                    if (existing != null)
                    {
                        existing.IsFromSelf = message.IsFromSelf;
                        if (!string.IsNullOrEmpty(message.SenderId)) existing.SenderId = message.SenderId;
                        if (!string.IsNullOrEmpty(message.SenderName)) existing.SenderName = message.SenderName;
                        if ((IsHubMode || !IsTeamsKey(message.Conversation)) && !string.IsNullOrEmpty(message.SenderAvatarUrl))
                        {
                            existing.SenderAvatarUrl = message.SenderAvatarUrl;
                        }
                        if (message.Segments != null && message.Segments.Count > 0) existing.Segments = message.Segments;
                        existing.FallbackText = message.FallbackText;
                        if (_conversations.TryGetValue(message.Conversation, out var summary))
                        {
                            if (!existing.IsFromSelf &&
                                message.Conversation.Type == ConversationType.Private &&
                                string.IsNullOrEmpty(existing.SenderAvatarUrl) &&
                                !string.IsNullOrEmpty(summary.AvatarUrl))
                            {
                                existing.SenderAvatarUrl = summary.AvatarUrl;
                            }
                            if (string.Equals(summary.LastMessageId, existing.MessageId, StringComparison.Ordinal))
                            {
                                summary.LastMessagePreview = existing.GetPreviewText();
                            }
                        }
                    }
                }
            }

            if (existing != null)
            {
                MessageUpdated?.Invoke(this, existing);
                ConversationsChanged?.Invoke(this, EventArgs.Empty);
                SchedulePersistence(message.Conversation);
            }
            else
            {
                OnBackendMessageReceived(sender, message);
            }
        }

        private void OnBackendMessageRecalled(object sender, MessageRecalledNotice notice)
        {
            ApplyMessageRecall(notice);
        }

        private void ApplyMessageRecall(MessageRecalledNotice notice)
        {
            lock (_syncRoot)
            {
                if (_messagesByChat.TryGetValue(notice.Conversation, out var list))
                {
                    var target = list.FirstOrDefault(m => string.Equals(m.MessageId, notice.MessageId, StringComparison.Ordinal));
                    if (target != null)
                    {
                        target.SendState = MessageSendState.Recalled;
                    }
                }
            }
            MessageRecalled?.Invoke(this, notice);
        }

        private bool ShouldIncrementUnread(UnifiedMessage message)
        {
            if (message.IsFromSelf) return false;
            if (_isInBackground) return true;
            return !ActiveConversation.HasValue || ActiveConversation.Value != message.Conversation;
        }

        private void MergeMessages(ConversationKey key, IList<UnifiedMessage> incoming)
        {
            List<UnifiedMessage> refreshed = null;
            lock (_syncRoot)
            {
                foreach (var msg in incoming)
                {
                    UpsertMessageLocked(msg, incrementUnread: false, isLiveMessage: false, out var updated);
                    if (updated != null)
                    {
                        if (refreshed == null) refreshed = new List<UnifiedMessage>();
                        refreshed.Add(updated);
                    }
                }
            }
            if (refreshed != null)
            {
                foreach (var msg in refreshed)
                {
                    MessageUpdated?.Invoke(this, msg);
                }
            }
        }

        private bool UpsertMessage(UnifiedMessage message, bool incrementUnread, bool isLiveMessage = false)
        {
            bool isNew;
            UnifiedMessage updated;
            lock (_syncRoot)
            {
                isNew = UpsertMessageLocked(message, incrementUnread, isLiveMessage, out updated);
            }
            if (updated != null)
            {
                MessageUpdated?.Invoke(this, updated);
            }
            return isNew;
        }

        private bool UpsertMessageLocked(UnifiedMessage message, bool incrementUnread, bool isLiveMessage, out UnifiedMessage updatedMessage)
        {
            updatedMessage = null;
            var key = message.Conversation;
            if (!IsHubMode && IsTeamsKey(key))
            {
                message.SenderAvatarUrl = string.Empty;
            }
            if (!message.IsFromSelf &&
                key.Type == ConversationType.Private &&
                string.IsNullOrEmpty(message.SenderAvatarUrl) &&
                _conversations.TryGetValue(key, out var existingConv) &&
                !string.IsNullOrEmpty(existingConv.AvatarUrl))
            {
                message.SenderAvatarUrl = existingConv.AvatarUrl;
            }
            if (!_messagesByChat.TryGetValue(key, out var list))
            {
                list = new List<UnifiedMessage>();
                _messagesByChat[key] = list;
            }

            if (!_messageIdsByChat.TryGetValue(key, out var idSet))
            {
                idSet = new HashSet<string>(StringComparer.Ordinal);
                _messageIdsByChat[key] = idSet;
            }

            if (!string.IsNullOrEmpty(message.MessageId) && !idSet.Add(message.MessageId))
            {
                if (IsTeamsKey(key))
                {
                    var existing = list.FirstOrDefault(m => string.Equals(m.MessageId, message.MessageId, StringComparison.Ordinal));
                    if (existing != null &&
                        (existing.IsFromSelf != message.IsFromSelf ||
                         !string.Equals(existing.FallbackText, message.FallbackText, StringComparison.Ordinal) ||
                         !string.Equals(existing.SenderName, message.SenderName, StringComparison.Ordinal) ||
                         (!string.IsNullOrEmpty(message.SenderAvatarUrl) && !string.Equals(existing.SenderAvatarUrl, message.SenderAvatarUrl, StringComparison.Ordinal))))
                    {
                        existing.IsFromSelf = message.IsFromSelf;
                        existing.SenderId = message.SenderId;
                        existing.SenderName = message.SenderName;
                        if (!IsHubMode)
                        {
                            existing.SenderAvatarUrl = string.Empty;
                        }
                        else if (!string.IsNullOrEmpty(message.SenderAvatarUrl))
                        {
                            existing.SenderAvatarUrl = message.SenderAvatarUrl;
                        }
                        existing.Segments = message.Segments;
                        existing.FallbackText = message.FallbackText;
                        updatedMessage = existing;
                    }
                }
                return false;
            }

            if (IsTeamsKey(key) && message.IsFromSelf)
            {
                var incomingText = (message.GetPreviewText() ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(incomingText))
                {
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        var prev = list[i];
                        if (!prev.IsFromSelf) continue;
                        if (Math.Abs((message.Timestamp - prev.Timestamp).TotalSeconds) > 600) continue;
                        var prevText = (prev.GetPreviewText() ?? string.Empty).Trim();
                        if (string.Equals(prevText, incomingText, StringComparison.Ordinal))
                        {
                            if (!string.IsNullOrEmpty(message.MessageId))
                            {
                                if (!string.IsNullOrEmpty(prev.MessageId)) idSet.Remove(prev.MessageId);
                                idSet.Add(message.MessageId);
                                prev.MessageId = message.MessageId;
                            }
                            if (message.Sequence > 0) prev.Sequence = message.Sequence;
                            if (message.Timestamp > prev.Timestamp) prev.Timestamp = message.Timestamp;
                            prev.SendState = MessageSendState.Sent;
                            updatedMessage = prev;
                            return false;
                        }
                    }
                }
            }

            list.Add(message);

            if (!_conversations.TryGetValue(key, out var summary))
            {
                summary = new ConversationSummary
                {
                    SuppressNotifications = true,
                    Key = key,
                    Title = ResolveDisplayTitleLocked(key, message.SenderName),
                    AvatarUrl = BuildAvatarUrl(key),
                    IsMuted = key.Type == ConversationType.Group && _muteAllGroupsByDefault,
                    PlatformCode = ExtractPlatformCode(key.PeerId)
                };
                _conversations[key] = summary;
            }
            else if (string.IsNullOrEmpty(summary.PlatformCode))
            {
                summary.PlatformCode = ExtractPlatformCode(key.PeerId);
            }

            if (isLiveMessage || message.Timestamp >= summary.LastMessageTime)
            {
                summary.LastMessagePreview = SegmentPreviewFormatter.ToSingleLinePreview(message.GetPreviewText());
                if (message.Timestamp >= summary.LastMessageTime)
                {
                    summary.LastMessageTime = message.Timestamp;
                }
                else if (isLiveMessage)
                {
                    var now = DateTimeOffset.UtcNow;
                    summary.LastMessageTime = now > summary.LastMessageTime ? now : summary.LastMessageTime.AddMilliseconds(1);
                }
                summary.LastMessageId = message.MessageId;
            }

            if (incrementUnread)
            {
                summary.UnreadCount++;
            }

            if (isLiveMessage && list.Count > MaxStoredMessagesPerChat)
            {
                var removeCount = list.Count - StoredMessagesTrimTarget;
                list.RemoveRange(0, removeCount);
                if (idSet.Count > MaxStoredMessagesPerChat * 2)
                {
                    idSet.Clear();
                    foreach (var m in list)
                    {
                        if (!string.IsNullOrEmpty(m.MessageId))
                        {
                            idSet.Add(m.MessageId);
                        }
                    }
                }
            }

            return true;
        }

        private string ResolveAvatarUrlLocked(ConversationKey key)
        {
            if (key.Type == ConversationType.Group)
            {
                if (_groupsById.TryGetValue(key.PeerId, out var group) && !string.IsNullOrEmpty(group.AvatarUrl))
                {
                    return group.AvatarUrl;
                }
                return string.Empty;
            }

            if (_contactsById.TryGetValue(key.PeerId, out var contact) && !string.IsNullOrEmpty(contact.AvatarUrl))
            {
                return contact.AvatarUrl;
            }

            return string.Empty;
        }

        private string ResolveDisplayTitleLocked(ConversationKey key, string senderFallback = null)
        {
            if (key.Type == ConversationType.Group)
            {
                if (_groupsById.TryGetValue(key.PeerId, out var group) && !string.IsNullOrEmpty(group.Name))
                {
                    return group.Name;
                }
                return key.PeerId;
            }

            if (_contactsById.TryGetValue(key.PeerId, out var contact))
            {
                return contact.DisplayName;
            }

            if (!string.IsNullOrEmpty(key.PeerId) &&
                key.PeerId.StartsWith("qq:private:", StringComparison.OrdinalIgnoreCase))
            {
                var altId = "qq:" + key.PeerId.Substring("qq:private:".Length);
                if (_contactsById.TryGetValue(altId, out var altContact))
                {
                    return altContact.DisplayName;
                }
            }

            return !string.IsNullOrEmpty(senderFallback) ? senderFallback : key.PeerId;
        }

        private static string ExtractPlatformCode(string peerId)
        {
            if (string.IsNullOrEmpty(peerId)) return string.Empty;
            var idx = peerId.IndexOf(':');
            if (idx <= 0) return string.Empty;
            var prefix = peerId.Substring(0, idx).ToLowerInvariant();
            if (prefix == "qq" || prefix == "teams" || prefix == "whatsapp" || prefix == "line" || prefix == "telegram")
            {
                return prefix;
            }
            return string.Empty;
        }

        private static bool IsTeamsKey(ConversationKey key)
            => !string.IsNullOrEmpty(key.PeerId) && key.PeerId.StartsWith(TeamsPeerPrefix, StringComparison.Ordinal);

        private static ConversationKey ToTeamsKey(ConversationKey raw)
            => IsTeamsKey(raw) ? raw : new ConversationKey(raw.Type, TeamsPeerPrefix + raw.PeerId);

        private static ConversationKey FromTeamsKey(ConversationKey key)
            => IsTeamsKey(key) ? new ConversationKey(key.Type, key.PeerId.Substring(TeamsPeerPrefix.Length)) : key;

        private IChatBackend ResolveBackendFor(ConversationKey key, out ConversationKey targetKey)
        {
            if (!IsHubMode && IsTeamsKey(key))
            {
                targetKey = FromTeamsKey(key);
                return _teamsBackend;
            }
            targetKey = key;
            return _backend;
        }

        public Task RefreshTeamsAsync(CancellationToken cancellationToken = default(CancellationToken))
            => ReconcileTeamsBridgeAsync(forceRefresh: true, cancellationToken: cancellationToken);

        private void OnTeamsBackendStateChanged(object sender, ConnectionChangedNotice notice)
        {
            if (notice == null) return;
            TeamsStatusText = string.IsNullOrEmpty(notice.Reason)
                ? $"Teams: {notice.State}"
                : $"Teams: {notice.State} ({notice.Reason})";
            TeamsStateChanged?.Invoke(this, EventArgs.Empty);
        }

        private async Task ReconcileTeamsBridgeAsync(bool forceRefresh = false, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (_disposed) return;
            await _teamsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_disposed) return;
                if (IsHubMode)
                {
                    await DisconnectTeamsAsync().ConfigureAwait(false);
                    _activeTeamsConfigKey = string.Empty;
                    return;
                }
                if (!_enableTeamsBridge || string.IsNullOrWhiteSpace(_teamsBridgeUrl))
                {
                    await DisconnectTeamsAsync().ConfigureAwait(false);
                    RemoveTeamsEntries();
                    _activeTeamsConfigKey = string.Empty;
                    TeamsStatusText = _enableTeamsBridge ? "Teams: Please enter Bridge URL" : "Teams: Disabled";
                    TeamsStateChanged?.Invoke(this, EventArgs.Empty);
                    return;
                }

                var desiredKey = $"{_teamsBridgeUrl}|{_teamsBridgeToken}";
                var needsReconnect = _teamsBackend == null ||
                                     !string.Equals(_activeTeamsConfigKey, desiredKey, StringComparison.Ordinal) ||
                                     _teamsBackend.ConnectionState == ConnectionState.Disconnected ||
                                     _teamsBackend.ConnectionState == ConnectionState.Faulted;
                if (needsReconnect)
                {
                    await DisconnectTeamsAsync().ConfigureAwait(false);
                    RemoveTeamsEntries();
                    var profile = new ServerProfile
                    {
                        Protocol = BackendProtocol.OneBot11,
                        ServerUrl = _teamsBridgeUrl,
                        AccessToken = _teamsBridgeToken,
                        HeartbeatTimeoutSeconds = 0
                    };
                    var teams = _backendFactory.Create(BackendProtocol.OneBot11);
                    teams.MessageReceived += OnTeamsMessageReceived;
                    teams.ConnectionStateChanged += OnTeamsBackendStateChanged;
                    _teamsBackend = teams;
                    _activeTeamsConfigKey = desiredKey;
                    TeamsStatusText = "Teams: Connecting...";
                    TeamsStateChanged?.Invoke(this, EventArgs.Empty);
                    try
                    {
                        await teams.ConnectAsync(profile, cancellationToken).ConfigureAwait(false);
                        await SyncTeamsDirectoryAndChatsAsync(teams, cancellationToken).ConfigureAwait(false);
                        TeamsStatusText = "Teams: Connected";
                        TeamsStateChanged?.Invoke(this, EventArgs.Empty);
                    }
                    catch (Exception ex)
                    {
                        _activeTeamsConfigKey = string.Empty;
                        TeamsStatusText = $"Teams failed: {ex.Message}";
                        TeamsStateChanged?.Invoke(this, EventArgs.Empty);
                    }
                }
                else if (forceRefresh && _teamsBackend != null)
                {
                    try
                    {
                        await SyncTeamsDirectoryAndChatsAsync(_teamsBackend, cancellationToken).ConfigureAwait(false);
                        TeamsStatusText = "Teams: Connected";
                        TeamsStateChanged?.Invoke(this, EventArgs.Empty);
                    }
                    catch (Exception ex)
                    {
                        TeamsStatusText = $"Teams sync failed: {ex.Message}";
                        TeamsStateChanged?.Invoke(this, EventArgs.Empty);
                    }
                }
            }
            finally
            {
                _teamsLock.Release();
            }
        }

        private async Task DisconnectTeamsAsync()
        {
            var teams = _teamsBackend;
            _teamsBackend = null;
            if (teams != null)
            {
                teams.MessageReceived -= OnTeamsMessageReceived;
                teams.ConnectionStateChanged -= OnTeamsBackendStateChanged;
                try { await teams.DisconnectAsync().ConfigureAwait(false); } catch { }
                try { teams.Dispose(); } catch { }
                TeamsStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private void RemoveTeamsEntries()
        {
            var changed = false;
            lock (_syncRoot)
            {
                foreach (var k in _conversations.Keys.Where(IsTeamsKey).ToList())
                {
                    _conversations.Remove(k);
                    _messagesByChat.Remove(k);
                    _messageIdsByChat.Remove(k);
                    changed = true;
                }
                foreach (var k in _contactsById.Keys.Where(id => id.StartsWith(TeamsPeerPrefix, StringComparison.Ordinal)).ToList())
                {
                    _contactsById.Remove(k);
                    changed = true;
                }
                foreach (var k in _groupsById.Keys.Where(id => id.StartsWith(TeamsPeerPrefix, StringComparison.Ordinal)).ToList())
                {
                    _groupsById.Remove(k);
                    changed = true;
                }
            }
            if (changed)
            {
                DirectoryUpdated?.Invoke(this, EventArgs.Empty);
                ConversationsChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private async Task SyncTeamsDirectoryAndChatsAsync(IChatBackend teams, CancellationToken cancellationToken)
        {
            var friends = await teams.GetFriendsAsync(false, cancellationToken).ConfigureAwait(false);
            var groups = await teams.GetGroupsAsync(false, cancellationToken).ConfigureAwait(false);
            var recents = await teams.GetRecentConversationsAsync(50, cancellationToken).ConfigureAwait(false);

            lock (_syncRoot)
            {
                foreach (var k in _contactsById.Keys.Where(id => id.StartsWith(TeamsPeerPrefix, StringComparison.Ordinal)).ToList())
                {
                    _contactsById.Remove(k);
                }
                foreach (var f in friends)
                {
                    var uid = TeamsPeerPrefix + f.UserId;
                    _contactsById[uid] = new ContactInfo
                    {
                        UserId = uid,
                        Nickname = f.Nickname,
                        Remark = string.IsNullOrEmpty(f.Remark) ? "[Teams] " + f.Nickname : "[Teams] " + f.Remark,
                        CategoryName = "Teams",
                        CategoryOrder = 999
                    };
                }

                foreach (var k in _groupsById.Keys.Where(id => id.StartsWith(TeamsPeerPrefix, StringComparison.Ordinal)).ToList())
                {
                    _groupsById.Remove(k);
                }
                foreach (var g in groups)
                {
                    var gid = TeamsPeerPrefix + g.GroupId;
                    _groupsById[gid] = new GroupInfo
                    {
                        GroupId = gid,
                        Name = "[Teams] " + g.Name
                    };
                }

                foreach (var r in recents)
                {
                    var tKey = ToTeamsKey(r.Key);
                    var title = string.IsNullOrWhiteSpace(r.Title) ? tKey.PeerId : r.Title;
                    if (!title.StartsWith("[Teams]", StringComparison.Ordinal)) title = "[Teams] " + title;
                    if (!_conversations.TryGetValue(tKey, out var existing))
                    {
                        r.Key = tKey;
                        r.Title = title;
                        r.AvatarUrl = string.Empty;
                        r.SuppressNotifications = true;
                        r.LastMessagePreview = SegmentPreviewFormatter.ToSingleLinePreview(r.LastMessagePreview);
                        _conversations[tKey] = r;
                    }
                    else
                    {
                        existing.Title = title;
                        existing.AvatarUrl = string.Empty;
                        if (r.LastMessageTime > existing.LastMessageTime)
                        {
                            existing.LastMessageTime = r.LastMessageTime;
                            existing.LastMessagePreview = SegmentPreviewFormatter.ToSingleLinePreview(r.LastMessagePreview);
                        }
                    }
                }
            }

            DirectoryUpdated?.Invoke(this, EventArgs.Empty);
            ConversationsChanged?.Invoke(this, EventArgs.Empty);
        }

        private void OnTeamsMessageReceived(object sender, UnifiedMessage message)
        {
            if (message == null) return;
            message.Conversation = ToTeamsKey(message.Conversation);
            message.SenderAvatarUrl = string.Empty;
            OnBackendMessageReceived(sender, message);
        }

        private static string BuildAvatarUrl(ConversationKey key)
        {
            if (string.IsNullOrEmpty(key.PeerId) || IsTeamsKey(key)) return string.Empty;
            var peer = key.PeerId;
            if (peer.StartsWith("qq:group:", StringComparison.OrdinalIgnoreCase))
            {
                peer = peer.Substring("qq:group:".Length);
            }
            else if (peer.StartsWith("qq:private:", StringComparison.OrdinalIgnoreCase))
            {
                peer = peer.Substring("qq:private:".Length);
            }
            else if (peer.StartsWith("qq:", StringComparison.OrdinalIgnoreCase))
            {
                peer = peer.Substring("qq:".Length);
            }
            else if (peer.IndexOf(':') >= 0)
            {
                return string.Empty;
            }

            return key.Type == ConversationType.Group
                ? $"https://p.qlogo.cn/gh/{peer}/{peer}/100"
                : $"https://q1.qlogo.cn/g?b=qq&nk={peer}&s=100";
        }

        private async Task MarkRemoteReadSafeAsync(ConversationSummary summary)
        {
            var backend = ResolveBackendFor(summary.Key, out var targetKey);
            if (backend == null || !backend.Capabilities.SupportsMarkAsRead) return;
            try
            {
                await backend.MarkAsReadAsync(targetKey, summary.LastMessageId).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private void SchedulePersistence(ConversationKey key)
        {
            lock (_syncRoot)
            {
                _dirtyConversations = true;
                if (key.IsValid)
                {
                    _dirtyMessageChats.Add(key);
                }
            }
            try
            {
                _persistTimer.Change(2500, Timeout.Infinite);
            }
            catch
            {
            }
        }

        public async Task FlushPendingPersistenceAsync()
        {
            List<ConversationKey> chatsToSave = null;
            var saveConvs = false;

            lock (_syncRoot)
            {
                if (_dirtyConversations)
                {
                    saveConvs = true;
                    _dirtyConversations = false;
                }
                if (_dirtyMessageChats.Count > 0)
                {
                    chatsToSave = _dirtyMessageChats.ToList();
                    _dirtyMessageChats.Clear();
                }
            }

            try
            {
                if (saveConvs)
                {
                    await PersistConversationsAsync().ConfigureAwait(false);
                }
                if (chatsToSave != null)
                {
                    foreach (var chatKey in chatsToSave)
                    {
                        await PersistMessagesAsync(chatKey).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
            }
        }

        private Task PersistConversationsAsync()
        {
            var snapshot = GetConversationsSnapshot();
            return _repository.SaveConversationsAsync(snapshot);
        }

        private Task PersistMessagesAsync(ConversationKey key)
        {
            var snapshot = GetMessagesSnapshot(key);
            return _repository.SaveMessagesAsync(key, snapshot);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _persistTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            try { _persistTimer.Dispose(); } catch { }
            try { FlushPendingPersistenceAsync().GetAwaiter().GetResult(); } catch { }
            try { DisconnectAsync().GetAwaiter().GetResult(); } catch { }
            try { DisconnectTeamsAsync().GetAwaiter().GetResult(); } catch { }
        }
    }
}
