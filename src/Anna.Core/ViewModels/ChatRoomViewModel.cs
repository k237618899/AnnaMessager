using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Anna.Core.Abstractions;
using Anna.Core.Domain;
using Anna.Core.Mvvm;
using Anna.Core.State;

namespace Anna.Core.ViewModels
{
    public sealed class ChatRoomViewModel : ObservableObject, IDisposable
    {
        private const int MaxBottomWindowMessages = 100;
        private const int BottomWindowTrimTarget = 80;
        private const int MaxHistoryWindowMessages = 140;
        private const int HistoryWindowTrimTarget = 100;

        private readonly ChatSessionStore _store;
        private readonly IUiDispatcher _dispatcher;
        private readonly ISettingsStore _settings;
        private readonly ConcurrentDictionary<string, string> _mediaUrlCache = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Task<string>> _inFlightResolutions = new ConcurrentDictionary<string, Task<string>>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, UnifiedMessage> _replyCache = new ConcurrentDictionary<string, UnifiedMessage>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Task<UnifiedMessage>> _inFlightReplies = new ConcurrentDictionary<string, Task<UnifiedMessage>>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, IList<UnifiedMessage>> _forwardCache = new ConcurrentDictionary<string, IList<UnifiedMessage>>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Task<IList<UnifiedMessage>>> _inFlightForwards = new ConcurrentDictionary<string, Task<IList<UnifiedMessage>>>(StringComparer.Ordinal);

        private ConversationKey _conversation;
        private string _title = string.Empty;
        private string _inputText = string.Empty;
        private UnifiedMessage _replyTarget;
        private string _historyCursor;
        private bool _hasMoreHistory = true;
        private int _historyLoadGeneration;
        private bool _isLoadingHistory;
        private bool _isHistoryRetryable;
        private string _historyStatusText;
        private bool _isSending;
        private bool _isAtBottom = true;
        private bool _trimmedNewestTail;
        private int _pendingBelowCount;
        private bool _isLoadingStickers;
        private IList<string> _allStickerUrls = new List<string>();
        private int _stickerPageSize = 24;

        public ChatRoomViewModel(ChatSessionStore store, IUiDispatcher dispatcher = null, ISettingsStore settings = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _dispatcher = dispatcher ?? new InlineUiDispatcher();
            _settings = settings;

            Messages = new ObservableCollection<UnifiedMessage>();
            CustomStickerUrls = new ObservableCollection<string>();
            SendTextCommand = new AsyncRelayCommand(SendTextAsync, () => CanSendText);
            LoadOlderCommand = new AsyncRelayCommand(LoadOlderHistoryAsync, () => !IsLoadingHistory && (HasMoreHistory || IsHistoryRetryable));
            RecallCommand = new AsyncRelayCommand<UnifiedMessage>(m => m != null ? _store.RecallMessageAsync(_conversation, m.MessageId) : Task.FromResult(false));
            SetReplyTargetCommand = new RelayCommand<UnifiedMessage>(m => ReplyTarget = m);
            ClearReplyTargetCommand = new RelayCommand(() => ReplyTarget = null);
            MarkScrolledToBottomCommand = new RelayCommand(MarkScrolledToBottom);
            LoadStickersCommand = new AsyncRelayCommand(LoadStickersAsync, () => !IsLoadingStickers);
            LoadMoreStickersCommand = new RelayCommand(LoadMoreStickers, () => HasMoreStickers);
            SendStickerCommand = new AsyncRelayCommand<string>(url => SendImageUrlAsync(url, isSticker: true));
            SendFaceCommand = new AsyncRelayCommand<string>(SendFaceAsync);

            _store.MessageAdded += OnStoreMessageAdded;
            _store.MessageUpdated += OnStoreMessageUpdated;
            _store.MessageRecalled += OnStoreMessageRecalled;
            _store.MessageRemoved += OnStoreMessageRemoved;
            _store.CapabilitiesChanged += OnCapabilitiesChanged;
        }

        public ObservableCollection<UnifiedMessage> Messages { get; }
        public ObservableCollection<string> CustomStickerUrls { get; }

        public event EventHandler ScrollToBottomRequested;
        public event EventHandler HistoryPrepending;
        public event EventHandler<int> HistoryPrepended;

        public ConversationKey Conversation => _conversation;

        public string Title
        {
            get => _title;
            private set => SetProperty(ref _title, value);
        }

        public string InputText
        {
            get => _inputText;
            set
            {
                if (SetProperty(ref _inputText, value))
                {
                    OnPropertyChanged(nameof(CanSendText));
                    SendTextCommand.RaiseCanExecuteChanged();
                }
            }
        }

        public UnifiedMessage ReplyTarget
        {
            get => _replyTarget;
            set
            {
                if (SetProperty(ref _replyTarget, value))
                {
                    OnPropertyChanged(nameof(HasReplyTarget));
                }
            }
        }

        public bool HasReplyTarget => ReplyTarget != null;

        public bool IsLoadingHistory
        {
            get => _isLoadingHistory;
            private set
            {
                if (SetProperty(ref _isLoadingHistory, value))
                {
                    LoadOlderCommand.RaiseCanExecuteChanged();
                    OnPropertyChanged(nameof(LoadOlderLabel));
                    OnPropertyChanged(nameof(CanAutoLoadOlder));
                }
            }
        }

        public bool HasMoreHistory
        {
            get => _hasMoreHistory;
            private set
            {
                if (SetProperty(ref _hasMoreHistory, value))
                {
                    LoadOlderCommand.RaiseCanExecuteChanged();
                    OnPropertyChanged(nameof(HasOlderHistory));
                    OnPropertyChanged(nameof(CanAutoLoadOlder));
                }
            }
        }

        /// <summary>True when the last remote history request failed and may be retried.</summary>
        public bool IsHistoryRetryable
        {
            get => _isHistoryRetryable;
            private set
            {
                if (SetProperty(ref _isHistoryRetryable, value))
                {
                    LoadOlderCommand.RaiseCanExecuteChanged();
                    OnPropertyChanged(nameof(HasOlderHistory));
                    OnPropertyChanged(nameof(LoadOlderLabel));
                    OnPropertyChanged(nameof(CanAutoLoadOlder));
                }
            }
        }

        public string HistoryStatusText
        {
            get => _historyStatusText;
            private set => SetProperty(ref _historyStatusText, value);
        }

        public bool HasOlderHistory => HasMoreHistory || IsHistoryRetryable;

        public string LoadOlderLabel => IsLoadingHistory ? "Loading..." : (IsHistoryRetryable ? "Retry" : "Older");

        public bool IsSending
        {
            get => _isSending;
            private set
            {
                if (SetProperty(ref _isSending, value))
                {
                    OnPropertyChanged(nameof(CanSendText));
                    SendTextCommand.RaiseCanExecuteChanged();
                }
            }
        }

        public bool CanSendText => !IsSending && !string.IsNullOrWhiteSpace(InputText);

        public bool CanAutoLoadOlder => HasMoreHistory && !IsLoadingHistory && !IsHistoryRetryable;

        public bool SupportsCustomStickers => _store.Capabilities.SupportsCustomStickers;

        public bool IsAtBottom
        {
            get => _isAtBottom;
            set => SetProperty(ref _isAtBottom, value);
        }

        public int PendingBelowCount
        {
            get => _pendingBelowCount;
            private set => SetProperty(ref _pendingBelowCount, value);
        }

        public bool IsLoadingStickers
        {
            get => _isLoadingStickers;
            private set
            {
                if (SetProperty(ref _isLoadingStickers, value))
                {
                    LoadStickersCommand.RaiseCanExecuteChanged();
                }
            }
        }

        public bool HasMoreStickers => CustomStickerUrls.Count < _allStickerUrls.Count;

        public string StickerCountStatus => _allStickerUrls.Count > 0
            ? $"收藏表情 {CustomStickerUrls.Count} / {_allStickerUrls.Count}"
            : "載入表情中...";

        public IReadOnlyList<QqFaceItem> SystemFaces => QqFaceCatalog.SystemFaces;

        public AsyncRelayCommand SendTextCommand { get; }
        public AsyncRelayCommand LoadOlderCommand { get; }
        public AsyncRelayCommand<UnifiedMessage> RecallCommand { get; }
        public RelayCommand<UnifiedMessage> SetReplyTargetCommand { get; }
        public RelayCommand ClearReplyTargetCommand { get; }
        public RelayCommand MarkScrolledToBottomCommand { get; }
        public AsyncRelayCommand LoadStickersCommand { get; }
        public RelayCommand LoadMoreStickersCommand { get; }
        public AsyncRelayCommand<string> SendStickerCommand { get; }
        public AsyncRelayCommand<string> SendFaceCommand { get; }

        public void MarkScrolledToBottom()
        {
            IsAtBottom = true;
            PendingBelowCount = 0;
            if (_trimmedNewestTail)
            {
                _trimmedNewestTail = false;
                RestoreLatestTailFromStore();
            }
        }

        public async Task OpenAsync(ConversationKey key, string title = null)
        {
            _historyLoadGeneration++;
            _conversation = key;
            _historyCursor = null;
            _trimmedNewestTail = false;
            IsHistoryRetryable = false;
            HistoryStatusText = null;
            IsLoadingHistory = false;
            HasMoreHistory = _store.Capabilities.SupportsRemoteHistory;

            var summary = _store.GetOrCreateConversation(key, title);
            Title = summary.Title;
            _store.SetActiveConversation(key);

            RefreshFromStoreSnapshot();
            try
            {
                await LoadOlderHistoryAsync();
            }
            catch
            {
            }
        }

        public void Close()
        {
            if (_store.ActiveConversation == _conversation)
            {
                _store.SetActiveConversation(null);
            }
        }

        public async Task SendTextAsync()
        {
            if (!CanSendText) return;

            var text = InputText.Trim();
            var reply = ReplyTarget;
            InputText = string.Empty;
            ReplyTarget = null;
            IsSending = true;

            try
            {
                var segments = new List<UnifiedSegment>();
                if (reply != null && !string.IsNullOrEmpty(reply.MessageId))
                {
                    segments.Add(new ReplySegment
                    {
                        TargetMessageId = reply.MessageId,
                        SenderId = reply.SenderId,
                        SenderName = reply.SenderName,
                        QuotedPreview = TruncatePreview(reply.GetPreviewText(), 48)
                    });
                }
                segments.Add(new TextSegment(text));

                await _store.SendMessageAsync(_conversation, segments);
            }
            finally
            {
                IsSending = false;
            }
        }

        public Task SendImageAsync(string base64Data, string summary = null)
        {
            if (string.IsNullOrWhiteSpace(base64Data) || !_conversation.IsValid) return Task.FromResult(false);
            return SendImageAsync(new ImageSegment { Base64Data = base64Data, Summary = summary });
        }

        public Task SendImageUrlAsync(string url, bool isSticker = false)
        {
            if (string.IsNullOrWhiteSpace(url) || !_conversation.IsValid) return Task.FromResult(false);
            return SendImageAsync(new ImageSegment { Url = url, IsSticker = isSticker });
        }

        public async Task SendFaceAsync(string faceId)
        {
            if (string.IsNullOrWhiteSpace(faceId) || !_conversation.IsValid) return;

            IsSending = true;
            try
            {
                var segments = new List<UnifiedSegment> { new FaceSegment { FaceId = faceId.Trim() } };
                await _store.SendMessageAsync(_conversation, segments);
            }
            finally
            {
                IsSending = false;
            }
        }

        public async Task SendImageAsync(ImageSegment segment)
        {
            if (segment == null || !_conversation.IsValid) return;

            IsSending = true;
            try
            {
                var segments = new List<UnifiedSegment> { segment };
                await _store.SendMessageAsync(_conversation, segments);
            }
            finally
            {
                IsSending = false;
            }
        }

        public async Task SendVoiceAsync(string base64Data, int durationSeconds = 0)
        {
            if (string.IsNullOrWhiteSpace(base64Data) || !_conversation.IsValid) return;

            IsSending = true;
            try
            {
                var segments = new List<UnifiedSegment>
                {
                    new AudioSegment
                    {
                        Base64Data = base64Data,
                        DurationSeconds = durationSeconds
                    }
                };
                await _store.SendMessageAsync(_conversation, segments);
            }
            finally
            {
                IsSending = false;
            }
        }

        public async Task SendFileAsync(string fileName, string base64Data, long fileSizeBytes)
        {
            if (string.IsNullOrWhiteSpace(base64Data) || !_conversation.IsValid) return;

            IsSending = true;
            try
            {
                var sent = await _store.UploadFileAsync(_conversation, fileName, base64Data, fileSizeBytes);
                if (sent != null && sent.SendState == MessageSendState.Failed)
                {
                    throw new InvalidOperationException("檔案上傳失敗");
                }
            }
            finally
            {
                IsSending = false;
            }
        }

        public async Task<string> ResolveFileUrlAsync(FileSegment file)
        {
            if (file == null || !_conversation.IsValid) return null;
            return NormalizeMediaUrl(await _store.ResolveFileUrlAsync(_conversation, file).ConfigureAwait(false));
        }

        public async Task LoadStickersAsync()
        {
            if (IsLoadingStickers || CustomStickerUrls.Count > 0 || !SupportsCustomStickers) return;

            IsLoadingStickers = true;
            try
            {
                var lowBandwidth = false;
                if (_settings != null)
                {
                    var prefs = await _settings.GetPreferencesAsync();
                    lowBandwidth = prefs != null && prefs.LowBandwidthMode;
                }

                _stickerPageSize = lowBandwidth ? 12 : 24;
                if (_allStickerUrls.Count == 0)
                {
                    var stickers = await _store.GetCustomStickersAsync(1000);
                    _allStickerUrls = stickers != null ? stickers.Where(u => !string.IsNullOrEmpty(u)).Distinct().ToList() : new List<string>();
                }
                _dispatcher.Post(() =>
                {
                    CustomStickerUrls.Clear();
                    AppendNextStickerBatch();
                    OnPropertyChanged(nameof(SupportsCustomStickers));
                });
            }
            catch
            {
            }
            finally
            {
                _dispatcher.Post(() => IsLoadingStickers = false);
            }
        }

        public void LoadMoreStickers()
        {
            if (!HasMoreStickers) return;
            _dispatcher.Post(AppendNextStickerBatch);
        }

        public void TrimStickersOnClose()
        {
            _dispatcher.Post(() =>
            {
                if (CustomStickerUrls.Count > 0)
                {
                    CustomStickerUrls.Clear();
                    OnPropertyChanged(nameof(HasMoreStickers));
                    OnPropertyChanged(nameof(StickerCountStatus));
                    LoadMoreStickersCommand.RaiseCanExecuteChanged();
                }
            });
        }

        private void AppendNextStickerBatch()
        {
            var start = CustomStickerUrls.Count;
            var end = Math.Min(_allStickerUrls.Count, start + _stickerPageSize);
            for (int i = start; i < end; i++)
            {
                CustomStickerUrls.Add(_allStickerUrls[i]);
            }
            OnPropertyChanged(nameof(HasMoreStickers));
            OnPropertyChanged(nameof(StickerCountStatus));
            LoadMoreStickersCommand.RaiseCanExecuteChanged();
        }

        public UnifiedMessage FindMessageById(string messageId)
        {
            if (string.IsNullOrEmpty(messageId)) return null;
            return Messages.FirstOrDefault(m => string.Equals(m.MessageId, messageId, StringComparison.Ordinal));
        }

        public async Task<UnifiedMessage> LocateOrLoadMessageAsync(string messageId, int maxExtraPages = 3)
        {
            var found = FindMessageById(messageId);
            if (found != null) return found;

            for (int i = 0; i < maxExtraPages && HasMoreHistory; i++)
            {
                await LoadOlderHistoryAsync();
                found = FindMessageById(messageId);
                if (found != null) return found;
            }
            return null;
        }

        public async Task LoadOlderHistoryAsync()
        {
            if (!_conversation.IsValid || IsLoadingHistory) return;

            var loadGen = _historyLoadGeneration;
            IsLoadingHistory = true;
            var conv = _conversation;
            try
            {
                var wasEmpty = Messages.Count == 0;
                var prevOldestCount = Messages.Count;
                HistoryPage page = null;

                // If initial local cache already covers newer pages, advance cursor past cached messages so pulling up actually prepends older items.
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    page = await _store.LoadMoreHistoryAsync(conv, _historyCursor, 20);
                    if (loadGen != _historyLoadGeneration || conv != _conversation) return;

                    if (page.Retryable)
                    {
                        // Keep the cursor and HasMore from the last successful page so a
                        // manual retry resumes from the same place instead of skipping it.
                        IsHistoryRetryable = true;
                        HistoryStatusText = string.IsNullOrWhiteSpace(page.Error)
                            ? "Couldn't load older messages. Tap Retry."
                            : page.Error;
                        break;
                    }

                    IsHistoryRetryable = false;
                    HistoryStatusText = null;
                    _historyCursor = page.NextCursor;
                    HasMoreHistory = page.HasMore;

                    if (wasEmpty || !page.HasMore) break;

                    var snapCheck = _store.GetMessagesSnapshot(conv);
                    var oldestInUi = Messages.Count > 0 ? Messages[0] : null;
                    var hasOlderThanUi = oldestInUi != null && snapCheck.Any(m => m.Timestamp < oldestInUi.Timestamp || (m.Timestamp == oldestInUi.Timestamp && m.Sequence < oldestInUi.Sequence && m.Sequence > 0));
                    if (hasOlderThanUi || snapCheck.Count > prevOldestCount) break;

                    if (oldestInUi != null)
                    {
                        var uiSeqCursor = oldestInUi.Sequence != 0
                            ? "seq:" + oldestInUi.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture)
                            : (!string.IsNullOrEmpty(oldestInUi.MessageId) ? "id:" + oldestInUi.MessageId : null);
                        if (!string.IsNullOrEmpty(uiSeqCursor) && !string.Equals(_historyCursor, uiSeqCursor, StringComparison.Ordinal))
                        {
                            _historyCursor = uiSeqCursor;
                            continue;
                        }
                    }
                    break;
                }

                var snapshot = _store.GetMessagesSnapshot(conv);
                _dispatcher.Post(() =>
                {
                    if (loadGen != _historyLoadGeneration || conv != _conversation) return;
                    var emptyNow = Messages.Count == 0;
                    HistoryPrepending?.Invoke(this, EventArgs.Empty);

                    var prependedCount = 0;
                    if (emptyNow)
                    {
                        var startIdx = snapshot.Count > MaxHistoryWindowMessages
                            ? snapshot.Count - MaxHistoryWindowMessages
                            : 0;
                        for (int s = startIdx; s < snapshot.Count; s++)
                        {
                            Messages.Add(snapshot[s]);
                        }
                        if (Messages.Count > 0 && Messages[0].Sequence > 0 && string.IsNullOrEmpty(_historyCursor))
                        {
                            _historyCursor = Messages[0].Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        }
                        prependedCount = Messages.Count;
                    }
                    else
                    {
                        var existingIds = new HashSet<string>(Messages.Select(m => m.MessageId), StringComparer.Ordinal);
                        var firstUiMsg = Messages.Count > 0 ? Messages[0] : null;
                        var insertIdx = 0;
                        for (int s = 0; s < snapshot.Count; s++)
                        {
                            var candidate = snapshot[s];
                            if (_trimmedNewestTail && firstUiMsg != null &&
                                (candidate.Timestamp > firstUiMsg.Timestamp ||
                                 (candidate.Timestamp == firstUiMsg.Timestamp && candidate.Sequence > firstUiMsg.Sequence && firstUiMsg.Sequence > 0)) &&
                                !existingIds.Contains(candidate.MessageId))
                            {
                                // Do not re-append trimmed bottom tail items while user is browsing older history at the top.
                                continue;
                            }

                            if (existingIds.Contains(candidate.MessageId))
                            {
                                while (insertIdx < Messages.Count &&
                                       !string.Equals(Messages[insertIdx].MessageId, candidate.MessageId, StringComparison.Ordinal))
                                {
                                    insertIdx++;
                                }
                                if (insertIdx < Messages.Count)
                                {
                                    insertIdx++;
                                }
                            }
                            else
                            {
                                Messages.Insert(insertIdx, candidate);
                                existingIds.Add(candidate.MessageId);
                                if (insertIdx < Messages.Count - 1)
                                {
                                    prependedCount++;
                                }
                                insertIdx++;
                            }
                        }

                        if (prependedCount > 0 && !IsAtBottom && Messages.Count > MaxHistoryWindowMessages)
                        {
                            while (Messages.Count > HistoryWindowTrimTarget)
                            {
                                Messages.RemoveAt(Messages.Count - 1);
                            }
                            _trimmedNewestTail = true;
                        }
                    }

                    HistoryPrepended?.Invoke(this, prependedCount);
                    if (emptyNow && Messages.Count > 0)
                    {
                        IsAtBottom = true;
                        PendingBelowCount = 0;
                        ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
                    }
                    ResolvePendingReplies(Messages);
                    ResolvePendingForwards(Messages);
                });
            }
            catch
            {
                if (loadGen == _historyLoadGeneration && conv == _conversation)
                {
                    IsHistoryRetryable = true;
                    HistoryStatusText = "Couldn't load older messages. Tap Retry.";
                }
            }
            finally
            {
                _dispatcher.Post(() =>
                {
                    if (loadGen == _historyLoadGeneration)
                    {
                        IsLoadingHistory = false;
                    }
                });
            }
        }

        public string TryGetCachedImageUrl(ImageSegment segment)
        {
            if (segment == null) return null;
            if (!string.IsNullOrEmpty(segment.Url)) return NormalizeMediaUrl(segment.Url);
            if (!string.IsNullOrEmpty(segment.ResourceId) && _mediaUrlCache.TryGetValue(segment.ResourceId, out var cached))
            {
                return NormalizeMediaUrl(cached);
            }
            return null;
        }

        public Task<string> ResolveMediaSegmentUrlAsync(string directUrl, string resourceId)
        {
            if (!string.IsNullOrEmpty(directUrl)) return Task.FromResult(NormalizeMediaUrl(directUrl));
            if (string.IsNullOrEmpty(resourceId)) return Task.FromResult<string>(null);
            if (_mediaUrlCache.TryGetValue(resourceId, out var cached)) return Task.FromResult(NormalizeMediaUrl(cached));
            return _inFlightResolutions.GetOrAdd(resourceId, k => ResolveAndCacheAsync(k, k));
        }

        public Task<string> ResolveAudioUrlAsync(AudioSegment segment)
        {
            return ResolveAudioUrlAsync(null, segment);
        }

        public async Task<string> ResolveAudioUrlAsync(UnifiedMessage msg, AudioSegment segment)
        {
            if (segment == null) return null;

            if (!string.IsNullOrEmpty(segment.ResourceId))
            {
                var directIsPlayable = !string.IsNullOrEmpty(segment.Url) &&
                    (segment.Url.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ||
                     segment.Url.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ||
                     segment.Url.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase));
                if (!directIsPlayable)
                {
                    var converted = await ResolveMediaSegmentUrlAsync(null, segment.ResourceId).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(converted) && !string.Equals(converted, segment.ResourceId, StringComparison.Ordinal))
                    {
                        return NormalizeMediaUrl(converted);
                    }
                }
            }

            var directOrResolved = await ResolveMediaSegmentUrlAsync(segment.Url, segment.ResourceId).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(directOrResolved) && !string.Equals(directOrResolved, segment.ResourceId, StringComparison.Ordinal))
            {
                return directOrResolved;
            }

            if (msg != null && !string.IsNullOrEmpty(msg.MessageId) && _conversation.IsValid &&
                !msg.MessageId.StartsWith("local_", StringComparison.Ordinal))
            {
                try
                {
                    var latest = await _store.ResolveMessageAsync(_conversation, msg.MessageId, forceRemote: true).ConfigureAwait(false);
                    var fresh = latest?.Segments?.OfType<AudioSegment>().FirstOrDefault();
                    if (fresh != null)
                    {
                        if (!string.IsNullOrEmpty(fresh.ResourceId)) segment.ResourceId = fresh.ResourceId;
                        if (!string.IsNullOrEmpty(fresh.Url)) segment.Url = fresh.Url;

                        if (!string.IsNullOrEmpty(fresh.ResourceId))
                        {
                            var resolved = await ResolveMediaSegmentUrlAsync(null, fresh.ResourceId).ConfigureAwait(false);
                            if (!string.IsNullOrEmpty(resolved) && !string.Equals(resolved, fresh.ResourceId, StringComparison.Ordinal))
                            {
                                return NormalizeMediaUrl(resolved);
                            }
                        }
                        if (!string.IsNullOrEmpty(fresh.Url))
                        {
                            return NormalizeMediaUrl(fresh.Url);
                        }
                    }
                }
                catch
                {
                }
            }

            if (!string.IsNullOrEmpty(segment.Base64Data))
            {
                return "base64://" + segment.Base64Data;
            }

            return directOrResolved;
        }

        public async Task<IList<UnifiedMessage>> GetForwardDetailsAsync(ForwardSegment segment)
        {
            if (segment == null) return new List<UnifiedMessage>();
            if (segment.InlineMessages != null && segment.InlineMessages.Count > 0)
            {
                _dispatcher.Post(() => ResolvePendingForwards(segment.InlineMessages));
                return segment.InlineMessages;
            }
            var items = await GetForwardDetailsAsync(segment.ForwardId).ConfigureAwait(false);
            if (items != null && items.Count > 0)
            {
                _dispatcher.Post(() => ResolvePendingForwards(items));
            }
            return items ?? new List<UnifiedMessage>();
        }

        public async Task<IList<UnifiedMessage>> GetForwardDetailsAsync(string forwardId)
        {
            if (string.IsNullOrEmpty(forwardId)) return new List<UnifiedMessage>();
            if (_forwardCache.TryGetValue(forwardId, out var cached)) return cached;
            var task = _inFlightForwards.GetOrAdd(forwardId, id => ResolveForwardAndCacheAsync(id));
            return await task.ConfigureAwait(false);
        }

        public async Task<string> ResolveImageUrlAsync(ImageSegment segment)
        {
            if (segment == null) return null;
            var key = !string.IsNullOrEmpty(segment.ResourceId) ? segment.ResourceId : segment.Url;
            if (string.IsNullOrEmpty(key)) return null;

            if (_mediaUrlCache.TryGetValue(key, out var cached))
            {
                return NormalizeMediaUrl(cached);
            }

            if (!string.IsNullOrEmpty(segment.Url))
            {
                var directUrl = NormalizeMediaUrl(segment.Url);
                _mediaUrlCache[key] = directUrl;
                return directUrl;
            }

            var resolutionTask = _inFlightResolutions.GetOrAdd(key, k => ResolveAndCacheAsync(k, segment.ResourceId));
            return await resolutionTask.ConfigureAwait(false);
        }

        public async Task<string> RefreshImageUrlAsync(UnifiedMessage msg, ImageSegment segment)
        {
            if (segment == null || !_conversation.IsValid) return null;

            if (msg != null && !string.IsNullOrEmpty(msg.MessageId))
            {
                try
                {
                    var latest = await _store.ResolveMessageAsync(_conversation, msg.MessageId, forceRemote: true).ConfigureAwait(false);
                    var freshSeg = latest?.Segments?.OfType<ImageSegment>().FirstOrDefault(s =>
                        (!string.IsNullOrEmpty(segment.ResourceId) && string.Equals(s.ResourceId, segment.ResourceId, StringComparison.Ordinal)) ||
                        (!string.IsNullOrEmpty(segment.FileName) && string.Equals(s.FileName, segment.FileName, StringComparison.Ordinal)))
                        ?? latest?.Segments?.OfType<ImageSegment>().FirstOrDefault();

                    if (freshSeg != null)
                    {
                        var freshUrl = freshSeg.Url;
                        if (string.IsNullOrEmpty(freshUrl) && !string.IsNullOrEmpty(freshSeg.ResourceId))
                        {
                            freshUrl = await _store.ResolveMediaUrlAsync(freshSeg.ResourceId).ConfigureAwait(false);
                        }
                        if (!string.IsNullOrEmpty(freshUrl))
                        {
                            freshUrl = NormalizeMediaUrl(freshUrl);
                            var oldKey = !string.IsNullOrEmpty(segment.ResourceId) ? segment.ResourceId : segment.Url;
                            if (!string.IsNullOrEmpty(oldKey))
                            {
                                _mediaUrlCache[oldKey] = freshUrl;
                            }
                            segment.Url = freshUrl;
                            return freshUrl;
                        }
                    }
                }
                catch
                {
                }
            }

            var lookupKey = !string.IsNullOrEmpty(segment.ResourceId) ? segment.ResourceId : segment.FileName;
            if (!string.IsNullOrEmpty(lookupKey))
            {
                var resolved = await _store.ResolveMediaUrlAsync(lookupKey).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(resolved) && !string.Equals(resolved, lookupKey, StringComparison.Ordinal))
                {
                    resolved = NormalizeMediaUrl(resolved);
                    _mediaUrlCache[lookupKey] = resolved;
                    segment.Url = resolved;
                    return resolved;
                }
            }

            return NormalizeMediaUrl(segment.Url);
        }

        public async Task<string> RefreshVideoUrlAsync(UnifiedMessage msg, VideoSegment segment)
        {
            if (segment == null || !_conversation.IsValid) return null;

            if (msg != null && !string.IsNullOrEmpty(msg.MessageId) &&
                !msg.MessageId.StartsWith("local_", StringComparison.Ordinal) &&
                !msg.MessageId.StartsWith("inline_", StringComparison.Ordinal))
            {
                try
                {
                    var latest = await _store.ResolveMessageAsync(_conversation, msg.MessageId, forceRemote: true).ConfigureAwait(false);
                    var freshSeg = latest?.Segments?.OfType<VideoSegment>().FirstOrDefault(s =>
                        !string.IsNullOrEmpty(segment.ResourceId) &&
                        string.Equals(s.ResourceId, segment.ResourceId, StringComparison.Ordinal))
                        ?? latest?.Segments?.OfType<VideoSegment>().FirstOrDefault();

                    if (freshSeg != null)
                    {
                        var freshUrl = freshSeg.Url;
                        if (string.IsNullOrEmpty(freshUrl) && !string.IsNullOrEmpty(freshSeg.ResourceId))
                        {
                            freshUrl = await _store.ResolveMediaUrlAsync(freshSeg.ResourceId).ConfigureAwait(false);
                        }
                        if (!string.IsNullOrEmpty(freshUrl))
                        {
                            freshUrl = NormalizeMediaUrl(freshUrl);
                            var oldKey = !string.IsNullOrEmpty(segment.ResourceId) ? segment.ResourceId : segment.Url;
                            if (!string.IsNullOrEmpty(oldKey))
                            {
                                _mediaUrlCache[oldKey] = freshUrl;
                            }
                            segment.Url = freshUrl;
                            return freshUrl;
                        }
                    }
                }
                catch
                {
                }
            }

            if (!string.IsNullOrEmpty(segment.ResourceId))
            {
                var resolved = await _store.ResolveMediaUrlAsync(segment.ResourceId).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(resolved) && !string.Equals(resolved, segment.ResourceId, StringComparison.Ordinal))
                {
                    resolved = NormalizeMediaUrl(resolved);
                    _mediaUrlCache[segment.ResourceId] = resolved;
                    segment.Url = resolved;
                    return resolved;
                }
            }

            return NormalizeMediaUrl(segment.Url);
        }

        /// <summary>
        /// Attaches the AnnaHub user token to same-origin Hub media URLs, including ones that were
        /// persisted in message history or cached before the token was known. Non-Hub backends,
        /// third-party hosts, opaque resource ids and data/base64 URIs pass through unchanged.
        /// </summary>
        private string NormalizeMediaUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return url;
            return _store.EnsureMediaUrlAuth(url);
        }

        private async Task<string> ResolveAndCacheAsync(string key, string resourceId)
        {
            try
            {
                var resolved = await _store.ResolveMediaUrlAsync(resourceId).ConfigureAwait(false);
                resolved = NormalizeMediaUrl(resolved);
                if (!string.IsNullOrEmpty(resolved))
                {
                    _mediaUrlCache[key] = resolved;
                }
                return resolved;
            }
            finally
            {
                _inFlightResolutions.TryRemove(key, out _);
            }
        }

        private void RestoreLatestTailFromStore()
        {
            if (!_conversation.IsValid) return;
            var snapshot = _store.GetMessagesSnapshot(_conversation);
            if (snapshot.Count == 0) return;

            var startIdx = snapshot.Count > BottomWindowTrimTarget ? snapshot.Count - BottomWindowTrimTarget : 0;
            Messages.Clear();
            for (int i = startIdx; i < snapshot.Count; i++)
            {
                ApplyLocalReplyQuote(snapshot[i]);
                Messages.Add(snapshot[i]);
            }

            if (Messages.Count > 0 && Messages[0].Sequence > 0)
            {
                _historyCursor = Messages[0].Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture);
                HasMoreHistory = startIdx > 0 || _store.Capabilities.SupportsRemoteHistory;
            }
            ResolvePendingReplies(Messages);
            ResolvePendingForwards(Messages);
            ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
        }

        private void OnStoreMessageAdded(object sender, UnifiedMessage msg)
        {
            if (msg.Conversation != _conversation) return;
            _dispatcher.Post(() =>
            {
                if (!Messages.Any(m => m.MessageId == msg.MessageId))
                {
                    ApplyLocalReplyQuote(msg);
                    if (_trimmedNewestTail && !msg.IsFromSelf && !IsAtBottom)
                    {
                        PendingBelowCount++;
                        return;
                    }

                    if (msg.IsFromSelf && _trimmedNewestTail)
                    {
                        _trimmedNewestTail = false;
                        RestoreLatestTailFromStore();
                        IsAtBottom = true;
                        PendingBelowCount = 0;
                        return;
                    }

                    Messages.Add(msg);
                    if (msg.IsFromSelf)
                    {
                        IsAtBottom = true;
                        PendingBelowCount = 0;
                        TrimBottomWindowIfAtBottom();
                        ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
                    }
                    else if (IsAtBottom)
                    {
                        PendingBelowCount = 0;
                        TrimBottomWindowIfAtBottom();
                    }
                    else
                    {
                        PendingBelowCount++;
                    }
                    ResolvePendingReplies(new[] { msg });
                    ResolvePendingForwards(new[] { msg });
                }
            });
        }

        private void TrimBottomWindowIfAtBottom()
        {
            if (!IsAtBottom || Messages.Count <= MaxBottomWindowMessages) return;
            var removeCount = Messages.Count - BottomWindowTrimTarget;
            for (int i = 0; i < removeCount && Messages.Count > 0; i++)
            {
                Messages.RemoveAt(0);
            }
            if (Messages.Count > 0)
            {
                var oldest = Messages[0];
                var seq = oldest.Sequence > 0 ? oldest.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture) : oldest.MessageId;
                if (!string.IsNullOrEmpty(seq))
                {
                    _historyCursor = seq;
                    HasMoreHistory = true;
                }
            }
        }

        private void OnStoreMessageUpdated(object sender, UnifiedMessage msg)
        {
            if (msg == null || msg.Conversation != _conversation) return;
            _dispatcher.Post(() => msg.NotifyUiRefreshed());
        }

        private void OnStoreMessageRecalled(object sender, MessageRecalledNotice notice)
        {
            if (notice.Conversation != _conversation) return;
            _dispatcher.Post(() =>
            {
                for (int i = 0; i < Messages.Count; i++)
                {
                    if (string.Equals(Messages[i].MessageId, notice.MessageId, StringComparison.Ordinal))
                    {
                        Messages[i].SendState = MessageSendState.Recalled;
                        Messages[i].NotifyUiRefreshed();
                        break;
                    }
                }
            });
        }

        private void OnStoreMessageRemoved(object sender, MessageRemovedNotice notice)
        {
            if (notice == null || notice.Conversation != _conversation) return;
            _dispatcher.Post(() =>
            {
                for (int i = Messages.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(Messages[i].MessageId, notice.MessageId, StringComparison.Ordinal))
                    {
                        Messages.RemoveAt(i);
                        break;
                    }
                }
            });
        }

        private void OnCapabilitiesChanged(object sender, EventArgs e)
        {
            _dispatcher.Post(() => OnPropertyChanged(nameof(SupportsCustomStickers)));
        }

        private void RefreshFromStoreSnapshot()
        {
            var snapshot = _store.GetMessagesSnapshot(_conversation);
            _dispatcher.Post(() =>
            {
                Messages.Clear();
                foreach (var msg in snapshot)
                {
                    ApplyLocalReplyQuote(msg);
                    Messages.Add(msg);
                }
                if (Messages.Count > 0)
                {
                    IsAtBottom = true;
                    PendingBelowCount = 0;
                    ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
                }
                ResolvePendingReplies(Messages);
                ResolvePendingForwards(Messages);
            });
        }

        private void ApplyLocalReplyQuote(UnifiedMessage msg)
        {
            var replySeg = msg?.Segments?.OfType<ReplySegment>().FirstOrDefault();
            if (replySeg == null || !string.IsNullOrEmpty(replySeg.QuotedPreview) || string.IsNullOrEmpty(replySeg.TargetMessageId))
            {
                return;
            }

            if (_replyCache.TryGetValue(replySeg.TargetMessageId, out var target) ||
                (target = FindMessageById(replySeg.TargetMessageId)) != null ||
                (target = _store.TryGetMessage(_conversation, replySeg.TargetMessageId)) != null)
            {
                _replyCache[replySeg.TargetMessageId] = target;
                replySeg.SenderName = target.SenderName;
                replySeg.QuotedPreview = TruncatePreview(target.GetPreviewText(), 48);
            }
        }

        private void ResolvePendingReplies(IEnumerable<UnifiedMessage> messages)
        {
            if (messages == null || !_conversation.IsValid) return;
            var conv = _conversation;
            foreach (var msg in messages.ToList())
            {
                var replySeg = msg?.Segments?.OfType<ReplySegment>().FirstOrDefault();
                if (replySeg == null || !string.IsNullOrEmpty(replySeg.QuotedPreview) || string.IsNullOrEmpty(replySeg.TargetMessageId))
                {
                    continue;
                }
                var _ = FetchReplyAndUpdateAsync(conv, msg, replySeg);
            }
        }

        private async Task FetchReplyAndUpdateAsync(ConversationKey conv, UnifiedMessage msg, ReplySegment replySeg)
        {
            try
            {
                var targetId = replySeg.TargetMessageId;
                UnifiedMessage target;
                if (!_replyCache.TryGetValue(targetId, out target))
                {
                    var task = _inFlightReplies.GetOrAdd(targetId, id => ResolveReplyAndCacheAsync(conv, id));
                    target = await task.ConfigureAwait(false);
                }

                if (target == null || conv != _conversation) return;
                replySeg.SenderName = target.SenderName;
                replySeg.QuotedPreview = TruncatePreview(target.GetPreviewText(), 48);

                _dispatcher.Post(() =>
                {
                    if (conv != _conversation) return;
                    msg.NotifyUiRefreshed();
                });
            }
            catch
            {
            }
        }

        private void ResolvePendingForwards(IEnumerable<UnifiedMessage> messages)
        {
            if (messages == null || !_conversation.IsValid) return;
            var conv = _conversation;
            foreach (var msg in messages.ToList())
            {
                if (msg?.Segments == null) continue;
                foreach (var fwdSeg in msg.Segments.OfType<ForwardSegment>())
                {
                    if (string.IsNullOrEmpty(fwdSeg.ForwardId) || (fwdSeg.PreviewLines != null && fwdSeg.PreviewLines.Count > 0))
                    {
                        continue;
                    }
                    var _ = FetchForwardAndUpdateAsync(conv, msg, fwdSeg);
                }
            }
        }

        private async Task FetchForwardAndUpdateAsync(ConversationKey conv, UnifiedMessage msg, ForwardSegment fwdSeg)
        {
            try
            {
                var items = await GetForwardDetailsAsync(fwdSeg.ForwardId).ConfigureAwait(false);
                if (items == null || items.Count == 0 || conv != _conversation) return;

                fwdSeg.Title = $"聊天記錄 ({items.Count} 條)";
                if (fwdSeg.PreviewLines == null) fwdSeg.PreviewLines = new List<string>();
                fwdSeg.PreviewLines.Clear();
                for (int i = 0; i < Math.Min(3, items.Count); i++)
                {
                    var preview = SegmentPreviewFormatter.ToSingleLinePreview(items[i].GetPreviewText(), 42);
                    fwdSeg.PreviewLines.Add($"{items[i].SenderName}: {preview}");
                }

                _dispatcher.Post(() =>
                {
                    if (conv != _conversation) return;
                    msg.NotifyUiRefreshed();
                });
            }
            catch
            {
            }
        }

        private async Task<IList<UnifiedMessage>> ResolveForwardAndCacheAsync(string forwardId)
        {
            try
            {
                var resolved = await _store.GetForwardMessagesAsync(forwardId).ConfigureAwait(false);
                if (resolved != null && resolved.Count > 0)
                {
                    _forwardCache[forwardId] = resolved;
                }
                return resolved ?? new List<UnifiedMessage>();
            }
            finally
            {
                _inFlightForwards.TryRemove(forwardId, out _);
            }
        }

        private async Task<UnifiedMessage> ResolveReplyAndCacheAsync(ConversationKey conv, string targetId)
        {
            try
            {
                var resolved = await _store.ResolveMessageAsync(conv, targetId).ConfigureAwait(false);
                if (resolved != null)
                {
                    _replyCache[targetId] = resolved;
                }
                return resolved;
            }
            finally
            {
                _inFlightReplies.TryRemove(targetId, out _);
            }
        }

        private static string TruncatePreview(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var singleLine = text.Replace("\r", " ").Replace("\n", " ").Trim();
            return singleLine.Length > maxLength ? singleLine.Substring(0, maxLength) + "…" : singleLine;
        }

        public void Dispose()
        {
            Close();
            _store.MessageAdded -= OnStoreMessageAdded;
            _store.MessageUpdated -= OnStoreMessageUpdated;
            _store.MessageRecalled -= OnStoreMessageRecalled;
            _store.MessageRemoved -= OnStoreMessageRemoved;
            _store.CapabilitiesChanged -= OnCapabilitiesChanged;
            _mediaUrlCache.Clear();
            _inFlightResolutions.Clear();
            _replyCache.Clear();
            _inFlightReplies.Clear();
            _forwardCache.Clear();
            _inFlightForwards.Clear();
        }
    }
}
