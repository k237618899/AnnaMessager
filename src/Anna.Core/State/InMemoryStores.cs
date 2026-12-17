using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anna.Core.Abstractions;
using Anna.Core.Domain;

namespace Anna.Core.State
{
    public sealed class InMemoryChatRepository : IScopedChatRepository
    {
        private sealed class ScopeBucket
        {
            public List<ConversationSummary> Conversations = new List<ConversationSummary>();
            public readonly Dictionary<ConversationKey, List<UnifiedMessage>> Messages = new Dictionary<ConversationKey, List<UnifiedMessage>>();
            public List<ContactInfo> Contacts = new List<ContactInfo>();
            public List<GroupInfo> Groups = new List<GroupInfo>();
        }

        private readonly object _lock = new object();
        private readonly Dictionary<string, ScopeBucket> _buckets = new Dictionary<string, ScopeBucket>(System.StringComparer.Ordinal);
        private string _scopeKey = "__default__";

        public void SetAccountScope(string scopeKey)
        {
            lock (_lock)
            {
                _scopeKey = string.IsNullOrWhiteSpace(scopeKey) ? "__default__" : scopeKey.Trim();
            }
        }

        private ScopeBucket GetBucket()
        {
            if (!_buckets.TryGetValue(_scopeKey, out var bucket))
            {
                bucket = new ScopeBucket();
                _buckets[_scopeKey] = bucket;
            }
            return bucket;
        }

        public Task<IList<ConversationSummary>> LoadConversationsAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            lock (_lock)
            {
                IList<ConversationSummary> copy = GetBucket().Conversations.ToList();
                return Task.FromResult(copy);
            }
        }

        public Task SaveConversationsAsync(IList<ConversationSummary> conversations, CancellationToken cancellationToken = default(CancellationToken))
        {
            lock (_lock)
            {
                GetBucket().Conversations = conversations?.ToList() ?? new List<ConversationSummary>();
            }
            return Task.FromResult(true);
        }

        public Task<IList<UnifiedMessage>> LoadMessagesAsync(ConversationKey key, int limit = 50, CancellationToken cancellationToken = default(CancellationToken))
        {
            lock (_lock)
            {
                if (GetBucket().Messages.TryGetValue(key, out var list))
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
                GetBucket().Messages[key] = messages?.ToList() ?? new List<UnifiedMessage>();
            }
            return Task.FromResult(true);
        }

        public Task<IList<ContactInfo>> LoadContactsAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            lock (_lock)
            {
                IList<ContactInfo> copy = GetBucket().Contacts.ToList();
                return Task.FromResult(copy);
            }
        }

        public Task SaveContactsAsync(IList<ContactInfo> contacts, CancellationToken cancellationToken = default(CancellationToken))
        {
            lock (_lock)
            {
                GetBucket().Contacts = contacts?.ToList() ?? new List<ContactInfo>();
            }
            return Task.FromResult(true);
        }

        public Task<IList<GroupInfo>> LoadGroupsAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            lock (_lock)
            {
                IList<GroupInfo> copy = GetBucket().Groups.ToList();
                return Task.FromResult(copy);
            }
        }

        public Task SaveGroupsAsync(IList<GroupInfo> groups, CancellationToken cancellationToken = default(CancellationToken))
        {
            lock (_lock)
            {
                GetBucket().Groups = groups?.ToList() ?? new List<GroupInfo>();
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
