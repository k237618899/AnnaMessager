using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;
using Anna.Core.Domain;
using Anna.UWP.Services;

namespace Anna.UWP.Views
{
    public sealed partial class ChatRoomPage : Page
    {
        public ChatRoomPage()
        {
            InitializeComponent();
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            var conv = e.Parameter as ConversationSummary;
            if (conv != null)
            {
                try
                {
                    var vm = UwpAppServices.Current.CreateChatRoomViewModel();
                    await RoomView.LoadConversationAsync(vm, conv.Key, conv.Title);
                }
                catch
                {
                }
            }
        }

        public bool TryCloseOverlays() => RoomView.TryCloseOverlays();

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            RoomView.Detach();
        }
    }
}
