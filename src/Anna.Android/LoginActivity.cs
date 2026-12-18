using System;
using System.Linq;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Widget;
using Anna.Android.Services;
using Anna.Core.Abstractions;
using Anna.Core.Domain;
using Anna.Core.ViewModels;

namespace Anna.Android
{
    [Activity(Label = "AnnaNext", MainLauncher = true, ScreenOrientation = ScreenOrientation.Portrait, ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden)]
    public sealed class LoginActivity : Activity, INavigationService
    {
        private LoginViewModel _vm = null!;
        private Spinner _protocolSpinner = null!;
        private EditText _urlEdit = null!;
        private EditText _eventUrlEdit = null!;
        private LinearLayout _milkyRow = null!;
        private EditText _tokenEdit = null!;
        private CheckBox _autoLoginCheck = null!;
        private Button _connectButton = null!;
        private TextView _statusText = null!;
        private bool _syncing;

        protected override async void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            AndroidAppServices.Initialize(this);

            var manualLogout = Intent?.GetBooleanExtra("manual_logout", false) ?? false;
            if (!manualLogout)
            {
                try
                {
                    var prefs = await AndroidAppServices.Current.Storage.GetPreferencesAsync();
                    if (prefs.AutoLogin)
                    {
                        var servers = await AndroidAppServices.Current.Storage.GetServersAsync();
                        var def = servers.FirstOrDefault(s => s.IsDefault) ?? servers.FirstOrDefault();
                        if (def != null && !string.IsNullOrWhiteSpace(def.ServerUrl))
                        {
                            StartActivity(new Intent(this, typeof(MainActivity)));
                            Finish();
                            return;
                        }
                    }
                }
                catch
                {
                }
            }

            _vm = AndroidAppServices.Current.CreateLoginViewModel(this);
            _vm.PropertyChanged += OnViewModelPropertyChanged;

            BuildLayout();
            await _vm.InitializeAsync(allowAutoLogin: !manualLogout);
            SyncFromViewModel();
        }

        private void BuildLayout()
        {
            var pad = Dp(10);
            var scroll = new ScrollView(this) { FillViewport = true };
            var root = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical
            };
            root.SetPadding(pad, pad, pad, pad);
            root.SetBackgroundColor(global::Android.Graphics.Color.ParseColor("#F7F8FA"));

            var headerRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            headerRow.SetGravity(GravityFlags.CenterVertical);
            var annaAvatar = new ImageView(this)
            {
                LayoutParameters = new LinearLayout.LayoutParams(Dp(46), Dp(46))
            };
            ((LinearLayout.LayoutParams)annaAvatar.LayoutParameters).SetMargins(0, 0, Dp(10), 0);
            annaAvatar.SetScaleType(ImageView.ScaleType.CenterCrop);
            annaAvatar.SetImageResource(Resource.Drawable.anna_avatar);
            headerRow.AddView(annaAvatar);

            var titleCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
            var title = new TextView(this)
            {
                Text = "AnnaNext"
            };
            title.SetTextSize(ComplexUnitType.Dip, 17f);
            title.SetTextColor(global::Android.Graphics.Color.ParseColor("#765CA8"));
            var subTitle = new TextView(this)
            {
                Text = "OneBot 11 & Milky (Flip / D-Pad)"
            };
            subTitle.SetTextSize(ComplexUnitType.Dip, 11.5f);
            subTitle.SetTextColor(global::Android.Graphics.Color.ParseColor("#666677"));
            titleCol.AddView(title);
            titleCol.AddView(subTitle);
            headerRow.AddView(titleCol);
            root.AddView(headerRow);

            root.AddView(MakeLabel("Protocol"));
            _protocolSpinner = new Spinner(this) { Focusable = true };
            _protocolSpinner.SetBackgroundResource(Resource.Drawable.dpad_focus_bg);
            _protocolSpinner.Adapter = new ArrayAdapter<string>(
                this,
                global::Android.Resource.Layout.SimpleSpinnerDropDownItem,
                new[] { "OneBot 11 (LLBot / Lagrange)", "Milky (HTTP + WS)", "AnnaHub (Unified Multi-IM)" });
            _protocolSpinner.ItemSelected += (_, e) =>
            {
                if (_syncing) return;
                _vm.Protocol = e.Position == 2
                    ? BackendProtocol.AnnaHub
                    : (e.Position == 1 ? BackendProtocol.Milky : BackendProtocol.OneBot11);
                UpdateMilkyVisibility();
            };
            root.AddView(_protocolSpinner);

            root.AddView(MakeLabel("Server URL (ws://, wss://, http://, https://)"));
            _urlEdit = MakeInput("e.g. wss://oci-host/onebot", InputTypes.ClassText | InputTypes.TextVariationUri);
            _urlEdit.TextChanged += (_, __) => { if (!_syncing) _vm.ServerUrl = _urlEdit.Text ?? string.Empty; };
            root.AddView(_urlEdit);

            _milkyRow = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
            _milkyRow.AddView(MakeLabel("Milky Event WS URL (optional)"));
            _eventUrlEdit = MakeInput("Auto /event if empty", InputTypes.ClassText | InputTypes.TextVariationUri);
            _eventUrlEdit.TextChanged += (_, __) => { if (!_syncing) _vm.EventWebSocketUrl = _eventUrlEdit.Text ?? string.Empty; };
            _milkyRow.AddView(_eventUrlEdit);
            root.AddView(_milkyRow);

            root.AddView(MakeLabel("Access Token"));
            _tokenEdit = MakeInput("Bearer token", InputTypes.ClassText | InputTypes.TextVariationPassword);
            _tokenEdit.TextChanged += (_, __) => { if (!_syncing) _vm.AccessToken = _tokenEdit.Text ?? string.Empty; };
            root.AddView(_tokenEdit);

            _autoLoginCheck = new CheckBox(this) { Text = "Auto Login", Focusable = true };
            _autoLoginCheck.SetBackgroundResource(Resource.Drawable.dpad_focus_bg);
            _autoLoginCheck.CheckedChange += (_, e) => { if (!_syncing) _vm.AutoLogin = e.IsChecked; };
            root.AddView(_autoLoginCheck);

            _connectButton = new Button(this)
            {
                Text = "Connect",
                Focusable = true
            };
            _connectButton.SetTextSize(ComplexUnitType.Dip, 12.5f);
            _connectButton.SetAllCaps(false);
            _connectButton.SetMinHeight(0);
            _connectButton.SetMinimumHeight(0);
            _connectButton.SetPadding(Dp(8), Dp(7), Dp(8), Dp(7));
            _connectButton.SetTextColor(global::Android.Graphics.Color.White);
            _connectButton.SetBackgroundResource(Resource.Drawable.dpad_button_bg);
            var btnParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            btnParams.SetMargins(0, Dp(8), 0, Dp(6));
            _connectButton.LayoutParameters = btnParams;
            _connectButton.Click += async (_, __) => await _vm.ConnectAsync();
            root.AddView(_connectButton);

            _statusText = new TextView(this);
            _statusText.SetTextSize(ComplexUnitType.Dip, 11.5f);
            root.AddView(_statusText);

            scroll.AddView(root);
            SetContentView(scroll);
        }

        private TextView MakeLabel(string text)
        {
            var tv = new TextView(this) { Text = text };
            tv.SetTextSize(ComplexUnitType.Dip, 11f);
            tv.SetPadding(0, Dp(5), 0, Dp(2));
            return tv;
        }

        private EditText MakeInput(string hint, InputTypes inputType)
        {
            var edit = new EditText(this)
            {
                Hint = hint,
                InputType = inputType,
                Focusable = true,
                FocusableInTouchMode = true
            };
            edit.SetTextSize(ComplexUnitType.Dip, 12.5f);
            edit.SetSingleLine(true);
            edit.SetBackgroundResource(Resource.Drawable.dpad_focus_bg);
            var p = Dp(6);
            edit.SetPadding(p, p, p, p);
            return edit;
        }

        private void SyncFromViewModel()
        {
            _syncing = true;
            try
            {
                _protocolSpinner.SetSelection(_vm.Protocol == BackendProtocol.AnnaHub ? 2 : (_vm.Protocol == BackendProtocol.Milky ? 1 : 0));
                _urlEdit.Text = _vm.ServerUrl;
                _eventUrlEdit.Text = _vm.EventWebSocketUrl;
                _tokenEdit.Text = _vm.AccessToken;
                _autoLoginCheck.Checked = _vm.AutoLogin;
                UpdateMilkyVisibility();
                UpdateStatus();
            }
            finally
            {
                _syncing = false;
            }
        }

        private void UpdateMilkyVisibility()
        {
            _milkyRow.Visibility = _vm.Protocol == BackendProtocol.Milky ? ViewStates.Visible : ViewStates.Gone;
        }

        private void UpdateStatus()
        {
            _connectButton.Enabled = !_vm.IsConnecting;
            _connectButton.Text = _vm.IsConnecting ? "Connecting..." : "Connect";
            _statusText.Text = !string.IsNullOrEmpty(_vm.ErrorMessage) ? _vm.ErrorMessage : _vm.StatusMessage;
            _statusText.SetTextColor(!string.IsNullOrEmpty(_vm.ErrorMessage)
                ? global::Android.Graphics.Color.ParseColor("#C0392B")
                : global::Android.Graphics.Color.ParseColor("#444444"));
        }

        private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            RunOnUiThread(UpdateStatus);
        }

        public void NavigateToMain()
        {
            RunOnUiThread(() =>
            {
                StartActivity(new Intent(this, typeof(MainActivity)));
                Finish();
            });
        }

        public void NavigateToLogin() { }
        public void NavigateToServerSettings() { }
        public void NavigateToChat(ConversationSummary conversation) { }
        public void GoBack() => Finish();

        protected override void OnDestroy()
        {
            if (_vm != null) _vm.PropertyChanged -= OnViewModelPropertyChanged;
            base.OnDestroy();
        }

        private int Dp(int dp) => (int)(dp * (Resources?.DisplayMetrics?.Density ?? 1f));
    }
}
