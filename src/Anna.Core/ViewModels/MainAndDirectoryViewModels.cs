using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anna.Core.Abstractions;
using Anna.Core.Domain;
using Anna.Core.Mvvm;
using Anna.Core.State;

namespace Anna.Core.ViewModels
{
    public sealed class HubPlatformFilterChip : ObservableObject
    {
        private bool _isSelected;

        public string Code { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;

        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value, nameof(IsSelected));
        }
    }

    public sealed class MainViewModel : ObservableObject, IDisposable
    {
        private readonly ChatSessionStore _store;
        private readonly ISettingsStore _settingsStore;
        private readonly IUiDispatcher _dispatcher;
        private readonly INavigationService _navigation;
        private bool _startupConnectAttempted;

        private ConnectionState _connectionState;
        private string _connectionStatusText = "Disconnected";
        private string _selfDisplayName = "Offline";
        private string _selfAvatarUrl = string.Empty;
        private string _selfSignature = string.Empty;
        private string _selfMetaSummary = string.Empty;
        private string _selfHeaderSubtitle = "Disconnected";
        private int _selectedTabIndex;
        private bool _isTeamsConnected;
        private string _teamsStatusText = string.Empty;

        public MainViewModel(
            ChatSessionStore store,
            ISettingsStore settings,
            IUiDispatcher dispatcher = null,
            INavigationService navigation = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _settingsStore = settings;
            _dispatcher = dispatcher ?? new InlineUiDispatcher();
            _navigation = navigation;

            ChatList = new ChatListViewModel(_store, _dispatcher, _navigation);
            Contacts = new ContactsViewModel(_store, _dispatcher, _navigation);
            Groups = new GroupsViewModel(_store, _dispatcher, _navigation);
            if (!string.IsNullOrWhiteSpace(_store.SelectedHubPlatformFilter))
            {
                ChatList.SelectedPlatformFilter = _store.SelectedHubPlatformFilter;
                Groups.SelectedPlatformFilter = _store.SelectedHubPlatformFilter;
            }
            Settings = new SettingsViewModel(settings, _dispatcher, _store);
            TeamsConversations = new ObservableCollection<ConversationSummary>();
            OpenTeamsConversationCommand = new RelayCommand<ConversationSummary>(c =>
            {
                if (c != null) _navigation?.NavigateToChat(c);
            });

            LogoutCommand = new AsyncRelayCommand(LogoutAsync);
            RefreshAllCommand = new AsyncRelayCommand(RefreshAllAsync);
            PlatformFilters = new ObservableCollection<HubPlatformFilterChip>();
            SelectPlatformFilterCommand = new RelayCommand<string>(SelectPlatformFilter);
            RebuildPlatformFilters();

            _store.ConnectionStateChanged += OnConnectionStateChanged;
            _store.SelfProfileUpdated += OnSelfProfileUpdated;
            _store.TeamsStateChanged += OnTeamsStateChanged;
            _store.ConversationsChanged += OnStoreConversationsChanged;
            _store.HubPlatformsChanged += OnHubPlatformsChanged;
            SyncHeaderFromStore();
            RebuildTeamsConversations();
        }

        public ChatListViewModel ChatList { get; }
        public ContactsViewModel Contacts { get; }
        public GroupsViewModel Groups { get; }
        public SettingsViewModel Settings { get; }
        public ObservableCollection<ConversationSummary> TeamsConversations { get; }
        public RelayCommand<ConversationSummary> OpenTeamsConversationCommand { get; }
        public ObservableCollection<HubPlatformFilterChip> PlatformFilters { get; }
        public RelayCommand<string> SelectPlatformFilterCommand { get; }

        public bool IsHubMode => _store.IsHubMode;
        public string PlatformQrAlertText => _store.PlatformQrAlertText;

        public string SelectedPlatformFilter
        {
            get => ChatList.SelectedPlatformFilter;
            set => SelectPlatformFilter(value);
        }

        private void SelectPlatformFilter(string platformCode)
        {
            var normalized = string.IsNullOrWhiteSpace(platformCode) ? "all" : platformCode.ToLowerInvariant();
            _store.SelectedHubPlatformFilter = normalized;
            ChatList.SelectedPlatformFilter = normalized;
            Groups.SelectedPlatformFilter = normalized;
            foreach (var chip in PlatformFilters)
            {
                chip.IsSelected = string.Equals(chip.Code, normalized, StringComparison.OrdinalIgnoreCase);
            }
            OnPropertyChanged(nameof(SelectedPlatformFilter));
        }

        public bool IsTeamsConnected
        {
            get => _isTeamsConnected;
            private set => SetProperty(ref _isTeamsConnected, value);
        }

        public string TeamsStatusText
        {
            get => _teamsStatusText;
            private set => SetProperty(ref _teamsStatusText, value);
        }

        public ConnectionState ConnectionState
        {
            get => _connectionState;
            private set => SetProperty(ref _connectionState, value);
        }

        public string ConnectionStatusText
        {
            get => _connectionStatusText;
            private set => SetProperty(ref _connectionStatusText, value);
        }

        public string SelfDisplayName
        {
            get => _selfDisplayName;
            private set => SetProperty(ref _selfDisplayName, value);
        }

        public string SelfAvatarUrl
        {
            get => _selfAvatarUrl;
            private set => SetProperty(ref _selfAvatarUrl, value);
        }

        public string SelfSignature
        {
            get => _selfSignature;
            private set
            {
                if (SetProperty(ref _selfSignature, value))
                {
                    OnPropertyChanged(nameof(HasSelfSignature));
                }
            }
        }

        public bool HasSelfSignature => !string.IsNullOrWhiteSpace(_selfSignature);

        public string SelfMetaSummary
        {
            get => _selfMetaSummary;
            private set => SetProperty(ref _selfMetaSummary, value);
        }

        public string SelfHeaderSubtitle
        {
            get => _selfHeaderSubtitle;
            private set => SetProperty(ref _selfHeaderSubtitle, value);
        }

        public int SelectedTabIndex
        {
            get => _selectedTabIndex;
            set => SetProperty(ref _selectedTabIndex, value);
        }

        public AsyncRelayCommand LogoutCommand { get; }
        public AsyncRelayCommand RefreshAllCommand { get; }

        public async Task EnsureConnectedOnStartupAsync()
        {
            if (_startupConnectAttempted || _store.ConnectionState == ConnectionState.Connected)
            {
                return;
            }
            _startupConnectAttempted = true;

            try
            {
                await _store.LoadCachedStateAsync().ConfigureAwait(false);
                if (_settingsStore == null) return;

                var servers = await _settingsStore.GetServersAsync().ConfigureAwait(false);
                var profile = servers.FirstOrDefault(s => s.IsDefault) ?? servers.FirstOrDefault();
                if (profile == null || string.IsNullOrWhiteSpace(profile.ServerUrl))
                {
                    _navigation?.NavigateToLogin();
                    return;
                }

                _dispatcher.Post(() =>
                {
                    ConnectionState = ConnectionState.Connecting;
                    ConnectionStatusText = "Connecting...";
                    SelfHeaderSubtitle = "Connecting...";
                });

                try
                {
                    await _store.ConnectAndSyncAsync(profile).ConfigureAwait(false);
                }
                catch
                {
                    await Task.Delay(900).ConfigureAwait(false);
                    await _store.ConnectAndSyncAsync(profile).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _dispatcher.Post(() =>
                {
                    ConnectionState = ConnectionState.Disconnected;
                    ConnectionStatusText = $"Offline ({ex.Message})";
                    SelfHeaderSubtitle = "Offline - tap Sync or Exit";
                });
            }
        }

        public async Task RefreshAllAsync()
        {
            try { await _store.RefreshSelfProfileAsync(); } catch { }
            await _store.RefreshDirectoryAsync();
            await _store.RefreshRecentConversationsAsync();
            await _store.RefreshTeamsAsync();
        }

        public async Task LogoutAsync()
        {
            await _store.DisconnectAsync();
            _navigation?.NavigateToLogin();
        }

        private void OnHubPlatformsChanged(object sender, EventArgs e)
        {
            _dispatcher.Post(() =>
            {
                RebuildPlatformFilters();
                OnPropertyChanged(nameof(IsHubMode));
                OnPropertyChanged(nameof(PlatformQrAlertText));
            });
        }

        private void RebuildPlatformFilters()
        {
            var current = _store.SelectedHubPlatformFilter ?? ChatList.SelectedPlatformFilter ?? "all";
            var desired = new List<HubPlatformFilterChip>
            {
                new HubPlatformFilterChip { Code = "all", Label = "All", IsSelected = string.Equals(current, "all", StringComparison.OrdinalIgnoreCase) }
            };

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "all" };
            var active = _store.ActiveHubPlatforms;
            if (active != null)
            {
                foreach (var p in active)
                {
                    if (p == null || string.IsNullOrWhiteSpace(p.Platform)) continue;
                    var code = p.Platform.ToLowerInvariant();
                    if (!seen.Add(code)) continue;
                    desired.Add(new HubPlatformFilterChip
                    {
                        Code = code,
                        Label = FormatPlatformLabel(code),
                        IsSelected = string.Equals(current, code, StringComparison.OrdinalIgnoreCase)
                    });
                }
            }

            if (active != null && active.Count > 0 && !seen.Contains(current))
            {
                current = "all";
                desired[0].IsSelected = true;
                _store.SelectedHubPlatformFilter = "all";
                ChatList.SelectedPlatformFilter = "all";
                Groups.SelectedPlatformFilter = "all";
            }
            else
            {
                ChatList.SelectedPlatformFilter = current;
                Groups.SelectedPlatformFilter = current;
            }

            PlatformFilters.Clear();
            foreach (var chip in desired)
            {
                PlatformFilters.Add(chip);
            }
            OnPropertyChanged(nameof(SelectedPlatformFilter));
        }

        private static string FormatPlatformLabel(string code)
        {
            switch ((code ?? string.Empty).ToLowerInvariant())
            {
                case "qq": return "QQ";
                case "teams": return "Teams";
                case "whatsapp": return "WhatsApp";
                case "line": return "LINE";
                case "telegram": return "Telegram";
                default: return code;
            }
        }

        private void OnSelfProfileUpdated(object sender, EventArgs e)
        {
            _dispatcher.Post(() =>
            {
                SyncHeaderFromStore();
                RebuildPlatformFilters();
                OnPropertyChanged(nameof(IsHubMode));
                OnPropertyChanged(nameof(PlatformQrAlertText));
            });
        }

        private void OnTeamsStateChanged(object sender, EventArgs e) => RebuildTeamsConversations();
        private void OnStoreConversationsChanged(object sender, EventArgs e) => RebuildTeamsConversations();

        private void RebuildTeamsConversations()
        {
            var connected = _store.IsTeamsConnected;
            var status = _store.TeamsStatusText ?? string.Empty;
            var teamsList = _store.GetConversationsSnapshot()
                .Where(c => !string.IsNullOrEmpty(c.Key.PeerId) && c.Key.PeerId.StartsWith("teams:", StringComparison.Ordinal))
                .ToList();
            _dispatcher.Post(() =>
            {
                IsTeamsConnected = connected;
                TeamsStatusText = status;
                ChatListViewModel.ReconcileConversations(TeamsConversations, teamsList);
            });
        }

        private void OnConnectionStateChanged(object sender, ConnectionChangedNotice notice)
        {
            _dispatcher.Post(() =>
            {
                ConnectionState = notice.State;
                ConnectionStatusText = string.IsNullOrEmpty(notice.Reason) ? notice.State.ToString() : $"{notice.State}: {notice.Reason}";
                SyncHeaderFromStore();
            });
        }

        private void SyncHeaderFromStore()
        {
            ConnectionState = _store.ConnectionState;
            ConnectionStatusText = !string.IsNullOrWhiteSpace(_store.LastConnectionReason)
                ? _store.LastConnectionReason
                : _store.ConnectionState.ToString();
            var self = _store.SelfProfile;
            if (self != null)
            {
                SelfDisplayName = !string.IsNullOrEmpty(self.Nickname)
                    ? (IsHubMode ? self.Nickname : $"{self.Nickname} ({self.UserId})")
                    : self.UserId;
                SelfAvatarUrl = self.AvatarUrl ?? string.Empty;
                SelfSignature = self.Signature ?? string.Empty;

                var metaParts = new List<string>();
                if (!string.IsNullOrEmpty(self.UserId)) metaParts.Add("QQ: " + self.UserId);
                if (!string.IsNullOrEmpty(self.Qid)) metaParts.Add("QID: " + self.Qid);
                if (self.Level > 0) metaParts.Add("Lv." + self.Level);
                SelfMetaSummary = string.Join(" · ", metaParts);

                if (!string.IsNullOrWhiteSpace(self.Signature))
                {
                    SelfHeaderSubtitle = _store.ConnectionState == ConnectionState.Connected
                        ? self.Signature
                        : $"{ConnectionStatusText} · {self.Signature}";
                }
                else
                {
                    SelfHeaderSubtitle = ConnectionStatusText;
                }
            }
            else
            {
                SelfHeaderSubtitle = ConnectionStatusText;
            }
        }

        public void Dispose()
        {
            _store.ConnectionStateChanged -= OnConnectionStateChanged;
            _store.SelfProfileUpdated -= OnSelfProfileUpdated;
            _store.TeamsStateChanged -= OnTeamsStateChanged;
            _store.ConversationsChanged -= OnStoreConversationsChanged;
            _store.HubPlatformsChanged -= OnHubPlatformsChanged;
            ChatList.Dispose();
            Contacts.Dispose();
            Groups.Dispose();
        }
    }

    public sealed class ContactListEntry
    {
        public bool IsHeader { get; set; }
        public string CategoryName { get; set; } = string.Empty;
        public int Count { get; set; }
        public bool IsExpanded { get; set; }
        public ContactInfo Contact { get; set; }
    }

    public sealed class ContactsViewModel : ObservableObject, IDisposable
    {
        private readonly ChatSessionStore _store;
        private readonly IUiDispatcher _dispatcher;
        private readonly INavigationService _navigation;
        private readonly HashSet<string> _expandedCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private string _searchQuery = string.Empty;
        private CancellationTokenSource _searchDebounceCts;
        private bool _hasInitializedExpanded;

        public ContactsViewModel(ChatSessionStore store, IUiDispatcher dispatcher = null, INavigationService navigation = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _dispatcher = dispatcher ?? new InlineUiDispatcher();
            _navigation = navigation;

            Contacts = new ObservableCollection<ContactInfo>();
            Entries = new ObservableCollection<ContactListEntry>();
            OpenContactCommand = new RelayCommand<ContactInfo>(OpenContact);
            ToggleCategoryCommand = new RelayCommand<string>(ToggleCategory);
            _store.DirectoryUpdated += OnDirectoryUpdated;
            Rebuild();
        }

        public ObservableCollection<ContactInfo> Contacts { get; }
        public ObservableCollection<ContactListEntry> Entries { get; }

        public string SearchQuery
        {
            get => _searchQuery;
            set
            {
                if (SetProperty(ref _searchQuery, value))
                {
                    ScheduleDebouncedRebuild();
                }
            }
        }

        public RelayCommand<ContactInfo> OpenContactCommand { get; }
        public RelayCommand<string> ToggleCategoryCommand { get; }

        public void ToggleCategory(string categoryName)
        {
            if (string.IsNullOrEmpty(categoryName)) return;
            if (!_expandedCategories.Remove(categoryName))
            {
                _expandedCategories.Add(categoryName);
            }
            Rebuild();
        }

        private void OpenContact(ContactInfo contact)
        {
            if (contact == null) return;
            var conv = _store.GetOrCreateConversation(new ConversationKey(ConversationType.Private, contact.UserId), contact.DisplayName);
            _navigation?.NavigateToChat(conv);
        }

        private void OnDirectoryUpdated(object sender, EventArgs e) => Rebuild();

        private void ScheduleDebouncedRebuild()
        {
            var prev = Interlocked.Exchange(ref _searchDebounceCts, null);
            if (prev != null)
            {
                try { prev.Cancel(); } catch { }
                prev.Dispose();
            }

            var cts = new CancellationTokenSource();
            _searchDebounceCts = cts;
            RunDebouncedAsync(cts.Token);
        }

        private async void RunDebouncedAsync(CancellationToken token)
        {
            try
            {
                await Task.Delay(200, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                {
                    Rebuild();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }

        private void Rebuild()
        {
            var all = _store.GetContactsSnapshot();
            var q = SearchQuery?.Trim();
            var isSearching = !string.IsNullOrEmpty(q);
            var filtered = !isSearching
                ? all
                : all.Where(c => c.DisplayName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 c.UserId.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();

            var grouped = filtered
                .GroupBy(c => string.IsNullOrWhiteSpace(c.CategoryName) ? "未分組" : c.CategoryName.Trim(), StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => string.Equals(g.Key, "未分組", StringComparison.OrdinalIgnoreCase) ? int.MaxValue : g.Min(c => c.CategoryOrder))
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (!_hasInitializedExpanded && !isSearching && grouped.Count > 0)
            {
                _expandedCategories.Add(grouped[0].Key);
                _hasInitializedExpanded = true;
            }

            var nextEntries = new List<ContactListEntry>();
            foreach (var g in grouped)
            {
                var expanded = isSearching || _expandedCategories.Contains(g.Key);
                nextEntries.Add(new ContactListEntry
                {
                    IsHeader = true,
                    CategoryName = g.Key,
                    Count = g.Count(),
                    IsExpanded = expanded
                });

                if (expanded)
                {
                    foreach (var c in g)
                    {
                        nextEntries.Add(new ContactListEntry
                        {
                            IsHeader = false,
                            CategoryName = g.Key,
                            Contact = c
                        });
                    }
                }
            }

            _dispatcher.Post(() =>
            {
                Contacts.Clear();
                foreach (var c in filtered) Contacts.Add(c);

                Entries.Clear();
                foreach (var entry in nextEntries) Entries.Add(entry);
            });
        }

        public void Dispose()
        {
            _store.DirectoryUpdated -= OnDirectoryUpdated;
            var prev = Interlocked.Exchange(ref _searchDebounceCts, null);
            if (prev != null)
            {
                try { prev.Cancel(); } catch { }
                prev.Dispose();
            }
        }
    }

    public sealed class GroupsViewModel : ObservableObject, IDisposable
    {
        private readonly ChatSessionStore _store;
        private readonly IUiDispatcher _dispatcher;
        private readonly INavigationService _navigation;
        private string _searchQuery = string.Empty;
        private string _selectedPlatformFilter = "all";

        public GroupsViewModel(ChatSessionStore store, IUiDispatcher dispatcher = null, INavigationService navigation = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _dispatcher = dispatcher ?? new InlineUiDispatcher();
            _navigation = navigation;

            Groups = new ObservableCollection<GroupInfo>();
            OpenGroupCommand = new RelayCommand<GroupInfo>(OpenGroup);
            _store.DirectoryUpdated += OnDirectoryUpdated;
            Rebuild();
        }

        public ObservableCollection<GroupInfo> Groups { get; }

        public string SearchQuery
        {
            get => _searchQuery;
            set
            {
                if (SetProperty(ref _searchQuery, value)) Rebuild();
            }
        }

        public string SelectedPlatformFilter
        {
            get => _selectedPlatformFilter;
            set
            {
                var normalized = string.IsNullOrWhiteSpace(value) ? "all" : value.Trim().ToLowerInvariant();
                if (SetProperty(ref _selectedPlatformFilter, normalized)) Rebuild();
            }
        }

        public RelayCommand<GroupInfo> OpenGroupCommand { get; }

        private void OpenGroup(GroupInfo group)
        {
            if (group == null) return;
            var conv = _store.GetOrCreateConversation(new ConversationKey(ConversationType.Group, group.GroupId), group.Name);
            _navigation?.NavigateToChat(conv);
        }

        private void OnDirectoryUpdated(object sender, EventArgs e) => Rebuild();

        private void Rebuild()
        {
            var all = _store.GetGroupsSnapshot();
            var isAllFilter = string.Equals(_selectedPlatformFilter, "all", StringComparison.OrdinalIgnoreCase);
            var q = SearchQuery?.Trim();
            var filtered = all.Where(g =>
            {
                if (!isAllFilter && !MatchesPlatformFilter(g.GroupId, _selectedPlatformFilter))
                {
                    return false;
                }
                if (!string.IsNullOrEmpty(q))
                {
                    return g.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                           g.GroupId.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
                }
                return true;
            }).ToList();

            _dispatcher.Post(() =>
            {
                Groups.Clear();
                foreach (var g in filtered) Groups.Add(g);
            });
        }

        private static bool MatchesPlatformFilter(string groupId, string filter)
        {
            if (string.IsNullOrEmpty(groupId) || string.IsNullOrEmpty(filter)) return false;
            var idx = groupId.IndexOf(':');
            if (idx <= 0) return string.Equals(filter, "qq", StringComparison.OrdinalIgnoreCase);
            var prefix = groupId.Substring(0, idx);
            return string.Equals(prefix, filter, StringComparison.OrdinalIgnoreCase);
        }

        public void Dispose() => _store.DirectoryUpdated -= OnDirectoryUpdated;
    }

    public sealed class SettingsViewModel : ObservableObject
    {
        private readonly ISettingsStore _settings;
        private readonly IUiDispatcher _dispatcher;
        private readonly ChatSessionStore _store;
        private AppPreferences _preferences = new AppPreferences();
        private string _statusText = string.Empty;

        public SettingsViewModel(ISettingsStore settings, IUiDispatcher dispatcher = null, ChatSessionStore store = null)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _dispatcher = dispatcher ?? new InlineUiDispatcher();
            _store = store;
            SaveCommand = new AsyncRelayCommand(SaveAsync);
        }

        public bool AutoLogin
        {
            get => _preferences.AutoLogin;
            set { _preferences.AutoLogin = value; OnPropertyChanged(); }
        }

        public bool LowBandwidthMode
        {
            get => _preferences.LowBandwidthMode;
            set { _preferences.LowBandwidthMode = value; OnPropertyChanged(); }
        }

        public bool EnterToSend
        {
            get => _preferences.EnterToSend;
            set { _preferences.EnterToSend = value; OnPropertyChanged(); }
        }

        public bool EnableNotifications
        {
            get => _preferences.EnableNotifications;
            set { _preferences.EnableNotifications = value; OnPropertyChanged(); }
        }

        public bool MuteAllGroupsByDefault
        {
            get => _preferences.MuteAllGroupsByDefault;
            set { _preferences.MuteAllGroupsByDefault = value; OnPropertyChanged(); }
        }

        public bool KeepBackgroundConnection
        {
            get => _preferences.KeepBackgroundConnection;
            set { _preferences.KeepBackgroundConnection = value; OnPropertyChanged(); }
        }

        public int FontScalePercent
        {
            get => _preferences.FontScalePercent;
            set { _preferences.FontScalePercent = value; OnPropertyChanged(); }
        }

        public string MediaTranscodeProxyUrl
        {
            get => _preferences.MediaTranscodeProxyUrl;
            set { _preferences.MediaTranscodeProxyUrl = (value ?? string.Empty).Trim().TrimEnd('/'); OnPropertyChanged(); }
        }

        public bool EnableTeamsBridge
        {
            get => _preferences.EnableTeamsBridge;
            set { _preferences.EnableTeamsBridge = value; OnPropertyChanged(); }
        }

        public string TeamsBridgeUrl
        {
            get => _preferences.TeamsBridgeUrl;
            set { _preferences.TeamsBridgeUrl = (value ?? string.Empty).Trim(); OnPropertyChanged(); }
        }

        public string TeamsBridgeToken
        {
            get => _preferences.TeamsBridgeToken;
            set { _preferences.TeamsBridgeToken = (value ?? string.Empty).Trim(); OnPropertyChanged(); }
        }

        public AsyncRelayCommand SaveCommand { get; }

        public string StatusText
        {
            get => _statusText;
            private set => SetProperty(ref _statusText, value);
        }

        public async Task LoadAsync()
        {
            var prefs = await _settings.GetPreferencesAsync();
            _dispatcher.Post(() =>
            {
                _preferences = prefs;
                OnPropertyChanged(nameof(AutoLogin));
                OnPropertyChanged(nameof(LowBandwidthMode));
                OnPropertyChanged(nameof(EnterToSend));
                OnPropertyChanged(nameof(EnableNotifications));
                OnPropertyChanged(nameof(MuteAllGroupsByDefault));
                OnPropertyChanged(nameof(KeepBackgroundConnection));
                OnPropertyChanged(nameof(FontScalePercent));
                OnPropertyChanged(nameof(MediaTranscodeProxyUrl));
                OnPropertyChanged(nameof(EnableTeamsBridge));
                OnPropertyChanged(nameof(TeamsBridgeUrl));
                OnPropertyChanged(nameof(TeamsBridgeToken));
                _store?.ApplyPreferences(_preferences);
            });
        }

        public async Task SaveAsync()
        {
            _store?.ApplyPreferences(_preferences);
            await _settings.SavePreferencesAsync(_preferences);
            _dispatcher.Post(() => StatusText = $"Saved ({DateTime.Now:HH:mm:ss})");
        }
    }
}
