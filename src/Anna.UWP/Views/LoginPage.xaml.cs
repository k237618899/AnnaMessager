using System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;
using Anna.Core.Domain;
using Anna.Core.ViewModels;
using Anna.UWP.Services;

namespace Anna.UWP.Views
{
    public sealed partial class LoginPage : Page
    {
        private LoginViewModel _vm;
        private bool _syncingUi;

        public LoginPage()
        {
            InitializeComponent();
            ProtocolCombo.ItemsSource = new[]
            {
                BackendProtocol.OneBot11,
                BackendProtocol.Milky,
                BackendProtocol.AnnaHub
            };
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _vm = UwpAppServices.Current.CreateLoginViewModel();
            DataContext = _vm;

            var allowAutoLogin = !string.Equals(e?.Parameter as string, "manual_logout", StringComparison.Ordinal);
            await _vm.InitializeAsync(allowAutoLogin);
            SyncFromViewModel();
        }

        private void SyncFromViewModel()
        {
            if (_vm == null) return;
            _syncingUi = true;
            try
            {
                ProtocolCombo.SelectedItem = _vm.Protocol;
                TokenBox.Password = _vm.AccessToken ?? string.Empty;
                MilkyWsPanel.Visibility = _vm.Protocol == BackendProtocol.Milky
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
            finally
            {
                _syncingUi = false;
            }
        }

        private void ProtocolCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_vm == null || _syncingUi) return;
            if (ProtocolCombo.SelectedItem is BackendProtocol protocol)
            {
                _vm.Protocol = protocol;
                MilkyWsPanel.Visibility = protocol == BackendProtocol.Milky
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }

        private void TokenBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            if (_vm == null || _syncingUi) return;
            _vm.AccessToken = TokenBox.Password;
        }
    }
}
