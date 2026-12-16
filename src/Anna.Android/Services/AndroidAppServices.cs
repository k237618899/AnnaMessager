using System;
using Android.App;
using Android.Content;
using Android.Runtime;
using Anna.Core.Abstractions;
using Anna.Core.Backends.Common;
using Anna.Core.Domain;
using Anna.Core.State;
using Anna.Core.Transport;
using Anna.Core.ViewModels;

namespace Anna.Android.Services
{
    public sealed class AndroidAppServices
    {
        public static AndroidAppServices Current { get; private set; } = null!;

        public AndroidAppServices(Context appContext)
        {
            Dispatcher = new AndroidUiDispatcher();
            Storage = new AndroidJsonStorage(appContext);
            Notifications = new AndroidNotificationService(appContext);
            Http = new DefaultHttpTransport();
            ImageLoader = new LowMemImageLoader(Http, Dispatcher);

            var backendFactory = new ChatBackendFactory(new ClientWebSocketTransportFactory(), Http);
            SessionStore = new ChatSessionStore(backendFactory, Storage, Notifications, Storage);
        }

        public static void Initialize(Context appContext)
        {
            if (Current == null)
            {
                Current = new AndroidAppServices(appContext);
            }
        }

        public IUiDispatcher Dispatcher { get; }
        public AndroidJsonStorage Storage { get; }
        public INotificationService Notifications { get; }
        public IHttpTransport Http { get; }
        public LowMemImageLoader ImageLoader { get; }
        public ChatSessionStore SessionStore { get; }

        public LoginViewModel CreateLoginViewModel(INavigationService? nav = null)
            => new LoginViewModel(SessionStore, Storage, Dispatcher, nav);

        public MainViewModel CreateMainViewModel(INavigationService? nav = null)
            => new MainViewModel(SessionStore, Storage, Dispatcher, nav);

        public ChatRoomViewModel CreateChatRoomViewModel()
            => new ChatRoomViewModel(SessionStore, Dispatcher, Storage);
    }

    [Application]
    public sealed class AnnaApplication : Application
    {
        public AnnaApplication(IntPtr javaReference, JniHandleOwnership transfer)
            : base(javaReference, transfer)
        {
        }

        public override void OnCreate()
        {
            base.OnCreate();
            AndroidAppServices.Initialize(this);
        }
    }
}
