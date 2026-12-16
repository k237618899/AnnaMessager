using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Anna.Core.Domain;

namespace Anna.Core.Abstractions
{
    /// <summary>
    /// Unified protocol driver interface isolating OneBot 11, Milky, and future backends from UI and state layers.
    /// </summary>
    public interface IChatBackend : IDisposable
    {
        BackendProtocol Protocol { get; }
        BackendCapabilities Capabilities { get; }
        ConnectionState ConnectionState { get; }
        SelfProfile CurrentUser { get; }

        event EventHandler<ConnectionChangedNotice> ConnectionStateChanged;
        event EventHandler<UnifiedMessage> MessageReceived;
        event EventHandler<MessageRecalledNotice> MessageRecalled;

        Task ConnectAsync(ServerProfile profile, CancellationToken cancellationToken = default(CancellationToken));
        Task DisconnectAsync(CancellationToken cancellationToken = default(CancellationToken));

        Task<SelfProfile> GetSelfProfileAsync(CancellationToken cancellationToken = default(CancellationToken));
        Task<IList<ConversationSummary>> GetRecentConversationsAsync(int limit = 50, CancellationToken cancellationToken = default(CancellationToken));
        Task<IList<ContactInfo>> GetFriendsAsync(bool forceRefresh = false, CancellationToken cancellationToken = default(CancellationToken));
        Task<IList<GroupInfo>> GetGroupsAsync(bool forceRefresh = false, CancellationToken cancellationToken = default(CancellationToken));
        Task<IList<GroupMemberInfo>> GetGroupMembersAsync(string groupId, bool forceRefresh = false, CancellationToken cancellationToken = default(CancellationToken));

        Task<HistoryPage> GetHistoryAsync(
            ConversationKey conversation,
            string cursor = null,
            int count = 20,
            CancellationToken cancellationToken = default(CancellationToken));

        Task<UnifiedMessage> GetMessageAsync(
            ConversationKey conversation,
            string messageId,
            CancellationToken cancellationToken = default(CancellationToken));

        Task<SendMessageResult> SendMessageAsync(
            ConversationKey conversation,
            IList<UnifiedSegment> segments,
            CancellationToken cancellationToken = default(CancellationToken));

        Task<bool> RecallMessageAsync(
            ConversationKey conversation,
            string messageId,
            CancellationToken cancellationToken = default(CancellationToken));

        Task<bool> MarkAsReadAsync(
            ConversationKey conversation,
            string upToMessageId = null,
            CancellationToken cancellationToken = default(CancellationToken));

        Task<string> ResolveMediaUrlAsync(
            string resourceId,
            CancellationToken cancellationToken = default(CancellationToken));

        Task<IList<string>> GetCustomStickersAsync(
            int count = 48,
            CancellationToken cancellationToken = default(CancellationToken));

        Task<IList<UnifiedMessage>> GetForwardMessagesAsync(
            string forwardId,
            CancellationToken cancellationToken = default(CancellationToken));

        Task<string> ResolveFileUrlAsync(
            ConversationKey conversation,
            FileSegment file,
            CancellationToken cancellationToken = default(CancellationToken));

        Task<SendMessageResult> UploadFileAsync(
            ConversationKey conversation,
            string fileName,
            string base64Data,
            CancellationToken cancellationToken = default(CancellationToken));
    }

    public interface IChatBackendFactory
    {
        IChatBackend Create(BackendProtocol protocol);
    }
}
