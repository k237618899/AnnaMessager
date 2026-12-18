using System;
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
    public sealed class ChatListViewModel : ObservableObject, IDisposable
    {
        private readonly ChatSessionStore _store;
        private readonly IUiDispatcher _dispatcher;
        private readonly INavigationService _navigation;

        private string _searchQuery = string.Empty;
        private bool _showUnreadOnly;
        private bool _isRefreshing;
        private string _selectedPlatformFilter = "all";

        public ChatListViewModel(
            ChatSessionStore store,
            IUiDispatcher dispatcher = null,
            INavigationService navigation = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _dispatcher = dispatcher ?? new InlineUiDispatcher();
            _navigation = navigation;

            Conversations = new ObservableCollection<ConversationSummary>();
            OpenConversationCommand = new RelayCommand<ConversationSummary>(OpenConversation);
            TogglePinCommand = new RelayCommand<ConversationSummary>(c => { if (c != null) _store.TogglePin(c.Key); });
            ToggleMuteCommand = new RelayCommand<ConversationSummary>(c => { if (c != null) _store.ToggleMute(c.Key); });
            RefreshCommand = new AsyncRelayCommand(RefreshAsync);

            _store.ConversationsChanged += OnConversationsChanged;
            _store.CapabilitiesChanged += OnCapabilitiesChanged;
            RebuildFilteredList();
        }

        public ObservableCollection<ConversationSummary> Conversations { get; }

        public bool ShowNoRecentContactsHint => Conversations.Count == 0 && !_store.Capabilities.SupportsRecentContacts;

        public string SearchQuery
        {
            get => _searchQuery;
            set
            {
                if (SetProperty(ref _searchQuery, value))
                {
                    RebuildFilteredList();
                }
            }
        }

        public bool ShowUnreadOnly
        {
            get => _showUnreadOnly;
            set
            {
                if (SetProperty(ref _showUnreadOnly, value))
                {
                    RebuildFilteredList();
                }
            }
        }

        public bool IsRefreshing
        {
            get => _isRefreshing;
            set => SetProperty(ref _isRefreshing, value);
        }

        public string SelectedPlatformFilter
        {
            get => _selectedPlatformFilter;
            set
            {
                var normalized = string.IsNullOrWhiteSpace(value) ? "all" : value.ToLowerInvariant();
                if (SetProperty(ref _selectedPlatformFilter, normalized))
                {
                    RebuildFilteredList();
                }
            }
        }

        public RelayCommand<ConversationSummary> OpenConversationCommand { get; }
        public RelayCommand<ConversationSummary> TogglePinCommand { get; }
        public RelayCommand<ConversationSummary> ToggleMuteCommand { get; }
        public AsyncRelayCommand RefreshCommand { get; }

        public event EventHandler<ConversationSummary> ConversationSelected;

        public void OpenConversation(ConversationSummary conversation)
        {
            if (conversation == null) return;
            _store.SetActiveConversation(conversation.Key);
            ConversationSelected?.Invoke(this, conversation);
            _navigation?.NavigateToChat(conversation);
        }

        public async Task RefreshAsync()
        {
            IsRefreshing = true;
            try
            {
                await _store.RefreshRecentConversationsAsync();
            }
            finally
            {
                IsRefreshing = false;
            }
        }

        private void OnConversationsChanged(object sender, EventArgs e)
        {
            RebuildFilteredList();
        }

        private void OnCapabilitiesChanged(object sender, EventArgs e)
        {
            _dispatcher.Post(() => OnPropertyChanged(nameof(ShowNoRecentContactsHint)));
        }

        private void RebuildFilteredList()
        {
            var isHub = _store.IsHubMode;
            var isAllFilter = string.Equals(_selectedPlatformFilter, "all", StringComparison.OrdinalIgnoreCase);
            var snapshot = _store.GetConversationsSnapshot()
                .Where(c => isHub || string.IsNullOrEmpty(c.Key.PeerId) || !c.Key.PeerId.StartsWith("teams:", StringComparison.Ordinal))
                .ToList();
            var query = SearchQuery?.Trim();

            var filtered = snapshot.Where(c =>
            {
                if (!isAllFilter && !string.Equals(c.PlatformCode, _selectedPlatformFilter, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                if (ShowUnreadOnly && c.UnreadCount <= 0) return false;
                if (!string.IsNullOrEmpty(query))
                {
                    var matchTitle = !string.IsNullOrEmpty(c.Title) &&
                        c.Title.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    var matchId = c.Key.PeerId.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!matchTitle && !matchId) return false;
                }
                return true;
            }).ToList();

            _dispatcher.Post(() =>
            {
                foreach (var item in filtered)
                {
                    item.IsAllPlatformFilterActive = isAllFilter;
                }
                ReconcileConversations(Conversations, filtered);
                OnPropertyChanged(nameof(ShowNoRecentContactsHint));
            });
        }

        internal static void ReconcileConversations(ObservableCollection<ConversationSummary> current, IList<ConversationSummary> targetList)
        {
            if (targetList.Count == 0)
            {
                if (current.Count > 0)
                {
                    current.Clear();
                }
                return;
            }

            var targetKeys = new HashSet<ConversationKey>(targetList.Select(t => t.Key));
            for (int i = current.Count - 1; i >= 0; i--)
            {
                if (!targetKeys.Contains(current[i].Key))
                {
                    current.RemoveAt(i);
                }
            }

            for (int targetIdx = 0; targetIdx < targetList.Count; targetIdx++)
            {
                var desired = targetList[targetIdx];
                if (targetIdx < current.Count && current[targetIdx].Key == desired.Key)
                {
                    current[targetIdx].SyncFrom(desired);
                    continue;
                }

                var existingIdx = -1;
                for (int j = targetIdx + 1; j < current.Count; j++)
                {
                    if (current[j].Key == desired.Key)
                    {
                        existingIdx = j;
                        break;
                    }
                }

                if (existingIdx >= 0)
                {
                    current[existingIdx].SyncFrom(desired);
                    current.Move(existingIdx, targetIdx);
                }
                else
                {
                    current.Insert(targetIdx, desired);
                }
            }
        }

        public void Dispose()
        {
            _store.ConversationsChanged -= OnConversationsChanged;
            _store.CapabilitiesChanged -= OnCapabilitiesChanged;
        }
    }
}
