using System;
using System.Linq;
using System.Threading;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation.Metadata;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;
using Anna.Core.Abstractions;
using Anna.Core.Backends.Common;
using Anna.Core.Domain;
using Anna.Core.State;
using Anna.UWP.Services;
using Anna.UWP.Views;

namespace Anna.UWP
{
    sealed partial class App : Application
    {
        public App()
        {
            InitializeComponent();
            Suspending += OnSuspending;
            Resuming += OnResuming;
            if (ApiInformation.IsEventPresent("Windows.UI.Xaml.Application", "EnteredBackground"))
            {
                EnteredBackground += OnEnteredBackground;
            }
            if (ApiInformation.IsEventPresent("Windows.UI.Xaml.Application", "LeavingBackground"))
            {
                LeavingBackground += OnLeavingBackground;
            }
        }

        private void OnEnteredBackground(object sender, EnteredBackgroundEventArgs e)
        {
            var services = UwpAppServices.Current;
            if (services == null) return;
            services.SessionStore.IsInBackground = true;
            var _ = services.BackgroundController.OnSuspendingOrBackgroundingAsync();
        }

        private void OnLeavingBackground(object sender, LeavingBackgroundEventArgs e)
        {
            var services = UwpAppServices.Current;
            if (services == null) return;
            services.SessionStore.IsInBackground = false;
            var _ = HandleForegroundReturnAsync(services);
        }

        private async void OnSuspending(object sender, SuspendingEventArgs e)
        {
            var deferral = e.SuspendingOperation.GetDeferral();
            try
            {
                var services = UwpAppServices.Current;
                if (services != null)
                {
                    services.SessionStore.IsInBackground = true;
                    await services.SessionStore.FlushPendingPersistenceAsync();
                    await services.BackgroundController.OnSuspendingOrBackgroundingAsync();
                }
            }
            catch
            {
            }
            finally
            {
                deferral.Complete();
            }
        }

        private void OnResuming(object sender, object e)
        {
            ApplyStatusBarColors();
            var services = UwpAppServices.Current;
            if (services != null)
            {
                services.SessionStore.IsInBackground = false;
                var _ = HandleForegroundReturnAsync(services);
            }
        }

        private static async System.Threading.Tasks.Task HandleForegroundReturnAsync(UwpAppServices services)
        {
            try
            {
                await services.BackgroundController.OnResumedAsync();
                await services.SessionStore.EnsureConnectedAfterResumeAsync();
            }
            catch
            {
            }
        }

        protected override async void OnBackgroundActivated(BackgroundActivatedEventArgs args)
        {
            base.OnBackgroundActivated(args);
            var taskInstance = args?.TaskInstance;
            if (taskInstance == null || !string.Equals(taskInstance.Task?.Name, UwpBackgroundController.BackgroundTaskName, StringComparison.Ordinal))
            {
                return;
            }

            var deferral = taskInstance.GetDeferral();
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(18)))
            {
                taskInstance.Canceled += (s, reason) =>
                {
                    try { cts.Cancel(); } catch { }
                };

                try
                {
                    var activeServices = UwpAppServices.Current;
                    if (activeServices != null && activeServices.SessionStore.ConnectionState == ConnectionState.Connected)
                    {
                        return;
                    }

                    var storage = activeServices != null ? activeServices.Storage : new UwpJsonStorage();
                    var notifications = activeServices != null ? activeServices.Notifications : new UwpToastNotificationService();
                    var factory = new ChatBackendFactory(new UwpWebSocketTransportFactory(), new DefaultHttpTransport());

                    await BackgroundCheckRunner.CheckForNewMessagesAsync(storage, storage, factory, notifications, cts.Token);
                }
                catch
                {
                }
                finally
                {
                    deferral.Complete();
                }
            }
        }

        protected override async void OnLaunched(LaunchActivatedEventArgs e)
        {
            var rootFrame = Window.Current.Content as Frame;
            if (rootFrame == null)
            {
                rootFrame = new Frame();
                rootFrame.NavigationFailed += OnNavigationFailed;
                rootFrame.Navigated += OnNavigated;
                new UwpAppServices(rootFrame);

                var navManager = SystemNavigationManager.GetForCurrentView();
                navManager.BackRequested += OnBackRequested;
                Window.Current.Activated += OnWindowActivated;
                Window.Current.VisibilityChanged += OnWindowVisibilityChanged;

                Window.Current.Content = rootFrame;
            }

            if (rootFrame.Content == null)
            {
                var startInMain = false;
                try
                {
                    var services = UwpAppServices.Current;
                    if (services != null)
                    {
                        var prefs = await services.Storage.GetPreferencesAsync();
                        services.SessionStore.ApplyPreferences(prefs);
                        if (prefs.AutoLogin)
                        {
                            var servers = await services.Storage.GetServersAsync();
                            var def = servers.FirstOrDefault(s => s.IsDefault) ?? servers.FirstOrDefault();
                            startInMain = def != null && !string.IsNullOrWhiteSpace(def.ServerUrl);
                        }
                    }
                }
                catch
                {
                }

                rootFrame.Navigate(startInMain ? typeof(MainShellPage) : typeof(LoginPage), e.Arguments);
            }
            else
            {
                var _ = InitializeBackgroundPreferencesAsync();
            }

            ConfigureSystemChrome();
            Window.Current.Activate();
        }

        private static void OnWindowActivated(object sender, WindowActivatedEventArgs e)
        {
            ApplyStatusBarColors();
        }

        private static void OnWindowVisibilityChanged(object sender, VisibilityChangedEventArgs e)
        {
            var services = UwpAppServices.Current;
            if (services == null) return;
            services.SessionStore.IsInBackground = !e.Visible;
            if (e.Visible)
            {
                var _ = HandleForegroundReturnAsync(services);
            }
        }

        private static async System.Threading.Tasks.Task InitializeBackgroundPreferencesAsync()
        {
            try
            {
                var services = UwpAppServices.Current;
                if (services == null) return;
                var prefs = await services.Storage.GetPreferencesAsync();
                services.SessionStore.ApplyPreferences(prefs);
            }
            catch
            {
            }
        }

        private static void ConfigureSystemChrome()
        {
            var accent = Color.FromArgb(255, 118, 92, 168);
            var darkAccent = Color.FromArgb(255, 96, 72, 142);

            try
            {
                var view = ApplicationView.GetForCurrentView();
                view.SetDesiredBoundsMode(ApplicationViewBoundsMode.UseVisible);
                var titleBar = view.TitleBar;
                if (titleBar != null)
                {
                    titleBar.BackgroundColor = accent;
                    titleBar.ForegroundColor = Colors.White;
                    titleBar.ButtonBackgroundColor = accent;
                    titleBar.ButtonForegroundColor = Colors.White;
                    titleBar.ButtonHoverBackgroundColor = darkAccent;
                    titleBar.ButtonHoverForegroundColor = Colors.White;
                    titleBar.InactiveBackgroundColor = accent;
                    titleBar.ButtonInactiveBackgroundColor = accent;
                }
            }
            catch
            {
            }

            ApplyStatusBarColors();
        }

        private static void ApplyStatusBarColors()
        {
            var accent = Color.FromArgb(255, 118, 92, 168);
            try
            {
                if (ApiInformation.IsTypePresent("Windows.UI.ViewManagement.StatusBar"))
                {
                    var statusBar = StatusBar.GetForCurrentView();
                    if (statusBar != null)
                    {
                        statusBar.BackgroundColor = accent;
                        statusBar.ForegroundColor = Colors.White;
                        statusBar.BackgroundOpacity = 1.0;
                    }
                }
            }
            catch
            {
            }
        }

        private void OnNavigated(object sender, NavigationEventArgs e)
        {
            ApplyStatusBarColors();
            var frame = sender as Frame;
            if (frame == null) return;
            SystemNavigationManager.GetForCurrentView().AppViewBackButtonVisibility = frame.CanGoBack
                ? AppViewBackButtonVisibility.Visible
                : AppViewBackButtonVisibility.Collapsed;
        }

        private void OnBackRequested(object sender, BackRequestedEventArgs e)
        {
            if (e.Handled) return;
            var frame = Window.Current.Content as Frame;
            if (frame == null) return;

            if (frame.Content is ChatRoomPage roomPage && roomPage.TryCloseOverlays())
            {
                e.Handled = true;
                return;
            }

            if (frame.Content is MainShellPage shellPage && shellPage.TryCloseOverlays())
            {
                e.Handled = true;
                return;
            }

            if (frame.CanGoBack)
            {
                e.Handled = true;
                frame.GoBack();
            }
        }

        private void OnNavigationFailed(object sender, NavigationFailedEventArgs e)
        {
            throw new Exception("Failed to load Page " + e.SourcePageType.FullName);
        }
    }
}
