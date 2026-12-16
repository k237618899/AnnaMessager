using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Anna.Core.Abstractions;
using Anna.Core.Domain;
using Anna.Core.Mvvm;
using Anna.Core.State;

namespace Anna.Core.ViewModels
{
    public sealed class LoginViewModel : ObservableObject
    {
        private readonly ChatSessionStore _store;
        private readonly ISettingsStore _settings;
        private readonly IUiDispatcher _dispatcher;
        private readonly INavigationService _navigation;

        private ServerProfile _selectedServer;
        private BackendProtocol _protocol = BackendProtocol.OneBot11;
        private string _serverUrl = string.Empty;
        private string _eventWebSocketUrl = string.Empty;
        private string _accessToken = string.Empty;
        private bool _autoLogin;
        private bool _isConnecting;
        private string _statusMessage = string.Empty;
        private string _errorMessage;

        public LoginViewModel(
            ChatSessionStore store,
            ISettingsStore settings,
            IUiDispatcher dispatcher = null,
            INavigationService navigation = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _dispatcher = dispatcher ?? new InlineUiDispatcher();
            _navigation = navigation;

            Servers = new ObservableCollection<ServerProfile>();
            ConnectCommand = new AsyncRelayCommand(ConnectAsync, () => CanConnect);
            SaveProfileCommand = new AsyncRelayCommand(SaveProfileAsync);
        }

        public ObservableCollection<ServerProfile> Servers { get; }

        public ServerProfile SelectedServer
        {
            get => _selectedServer;
            set
            {
                if (SetProperty(ref _selectedServer, value) && value != null)
                {
                    Protocol = value.Protocol;
                    ServerUrl = value.ServerUrl;
                    EventWebSocketUrl = value.EventWebSocketUrl ?? string.Empty;
                    AccessToken = value.AccessToken;
                }
            }
        }

        public BackendProtocol Protocol
        {
            get => _protocol;
            set => SetProperty(ref _protocol, value);
        }

        public string ServerUrl
        {
            get => _serverUrl;
            set
            {
                if (SetProperty(ref _serverUrl, value))
                {
                    OnPropertyChanged(nameof(CanConnect));
                    ConnectCommand.RaiseCanExecuteChanged();
                }
            }
        }

        public string EventWebSocketUrl
        {
            get => _eventWebSocketUrl;
            set => SetProperty(ref _eventWebSocketUrl, value);
        }

        public string AccessToken
        {
            get => _accessToken;
            set => SetProperty(ref _accessToken, value);
        }

        public bool AutoLogin
        {
            get => _autoLogin;
            set => SetProperty(ref _autoLogin, value);
        }

        public bool IsConnecting
        {
            get => _isConnecting;
            set
            {
                if (SetProperty(ref _isConnecting, value))
                {
                    OnPropertyChanged(nameof(CanConnect));
                    ConnectCommand.RaiseCanExecuteChanged();
                }
            }
        }

        public string StatusMessage
        {
            get => _statusMessage;
            set => SetProperty(ref _statusMessage, value);
        }

        public string ErrorMessage
        {
            get => _errorMessage;
            set => SetProperty(ref _errorMessage, value);
        }

        public bool CanConnect => !IsConnecting && !string.IsNullOrWhiteSpace(ServerUrl);

        public AsyncRelayCommand ConnectCommand { get; }
        public AsyncRelayCommand SaveProfileCommand { get; }

        public async Task InitializeAsync()
        {
            var savedServers = await _settings.GetServersAsync();
            var prefs = await _settings.GetPreferencesAsync();

            _dispatcher.Post(() =>
            {
                Servers.Clear();
                foreach (var s in savedServers)
                {
                    Servers.Add(s);
                }

                AutoLogin = prefs.AutoLogin;
                SelectedServer = Servers.FirstOrDefault(s => s.IsDefault) ?? Servers.FirstOrDefault();
            });

            if (prefs.AutoLogin && SelectedServer != null && !string.IsNullOrWhiteSpace(SelectedServer.ServerUrl))
            {
                await ConnectAsync();
            }
        }

        public async Task SaveProfileAsync()
        {
            if (string.IsNullOrWhiteSpace(ServerUrl)) return;

            var list = (await _settings.GetServersAsync()).ToList();
            var profile = SelectedServer ?? new ServerProfile();
            profile.Protocol = Protocol;
            profile.ServerUrl = ServerUrl.Trim();
            profile.EventWebSocketUrl = string.IsNullOrWhiteSpace(EventWebSocketUrl) ? null : EventWebSocketUrl.Trim();
            profile.AccessToken = AccessToken?.Trim() ?? string.Empty;
            profile.IsDefault = true;

            foreach (var item in list) item.IsDefault = false;
            if (!list.Any(s => s.Id == profile.Id))
            {
                list.Add(profile);
            }

            await _settings.SaveServersAsync(list);

            var prefs = await _settings.GetPreferencesAsync();
            prefs.AutoLogin = AutoLogin;
            await _settings.SavePreferencesAsync(prefs);

            _dispatcher.Post(() =>
            {
                if (!Servers.Contains(profile)) Servers.Add(profile);
                SelectedServer = profile;
            });
        }

        public async Task ConnectAsync()
        {
            if (!CanConnect) return;

            IsConnecting = true;
            ErrorMessage = null;
            StatusMessage = $"Connecting ({Protocol})...";

            try
            {
                await SaveProfileAsync();
                var profile = SelectedServer ?? new ServerProfile
                {
                    Protocol = Protocol,
                    ServerUrl = ServerUrl.Trim(),
                    EventWebSocketUrl = string.IsNullOrWhiteSpace(EventWebSocketUrl) ? null : EventWebSocketUrl.Trim(),
                    AccessToken = AccessToken?.Trim() ?? string.Empty
                };

                await _store.ConnectAndSyncAsync(profile);
                StatusMessage = $"Connected as {_store.SelfProfile?.Nickname ?? _store.SelfProfile?.UserId ?? "User"}";
                _navigation?.NavigateToMain();
            }
            catch (Exception ex)
            {
                ErrorMessage = ex.Message;
                StatusMessage = "Connection failed";
            }
            finally
            {
                IsConnecting = false;
            }
        }
    }
}
