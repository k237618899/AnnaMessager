using System.Net;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;
using Anna.Core.Abstractions;
using Anna.Core.Domain;

namespace Anna.UWP.Services
{
    public sealed class UwpToastNotificationService : INotificationService
    {
        public void ShowMessageNotification(ConversationSummary conversation, UnifiedMessage message)
        {
            try
            {
                var title = WebUtility.HtmlEncode(conversation != null ? conversation.Title : "New Message");
                var sender = message != null && !string.IsNullOrEmpty(message.SenderName) ? message.SenderName + ": " : "";
                var body = WebUtility.HtmlEncode(sender + (message != null ? message.GetPreviewText() : string.Empty));

                var xmlString =
                    "<toast>" +
                    "<visual><binding template='ToastGeneric'>" +
                    $"<text>{title}</text>" +
                    $"<text>{body}</text>" +
                    "</binding></visual>" +
                    "</toast>";

                var doc = new XmlDocument();
                doc.LoadXml(xmlString);
                ToastNotificationManager.CreateToastNotifier().Show(new ToastNotification(doc));
            }
            catch
            {
            }
        }
    }
}
