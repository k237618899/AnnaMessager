using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Anna.Core.Domain;

namespace Anna.Core.Abstractions
{
    /// <summary>
    /// Marshals state mutations back to the platform UI thread when required.
    /// </summary>
    public interface IUiDispatcher
    {
        bool HasThreadAccess { get; }
        void Post(Action action);
    }

    /// <summary>
    /// Immediate inline dispatcher useful for unit tests and headless contexts.
    /// </summary>
    public sealed class InlineUiDispatcher : IUiDispatcher
    {
        public bool HasThreadAccess => true;
        public void Post(Action action) => action?.Invoke();
    }

    public sealed class AppPreferences
    {
        public bool AutoLogin { get; set; }
        public bool LowBandwidthMode { get; set; }
        public bool EnterToSend { get; set; } = true;
        public bool EnableNotifications { get; set; } = true;
        public bool MuteAllGroupsByDefault { get; set; }
        public bool KeepBackgroundConnection { get; set; }
        public int FontScalePercent { get; set; } = 100;
        public string MediaTranscodeProxyUrl { get; set; } = string.Empty;
        public string LastAccountId { get; set; } = string.Empty;
        public bool EnableTeamsBridge { get; set; }
        public string TeamsBridgeUrl { get; set; } = string.Empty;
        public string TeamsBridgeToken { get; set; } = string.Empty;
    }

    public interface ISettingsStore
    {
        Task<IList<ServerProfile>> GetServersAsync(CancellationToken cancellationToken = default(CancellationToken));
        Task SaveServersAsync(IList<ServerProfile> servers, CancellationToken cancellationToken = default(CancellationToken));
        Task<AppPreferences> GetPreferencesAsync(CancellationToken cancellationToken = default(CancellationToken));
        Task SavePreferencesAsync(AppPreferences preferences, CancellationToken cancellationToken = default(CancellationToken));
    }

    public interface IChatRepository
    {
        Task<IList<ConversationSummary>> LoadConversationsAsync(CancellationToken cancellationToken = default(CancellationToken));
        Task SaveConversationsAsync(IList<ConversationSummary> conversations, CancellationToken cancellationToken = default(CancellationToken));
        Task<IList<UnifiedMessage>> LoadMessagesAsync(ConversationKey key, int limit = 50, CancellationToken cancellationToken = default(CancellationToken));
        Task SaveMessagesAsync(ConversationKey key, IList<UnifiedMessage> messages, CancellationToken cancellationToken = default(CancellationToken));
        Task<IList<ContactInfo>> LoadContactsAsync(CancellationToken cancellationToken = default(CancellationToken));
        Task SaveContactsAsync(IList<ContactInfo> contacts, CancellationToken cancellationToken = default(CancellationToken));
        Task<IList<GroupInfo>> LoadGroupsAsync(CancellationToken cancellationToken = default(CancellationToken));
        Task SaveGroupsAsync(IList<GroupInfo> groups, CancellationToken cancellationToken = default(CancellationToken));
    }

    public interface IScopedChatRepository : IChatRepository
    {
        void SetAccountScope(string scopeKey);
    }

    public interface INotificationService
    {
        void ShowMessageNotification(ConversationSummary conversation, UnifiedMessage message);
    }

    public interface INavigationService
    {
        void NavigateToMain();
        void NavigateToLogin();
        void NavigateToServerSettings();
        void NavigateToChat(ConversationSummary conversation);
        void GoBack();
    }
}
