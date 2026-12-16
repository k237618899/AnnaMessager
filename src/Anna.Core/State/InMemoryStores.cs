using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anna.Core.Abstractions;
using Anna.Core.Domain;

namespace Anna.Core.State
{
    public sealed class InMemoryChatRepository : IChatRepository
    {
        private readonly object _lock = new object();
        private List<ConversationSummary> _conversations = new List<ConversationSummary>();
        private readonly Dictionary<ConversationKey, List<UnifiedMessage>> _messages = new Dictionary<ConversationKey, List<UnifiedMessage>>();
        private List<ContactInfo> _contacts = new List<ContactInfo>();
        private List<GroupInfo> _groups = new List<GroupInfo>();

        public Task<IList<ConversationSummary>> LoadConversationsAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            lock (_lock)
            {
                IList<ConversationSummary> copy = _conversations.ToList();
                return Task.FromResult(copy);
            }
        }

        public Task SaveConversationsAsync(IList<ConversationSummary> conversations, CancellationToken cancellationToken = default(CancellationToken))
        {
            lock (_lock)
            {
                _conversations = conversations?.ToList() ?? new List<ConversationSummary>();
            }
            return Task.FromResult(true);
        }

        public Task<IList<UnifiedMessage>> LoadMessagesAsync(ConversationKey key, int limit = 50, CancellationToken cancellationToken = default(CancellationToken))
        {
            lock (_lock)
            {
                if (_messages.TryGetValue(key, out var list))
                {
                    IList<UnifiedMessage> slice = list.Skip(System.Math.Max(0, list.Count - limit)).ToList();
                    return Task.FromResult(slice);
                }
                return Task.FromResult<IList<UnifiedMessage>>(new List<UnifiedMessage>());
            }
        }

        public Task SaveMessagesAsync(ConversationKey key, IList<UnifiedMessage> messages, CancellationToken cancellationToken = default(CancellationToken))
        {
            lock (_lock)
            {
                _messages[key] = messages?.ToList() ?? new List<UnifiedMessage>();
            }
            return Task.FromResult(true);
        }

        public Task<IList<ContactInfo>> LoadContactsAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            lock (_lock)
            {
                IList<ContactInfo> copy = _contacts.ToList();
                return Task.FromResult(copy);
            }
        }

        public Task SaveContactsAsync(IList<ContactInfo> contacts, CancellationToken cancellationToken = default(CancellationToken))
        {
            lock (_lock)
            {
                _contacts = contacts?.ToList() ?? new List<ContactInfo>();
            }
            return Task.FromResult(true);
        }

        public Task<IList<GroupInfo>> LoadGroupsAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            lock (_lock)
            {
                IList<GroupInfo> copy = _groups.ToList();
                return Task.FromResult(copy);
            }
        }

        public Task SaveGroupsAsync(IList<GroupInfo> groups, CancellationToken cancellationToken = default(CancellationToken))
        {
            lock (_lock)
            {
                _groups = groups?.ToList() ?? new List<GroupInfo>();
            }
            return Task.FromResult(true);
        }
    }

    public sealed class InMemorySettingsStore : ISettingsStore
    {
        private List<ServerProfile> _servers = new List<ServerProfile>();
        private AppPreferences _preferences = new AppPreferences();

        public Task<IList<ServerProfile>> GetServersAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            IList<ServerProfile> copy = _servers.ToList();
            return Task.FromResult(copy);
        }

        public Task SaveServersAsync(IList<ServerProfile> servers, CancellationToken cancellationToken = default(CancellationToken))
        {
            _servers = servers?.ToList() ?? new List<ServerProfile>();
            return Task.FromResult(true);
        }

        public Task<AppPreferences> GetPreferencesAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            return Task.FromResult(_preferences);
        }

        public Task SavePreferencesAsync(AppPreferences preferences, CancellationToken cancellationToken = default(CancellationToken))
        {
            _preferences = preferences ?? new AppPreferences();
            return Task.FromResult(true);
        }
    }
}
