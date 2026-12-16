using System;
using Android.App;
using Android.Content;
using Anna.Core.Abstractions;
using Anna.Core.Domain;

namespace Anna.Android.Services
{
    public sealed class AndroidNotificationService : INotificationService
    {
        private const string ChannelId = "anna_messages";
        private readonly Context _context;
        private readonly NotificationManager? _manager;
        private int _nextId = 1000;

        public AndroidNotificationService(Context context)
        {
            _context = context.ApplicationContext ?? context;
            _manager = _context.GetSystemService(Context.NotificationService) as NotificationManager;
            EnsureChannel();
        }

        private void EnsureChannel()
        {
            if (_manager == null || !OperatingSystem.IsAndroidVersionAtLeast(26)) return;
            var channel = new NotificationChannel(ChannelId, "Messages", NotificationImportance.Default)
            {
                Description = "Incoming QQ messages"
            };
            _manager.CreateNotificationChannel(channel);
        }

        public void ShowMessageNotification(ConversationSummary conversation, UnifiedMessage message)
        {
            if (_manager == null) return;
            try
            {
                var title = conversation?.Title ?? "New Message";
                var prefix = !string.IsNullOrEmpty(message?.SenderName) ? message!.SenderName + ": " : string.Empty;
                var text = prefix + (message?.GetPreviewText() ?? string.Empty);

                Notification.Builder builder;
                if (OperatingSystem.IsAndroidVersionAtLeast(26))
                {
                    builder = new Notification.Builder(_context, ChannelId);
                }
                else
                {
#pragma warning disable CA1422
                    builder = new Notification.Builder(_context);
#pragma warning restore CA1422
                }

                builder
                    .SetContentTitle(title)
                    .SetContentText(text)
                    .SetSmallIcon(global::Android.Resource.Drawable.SymActionChat)
                    .SetAutoCancel(true);

                _manager.Notify(System.Threading.Interlocked.Increment(ref _nextId), builder.Build());
            }
            catch
            {
            }
        }
    }
}
