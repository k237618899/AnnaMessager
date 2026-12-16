using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anna.Core.Abstractions;
using Anna.Core.Domain;

namespace Anna.Core.State
{
    /// <summary>
    /// Performs a lightweight one-shot poll of recent unread messages for background TimeTrigger tasks.
    /// </summary>
    public static class BackgroundCheckRunner
    {
        private const int MaxPolledConversations = 6;
        private const int MaxToastsPerConversation = 2;

        public static async Task<int> CheckForNewMessagesAsync(
            ISettingsStore settings,
            IChatRepository repository,
            IChatBackendFactory backendFactory,
            INotificationService notifications,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (settings == null || repository == null || backendFactory == null || notifications == null)
            {
                return 0;
            }

            var prefs = await settings.GetPreferencesAsync(cancellationToken).ConfigureAwait(false);
            if (prefs == null || !prefs.EnableNotifications || prefs.KeepBackgroundConnection)
            {
                return 0;
            }

            var servers = await settings.GetServersAsync(cancellationToken).ConfigureAwait(false);
            var activeProfile = servers?.FirstOrDefault(s => s.IsDefault) ?? servers?.FirstOrDefault();
            if (activeProfile == null || string.IsNullOrWhiteSpace(activeProfile.ServerUrl))
            {
                return 0;
            }

            var cachedConvs = (await repository.LoadConversationsAsync(cancellationToken).ConfigureAwait(false))?.ToList()
                              ?? new List<ConversationSummary>();
            if (cachedConvs.Count == 0)
            {
                return 0;
            }

            foreach (var c in cachedConvs)
            {
                c.SuppressNotifications = true;
            }

            var pollProfile = new ServerProfile
            {
                Id = activeProfile.Id,
                Name = activeProfile.Name,
                Protocol = activeProfile.Protocol,
                ServerUrl = activeProfile.ServerUrl,
                EventWebSocketUrl = activeProfile.EventWebSocketUrl,
                AccessToken = activeProfile.AccessToken,
                RequestTimeoutSeconds = 8,
                AutoReconnect = false,
                HeartbeatTimeoutSeconds = 0,
                IsDefault = activeProfile.IsDefault
            };

            var backend = backendFactory.Create(pollProfile.Protocol);
            var notifiedCount = 0;
            var cacheDirty = false;

            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
                var ct = timeoutCts.Token;

                try
                {
                    await backend.ConnectAsync(pollProfile, ct).ConfigureAwait(false);
                    try
                    {
                        await backend.GetSelfProfileAsync(ct).ConfigureAwait(false);
                    }
                    catch
                    {
                    }

                    var byKey = cachedConvs.ToDictionary(c => c.Key);
                    var recents = await backend.GetRecentConversationsAsync(20, ct).ConfigureAwait(false);

                    if (recents != null && recents.Count > 0)
                    {
                        foreach (var item in recents)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (!item.Key.IsValid) continue;

                            byKey.TryGetValue(item.Key, out var existing);
                            var isMuted = existing != null
                                ? existing.IsMuted
                                : (item.Key.Type == ConversationType.Group && prefs.MuteAllGroupsByDefault);

                            var isNewer = existing != null
                                ? IsNewerSummary(existing, item)
                                : item.LastMessageTime >= DateTimeOffset.UtcNow.AddMinutes(-20);

                            if (!isNewer) continue;

                            var summary = existing ?? new ConversationSummary
                            {
                                SuppressNotifications = true,
                                Key = item.Key,
                                Title = string.IsNullOrEmpty(item.Title) ? item.Key.PeerId : item.Title,
                                AvatarUrl = item.AvatarUrl,
                                IsMuted = isMuted
                            };
                            if (existing == null)
                            {
                                cachedConvs.Add(summary);
                                byKey[item.Key] = summary;
                            }

                            summary.LastMessageTime = item.LastMessageTime;
                            summary.LastMessagePreview = SegmentPreviewFormatter.ToSingleLinePreview(item.LastMessagePreview);
                            if (!string.IsNullOrEmpty(item.LastMessageId))
                            {
                                summary.LastMessageId = item.LastMessageId;
                            }
                            summary.UnreadCount++;
                            cacheDirty = true;

                            if (!isMuted)
                            {
                                var synthMsg = new UnifiedMessage
                                {
                                    Conversation = item.Key,
                                    MessageId = item.LastMessageId,
                                    Timestamp = item.LastMessageTime,
                                    Segments =
                                    {
                                        new TextSegment { Text = item.LastMessagePreview ?? string.Empty }
                                    }
                                };
                                notifications.ShowMessageNotification(summary, synthMsg);
                                notifiedCount++;
                            }
                        }
                    }
                    else if (backend.Capabilities.SupportsRemoteHistory)
                    {
                        var candidates = cachedConvs
                            .Where(c => !c.IsMuted && !(c.Key.Type == ConversationType.Group && prefs.MuteAllGroupsByDefault))
                            .OrderByDescending(c => c.LastMessageTime)
                            .Take(MaxPolledConversations)
                            .ToList();

                        foreach (var conv in candidates)
                        {
                            ct.ThrowIfCancellationRequested();
                            HistoryPage page = null;
                            try
                            {
                                page = await backend.GetHistoryAsync(conv.Key, null, 5, ct).ConfigureAwait(false);
                            }
                            catch
                            {
                                continue;
                            }

                            if (page?.Messages == null || page.Messages.Count == 0) continue;

                            var ordered = page.Messages.OrderBy(m => m.Timestamp).ToList();
                            var newMsgs = ExtractNewMessages(conv, ordered);
                            if (newMsgs.Count == 0) continue;

                            var lastMsg = newMsgs[newMsgs.Count - 1];
                            conv.LastMessageTime = lastMsg.Timestamp > conv.LastMessageTime ? lastMsg.Timestamp : conv.LastMessageTime;
                            if (!string.IsNullOrEmpty(lastMsg.MessageId))
                            {
                                conv.LastMessageId = lastMsg.MessageId;
                            }
                            conv.LastMessagePreview = SegmentPreviewFormatter.ToSingleLinePreview(
                                SegmentPreviewFormatter.FormatFriendlyPreview(lastMsg));

                            var unreadAdditions = newMsgs.Where(m => !m.IsFromSelf).ToList();
                            if (unreadAdditions.Count > 0)
                            {
                                conv.UnreadCount += unreadAdditions.Count;
                                var toNotify = unreadAdditions.Count > MaxToastsPerConversation
                                    ? unreadAdditions.Skip(unreadAdditions.Count - MaxToastsPerConversation)
                                    : unreadAdditions;
                                foreach (var msg in toNotify)
                                {
                                    notifications.ShowMessageNotification(conv, msg);
                                    notifiedCount++;
                                }
                            }
                            cacheDirty = true;
                        }
                    }

                    if (cacheDirty)
                    {
                        await repository.SaveConversationsAsync(cachedConvs, ct).ConfigureAwait(false);
                    }
                }
                catch
                {
                }
                finally
                {
                    try { await backend.DisconnectAsync().ConfigureAwait(false); } catch { }
                    try { backend.Dispose(); } catch { }
                }
            }

            return notifiedCount;
        }

        private static bool IsNewerSummary(ConversationSummary existing, ConversationSummary incoming)
        {
            if (incoming.LastMessageTime > existing.LastMessageTime) return true;
            return !string.IsNullOrEmpty(incoming.LastMessageId)
                && !string.Equals(incoming.LastMessageId, existing.LastMessageId, StringComparison.Ordinal)
                && incoming.LastMessageTime >= existing.LastMessageTime;
        }

        private static List<UnifiedMessage> ExtractNewMessages(ConversationSummary baseline, IList<UnifiedMessage> ordered)
        {
            if (!string.IsNullOrEmpty(baseline.LastMessageId))
            {
                for (var i = ordered.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(ordered[i].MessageId, baseline.LastMessageId, StringComparison.Ordinal))
                    {
                        return ordered.Skip(i + 1).ToList();
                    }
                }
            }

            var result = new List<UnifiedMessage>();
            foreach (var msg in ordered)
            {
                if (msg.Timestamp > baseline.LastMessageTime)
                {
                    result.Add(msg);
                }
                else if (msg.Timestamp == baseline.LastMessageTime
                    && !string.IsNullOrEmpty(msg.MessageId)
                    && !string.Equals(msg.MessageId, baseline.LastMessageId, StringComparison.Ordinal)
                    && !msg.IsFromSelf)
                {
                    result.Add(msg);
                }
            }
            return result;
        }
    }
}
