using System;
using Windows.UI.Xaml.Controls;
using Anna.Core.Abstractions;
using Anna.Core.Backends.Common;
using Anna.Core.Domain;
using Anna.Core.State;
using Anna.Core.ViewModels;
using Anna.UWP.Views;

namespace Anna.UWP.Services
{
    public sealed class UwpNavigationService : INavigationService
    {
        private readonly Frame _rootFrame;
        private readonly IUiDispatcher _dispatcher;

        public UwpNavigationService(Frame rootFrame, IUiDispatcher dispatcher)
        {
            _rootFrame = rootFrame ?? throw new ArgumentNullException(nameof(rootFrame));
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        }

        public void NavigateToMain()
        {
            _dispatcher.Post(() => _rootFrame.Navigate(typeof(MainShellPage)));
        }

        public void NavigateToLogin()
        {
            _dispatcher.Post(() =>
            {
                _rootFrame.Navigate(typeof(LoginPage), "manual_logout");
                _rootFrame.BackStack.Clear();
            });
        }

        public void NavigateToServerSettings()
        {
            _dispatcher.Post(() => _rootFrame.Navigate(typeof(LoginPage), "manual_logout"));
        }

        public void NavigateToChat(ConversationSummary conversation)
        {
            if (conversation == null) return;
            _dispatcher.Post(() =>
            {
                var shell = _rootFrame.Content as MainShellPage;
                if (shell != null && shell.TryOpenInPlace(conversation))
                {
                    return;
                }
                _rootFrame.Navigate(typeof(ChatRoomPage), conversation);
            });
        }

        public void GoBack()
        {
            _dispatcher.Post(() =>
            {
                if (_rootFrame.CanGoBack)
                {
                    _rootFrame.GoBack();
                }
            });
        }
    }

    public sealed class UwpAppServices
    {
        public static UwpAppServices Current { get; private set; }

        public UwpAppServices(Frame rootFrame)
        {
            Dispatcher = new UwpUiDispatcher();
            Storage = new UwpJsonStorage();
            Notifications = new UwpToastNotificationService();
            Navigation = new UwpNavigationService(rootFrame, Dispatcher);

            var backendFactory = new ChatBackendFactory(new UwpWebSocketTransportFactory(), new DefaultHttpTransport());
            SessionStore = new ChatSessionStore(backendFactory, Storage, Notifications, Storage);
            BackgroundController = new UwpBackgroundController();
            SessionStore.PreferencesApplied += (_, prefs) =>
            {
                var __ = BackgroundController.ApplyPreferencesAsync(prefs);
            };
            Current = this;
        }

        public IUiDispatcher Dispatcher { get; }
        public UwpJsonStorage Storage { get; }
        public INotificationService Notifications { get; }
        public INavigationService Navigation { get; }
        public ChatSessionStore SessionStore { get; }
        public UwpBackgroundController BackgroundController { get; }

        public LoginViewModel CreateLoginViewModel() => new LoginViewModel(SessionStore, Storage, Dispatcher, Navigation);
        public MainViewModel CreateMainViewModel() => new MainViewModel(SessionStore, Storage, Dispatcher, Navigation);
        public ChatRoomViewModel CreateChatRoomViewModel() => new ChatRoomViewModel(SessionStore, Dispatcher, Storage);
    }
}
