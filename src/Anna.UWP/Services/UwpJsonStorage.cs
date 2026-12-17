using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Anna.Core.Abstractions;
using Anna.Core.Domain;
using Newtonsoft.Json;

namespace Anna.UWP.Services
{
    /// <summary>
    /// Lightweight JSON-backed settings and chat cache storage in LocalFolder (avoids native SQLite issues on WP ARM32).
    /// </summary>
    public sealed class UwpJsonStorage : ISettingsStore, IScopedChatRepository
    {
        private readonly string _rootDir;
        private string _dataDir;
        private string _messagesDir;
        private readonly SemaphoreSlim _ioLock = new SemaphoreSlim(1, 1);

        public UwpJsonStorage()
        {
            _rootDir = Path.Combine(ApplicationData.Current.LocalFolder.Path, "AnnaCache");
            _dataDir = _rootDir;
            _messagesDir = Path.Combine(_rootDir, "Messages");
            Directory.CreateDirectory(_rootDir);
            Directory.CreateDirectory(_messagesDir);
        }

        public void SetAccountScope(string scopeKey)
        {
            var safe = string.IsNullOrWhiteSpace(scopeKey)
                ? "default"
                : new string(scopeKey.Trim().Select(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '_').ToArray());
            _ioLock.Wait();
            try
            {
                _dataDir = Path.Combine(_rootDir, "Accounts", safe);
                _messagesDir = Path.Combine(_dataDir, "Messages");
                Directory.CreateDirectory(_dataDir);
                Directory.CreateDirectory(_messagesDir);
            }
            finally
            {
                _ioLock.Release();
            }
        }

        public Task<IList<ServerProfile>> GetServersAsync(CancellationToken cancellationToken = default(CancellationToken))
            => ReadListAsync<ServerProfile>("servers.json", cancellationToken);

        public Task SaveServersAsync(IList<ServerProfile> servers, CancellationToken cancellationToken = default(CancellationToken))
            => WriteJsonAsync("servers.json", servers ?? new List<ServerProfile>(), cancellationToken);

        public Task<AppPreferences> GetPreferencesAsync(CancellationToken cancellationToken = default(CancellationToken))
            => ReadObjectAsync<AppPreferences>("preferences.json", () => new AppPreferences(), cancellationToken);

        public Task SavePreferencesAsync(AppPreferences preferences, CancellationToken cancellationToken = default(CancellationToken))
            => WriteJsonAsync("preferences.json", preferences ?? new AppPreferences(), cancellationToken);

        public Task<IList<ConversationSummary>> LoadConversationsAsync(CancellationToken cancellationToken = default(CancellationToken))
            => ReadListAsync<ConversationSummary>("conversations.json", cancellationToken);

        public Task SaveConversationsAsync(IList<ConversationSummary> conversations, CancellationToken cancellationToken = default(CancellationToken))
            => WriteJsonAsync("conversations.json", conversations ?? new List<ConversationSummary>(), cancellationToken);

        public async Task<IList<UnifiedMessage>> LoadMessagesAsync(ConversationKey key, int limit = 50, CancellationToken cancellationToken = default(CancellationToken))
        {
            var file = GetMessageFileName(key);
            var list = await ReadListAsync<UnifiedMessage>(file, cancellationToken, useMessagesDir: true).ConfigureAwait(false);
            if (list.Count <= limit) return list;
            return list.Skip(list.Count - limit).ToList();
        }

        public Task SaveMessagesAsync(ConversationKey key, IList<UnifiedMessage> messages, CancellationToken cancellationToken = default(CancellationToken))
        {
            // Cap persisted cache per conversation to keep WP storage/RAM fast.
            var trimmed = messages != null && messages.Count > 200
                ? messages.Skip(messages.Count - 200).ToList()
                : (messages != null ? messages.ToList() : new List<UnifiedMessage>());
            return WriteJsonAsync(GetMessageFileName(key), trimmed, cancellationToken, useMessagesDir: true);
        }

        public Task<IList<ContactInfo>> LoadContactsAsync(CancellationToken cancellationToken = default(CancellationToken))
            => ReadListAsync<ContactInfo>("contacts.json", cancellationToken);

        public Task SaveContactsAsync(IList<ContactInfo> contacts, CancellationToken cancellationToken = default(CancellationToken))
            => WriteJsonAsync("contacts.json", contacts ?? new List<ContactInfo>(), cancellationToken);

        public Task<IList<GroupInfo>> LoadGroupsAsync(CancellationToken cancellationToken = default(CancellationToken))
            => ReadListAsync<GroupInfo>("groups.json", cancellationToken);

        public Task SaveGroupsAsync(IList<GroupInfo> groups, CancellationToken cancellationToken = default(CancellationToken))
            => WriteJsonAsync("groups.json", groups ?? new List<GroupInfo>(), cancellationToken);

        private async Task<IList<T>> ReadListAsync<T>(string fileName, CancellationToken ct, bool useMessagesDir = false)
        {
            var result = await ReadObjectAsync<List<T>>(fileName, () => new List<T>(), ct, useMessagesDir).ConfigureAwait(false);
            return result;
        }

        private async Task<T> ReadObjectAsync<T>(string fileName, Func<T> fallbackFactory, CancellationToken ct, bool useMessagesDir = false)
        {
            var path = Path.Combine(useMessagesDir ? _messagesDir : (fileName == "servers.json" || fileName == "preferences.json" ? _rootDir : _dataDir), fileName);
            await _ioLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!File.Exists(path)) return fallbackFactory();
                var json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json)) return fallbackFactory();
                var parsed = JsonConvert.DeserializeObject<T>(json, JsonSettings);
                return parsed != null ? parsed : fallbackFactory();
            }
            catch
            {
                return fallbackFactory();
            }
            finally
            {
                _ioLock.Release();
            }
        }

        private async Task WriteJsonAsync(string fileName, object value, CancellationToken ct, bool useMessagesDir = false)
        {
            var path = Path.Combine(useMessagesDir ? _messagesDir : (fileName == "servers.json" || fileName == "preferences.json" ? _rootDir : _dataDir), fileName);
            var json = JsonConvert.SerializeObject(value, JsonSettings);
            await _ioLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                File.WriteAllText(path, json);
            }
            catch
            {
            }
            finally
            {
                _ioLock.Release();
            }
        }

        private static string GetMessageFileName(ConversationKey key)
        {
            var safePeer = new string((key.PeerId ?? "unknown").Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());
            return $"{key.Type}_{safePeer}.json";
        }

        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            TypeNameHandling = TypeNameHandling.Auto
        };
    }
}
