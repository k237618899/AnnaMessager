using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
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
    [Activity(Label = "AnnaNext", ScreenOrientation = ScreenOrientation.Portrait, ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden)]
    public sealed class MainActivity : Activity, INavigationService
    {
        private const int SearchBoxId = 2001;
        private const int ListViewId = 2002;
        private MainViewModel _vm = null!;
        private ImageView _headerAvatar = null!;
        private TextView _headerTitle = null!;
        private TextView _headerStatus = null!;
        private readonly Button[] _tabButtons = new Button[5];
        private EditText _searchBox = null!;
        private ListView _listView = null!;
        private TextView _platformFilterBar = null!;
        private LinearLayout _noRecentsPane = null!;
        private ScrollView _settingsPane = null!;
        private CheckBox _autoLoginCb = null!;
        private CheckBox _lowBwCb = null!;
        private CheckBox _enterSendCb = null!;
        private CheckBox _notifyCb = null!;
        private CheckBox _muteGroupsCb = null!;
        private CheckBox _teamsEnableCb = null!;
        private EditText _teamsUrlEdit = null!;
        private EditText _teamsTokenEdit = null!;
        private LinearLayout _teamsSettingsSection = null!;

        private ConversationAdapter _chatAdapter = null!;
        private ConversationAdapter _teamsAdapter = null!;
        private ContactAdapter _contactAdapter = null!;
        private GroupAdapter _groupAdapter = null!;
        private bool _syncingPrefs;

        protected override async void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            AndroidAppServices.Initialize(this);

            _vm = AndroidAppServices.Current.CreateMainViewModel(this);
            _vm.PropertyChanged += OnMainPropertyChanged;
            _vm.ChatList.PropertyChanged += OnChatListPropertyChanged;
            _vm.ChatList.Conversations.CollectionChanged += OnCollectionChanged;
            _vm.TeamsConversations.CollectionChanged += OnCollectionChanged;
            _vm.Contacts.Entries.CollectionChanged += OnCollectionChanged;
            _vm.Groups.Groups.CollectionChanged += OnCollectionChanged;
            AndroidAppServices.Current.SessionStore.ConversationsChanged += OnStoreConversationsChanged;

            BuildLayout();
            await _vm.Settings.LoadAsync();
            SyncSettingsUi();
            SwitchTab(0);
            await _vm.EnsureConnectedOnStartupAsync();
        }

        protected override void OnResume()
        {
            base.OnResume();
            _chatAdapter?.NotifyDataSetChanged();
            _teamsAdapter?.NotifyDataSetChanged();
            UpdateNoRecentsHintVisibility();
        }

        private void OnStoreConversationsChanged(object? sender, EventArgs e)
        {
            RunOnUiThread(() =>
            {
                _chatAdapter?.NotifyDataSetChanged();
                _teamsAdapter?.NotifyDataSetChanged();
                UpdateNoRecentsHintVisibility();
            });
        }

        private async Task SyncFromUiAsync()
        {
            try
            {
                // Network can come back long after the startup attempt. Give an offline
                // Sync press a chance to reconnect, then refresh the directory normally.
                await AndroidAppServices.Current.SessionStore.EnsureConnectedAfterResumeAsync();
                await _vm.RefreshAllAsync();
            }
            catch (Exception ex)
            {
                // A status-key press must never tear down the Activity when the
                // transport is still offline. Keep cached chats visible and retryable.
                Log.Warn("AnnaNext", "Sync skipped while offline: " + ex.Message);
            }
        }

        private void BuildLayout()
        {
            var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
            root.SetBackgroundColor(Color.ParseColor("#F7F8FA"));

            // Compact Header
            var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            header.SetGravity(GravityFlags.CenterVertical);
            header.SetBackgroundColor(Color.ParseColor("#765CA8"));
            header.SetPadding(Dp(6), Dp(5), Dp(6), Dp(5));

            _headerAvatar = new ImageView(this)
            {
                LayoutParameters = new LinearLayout.LayoutParams(Dp(26), Dp(26))
            };
            ((LinearLayout.LayoutParams)_headerAvatar.LayoutParameters).SetMargins(0, 0, Dp(6), 0);
            _headerAvatar.Visibility = ViewStates.Gone;
            header.AddView(_headerAvatar);

            var titleCol = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical,
                LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
            };
            _headerTitle = new TextView(this) { Text = _vm.SelfDisplayName };
            _headerTitle.SetTextSize(ComplexUnitType.Dip, 14f);
            _headerTitle.SetTextColor(Color.White);
            _headerTitle.SetSingleLine(true);
            _headerTitle.Ellipsize = TextUtils.TruncateAt.End;
            _headerStatus = new TextView(this) { Text = _vm.SelfHeaderSubtitle };
            _headerStatus.SetTextSize(ComplexUnitType.Dip, 11.5f);
            _headerStatus.SetTextColor(Color.ParseColor("#E5DCFF"));
            _headerStatus.SetSingleLine(true);
            _headerStatus.Ellipsize = TextUtils.TruncateAt.End;
            titleCol.AddView(_headerTitle);
            titleCol.AddView(_headerStatus);
            header.AddView(titleCol);
            RefreshSelfAvatar();

            var syncBtn = MakeHeaderButton("Sync", async () => await SyncFromUiAsync());
            var exitBtn = MakeHeaderButton("Exit", async () => await _vm.LogoutAsync());
            header.AddView(syncBtn);
            header.AddView(exitBtn);
            root.AddView(header);

            // 5 Focusable Tabs (Keys 1..5 or DPAD Left/Right; MS-Teams hidden unless connected)
            var tabBar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            string[] tabLabels = { "1.Chat", "2.Frd", "3.Grp", "4.Set", "5.Tms" };
            for (var i = 0; i < 5; i++)
            {
                var idx = i;
                var btn = new Button(this)
                {
                    Text = tabLabels[i],
                    Focusable = true,
                    Visibility = i == 4 ? ViewStates.Gone : ViewStates.Visible,
                    LayoutParameters = new LinearLayout.LayoutParams(0, Dp(32), 1f)
                };
                btn.SetTextSize(ComplexUnitType.Dip, 12.5f);
                btn.SetAllCaps(false);
                btn.SetMinWidth(0);
                btn.SetMinimumWidth(0);
                btn.SetMinHeight(0);
                btn.SetMinimumHeight(0);
                btn.SetPadding(2, 2, 2, 2);
                btn.SetTextColor(Color.White);
                btn.SetBackgroundResource(Resource.Drawable.dpad_tab_bg);
                btn.Click += (_, __) => SwitchTab(idx);
                _tabButtons[i] = btn;
                tabBar.AddView(btn);
            }
            root.AddView(tabBar);

            // Search box
            _searchBox = new EditText(this)
            {
                Id = SearchBoxId,
                Hint = "Filter...",
                Focusable = true,
                FocusableInTouchMode = true,
                NextFocusDownId = ListViewId
            };
            _searchBox.SetTextSize(ComplexUnitType.Dip, 14f);
            _searchBox.SetSingleLine(true);
            _searchBox.SetBackgroundResource(Resource.Drawable.dpad_focus_bg);
            _searchBox.SetPadding(Dp(8), Dp(6), Dp(8), Dp(6));
            _searchBox.TextChanged += (_, __) => ApplySearchQuery(_searchBox.Text ?? string.Empty);
            root.AddView(_searchBox);

            _platformFilterBar = new TextView(this)
            {
                Focusable = true,
                Clickable = true,
                TextSize = 11f,
                Visibility = _vm.IsHubMode ? ViewStates.Visible : ViewStates.Gone
            };
            _platformFilterBar.SetBackgroundResource(Resource.Drawable.dpad_focus_bg);
            _platformFilterBar.SetTextColor(Color.ParseColor("#5A458A"));
            var density = Resources?.DisplayMetrics?.Density ?? 1f;
            _platformFilterBar.SetPadding((int)(8 * density), (int)(4 * density), (int)(8 * density), (int)(4 * density));
            _platformFilterBar.Click += (_, __) => CyclePlatformFilter();
            root.AddView(_platformFilterBar);
            UpdatePlatformFilterBar();

            // Native ListView (ideal for D-Pad navigation)
            _listView = new ListView(this)
            {
                Id = ListViewId,
                Focusable = true,
                NextFocusUpId = SearchBoxId,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f)
            };
            _listView.SetDrawSelectorOnTop(true);
            _listView.SetSelector(Resource.Drawable.dpad_list_selector);
            _listView.DividerHeight = 1;
            _listView.FocusChange += (_, e) =>
            {
                if (e.HasFocus && _listView.SelectedItemPosition < 0 && _listView.Count > 0)
                {
                    _listView.SetSelection(0);
                }
            };
            _listView.ItemClick += OnListItemClick;
            _listView.ItemLongClick += OnListItemLongClick;
            root.AddView(_listView);

            _chatAdapter = new ConversationAdapter(this, _vm.ChatList.Conversations, () => _vm.Settings.LowBandwidthMode);
            _teamsAdapter = new ConversationAdapter(this, _vm.TeamsConversations, () => _vm.Settings.LowBandwidthMode);
            _contactAdapter = new ContactAdapter(this, _vm.Contacts.Entries, () => _vm.Settings.LowBandwidthMode);
            _groupAdapter = new GroupAdapter(this, _vm.Groups.Groups, () => _vm.Settings.LowBandwidthMode);

            // Empty-state hint when backend has no recent contacts API
            _noRecentsPane = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical,
                Visibility = ViewStates.Gone
            };
            _noRecentsPane.SetGravity(GravityFlags.Center);
            _noRecentsPane.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
            var hintTv = new TextView(this)
            {
                Text = "No recent chats synced from server.\nPress 2 (Friends) or 3 (Groups) to start.",
                Gravity = GravityFlags.Center
            };
            hintTv.SetTextSize(ComplexUnitType.Dip, 13.5f);
            hintTv.SetTextColor(Color.ParseColor("#666677"));
            var goFriendsBtn = new Button(this) { Text = "Go to Friends (2)", Focusable = true };
            goFriendsBtn.SetTextSize(ComplexUnitType.Dip, 13.5f);
            goFriendsBtn.SetAllCaps(false);
            goFriendsBtn.SetMinHeight(0);
            goFriendsBtn.SetMinimumHeight(0);
            goFriendsBtn.SetPadding(Dp(10), Dp(6), Dp(10), Dp(6));
            goFriendsBtn.SetTextColor(Color.White);
            goFriendsBtn.SetBackgroundResource(Resource.Drawable.dpad_button_bg);
            goFriendsBtn.Click += (_, __) => SwitchTab(1);
            _noRecentsPane.AddView(hintTv);
            _noRecentsPane.AddView(goFriendsBtn);
            root.AddView(_noRecentsPane);

            // Scrollable Settings Pane
            _settingsPane = new ScrollView(this)
            {
                Visibility = ViewStates.Gone,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f)
            };
            var settingsInner = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical
            };
            settingsInner.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));

            _autoLoginCb = MakeCheckBox("Auto Login", v => _vm.Settings.AutoLogin = v);
            _lowBwCb = MakeCheckBox("Low Bandwidth (Skip Images)", v => _vm.Settings.LowBandwidthMode = v);
            _enterSendCb = MakeCheckBox("Enter To Send", v => _vm.Settings.EnterToSend = v);
            _notifyCb = MakeCheckBox("Notifications", v => _vm.Settings.EnableNotifications = v);
            _muteGroupsCb = MakeCheckBox("Mute All Groups by Default", v => _vm.Settings.MuteAllGroupsByDefault = v);
            _teamsEnableCb = MakeCheckBox("Enable Teams Bridge (Dual IM)", v => _vm.Settings.EnableTeamsBridge = v);
            settingsInner.AddView(_autoLoginCb);
            settingsInner.AddView(_lowBwCb);
            settingsInner.AddView(_enterSendCb);
            settingsInner.AddView(_notifyCb);
            settingsInner.AddView(_muteGroupsCb);

            _teamsSettingsSection = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical,
                Visibility = _vm.IsHubMode ? ViewStates.Gone : ViewStates.Visible
            };
            _teamsSettingsSection.AddView(_teamsEnableCb);

            var teamsUrlLbl = new TextView(this) { Text = "Teams Bridge WS URL" };
            teamsUrlLbl.SetTextSize(ComplexUnitType.Dip, 12f);
            teamsUrlLbl.SetPadding(0, Dp(6), 0, Dp(2));
            _teamsSettingsSection.AddView(teamsUrlLbl);

            _teamsUrlEdit = new EditText(this)
            {
                Hint = "ws://server-ip:11491",
                Focusable = true,
                FocusableInTouchMode = true
            };
            _teamsUrlEdit.SetTextSize(ComplexUnitType.Dip, 13.5f);
            _teamsUrlEdit.SetSingleLine(true);
            _teamsUrlEdit.SetBackgroundResource(Resource.Drawable.dpad_focus_bg);
            _teamsUrlEdit.SetPadding(Dp(6), Dp(5), Dp(6), Dp(5));
            _teamsUrlEdit.TextChanged += (_, __) => { if (!_syncingPrefs) _vm.Settings.TeamsBridgeUrl = _teamsUrlEdit.Text ?? string.Empty; };
            _teamsSettingsSection.AddView(_teamsUrlEdit);

            var teamsTokLbl = new TextView(this) { Text = "Teams Bridge Token" };
            teamsTokLbl.SetTextSize(ComplexUnitType.Dip, 12f);
            teamsTokLbl.SetPadding(0, Dp(6), 0, Dp(2));
            _teamsSettingsSection.AddView(teamsTokLbl);

            _teamsTokenEdit = new EditText(this)
            {
                Hint = "Optional token",
                Focusable = true,
                FocusableInTouchMode = true
            };
            _teamsTokenEdit.SetTextSize(ComplexUnitType.Dip, 13.5f);
            _teamsTokenEdit.SetSingleLine(true);
            _teamsTokenEdit.SetBackgroundResource(Resource.Drawable.dpad_focus_bg);
            _teamsTokenEdit.SetPadding(Dp(6), Dp(5), Dp(6), Dp(5));
            _teamsTokenEdit.TextChanged += (_, __) => { if (!_syncingPrefs) _vm.Settings.TeamsBridgeToken = _teamsTokenEdit.Text ?? string.Empty; };
            _teamsSettingsSection.AddView(_teamsTokenEdit);
            settingsInner.AddView(_teamsSettingsSection);

            var saveBtn = new Button(this) { Text = "Save Preferences", Focusable = true };
            saveBtn.SetTextSize(ComplexUnitType.Dip, 14f);
            saveBtn.SetAllCaps(false);
            saveBtn.SetMinHeight(0);
            saveBtn.SetMinimumHeight(0);
            saveBtn.SetPadding(Dp(10), Dp(6), Dp(10), Dp(6));
            saveBtn.SetTextColor(Color.White);
            saveBtn.SetBackgroundResource(Resource.Drawable.dpad_button_bg);
            var saveLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            saveLp.SetMargins(0, Dp(8), 0, 0);
            saveBtn.LayoutParameters = saveLp;
            saveBtn.Click += async (_, __) =>
            {
                await _vm.Settings.SaveAsync();
                Toast.MakeText(this, "Saved", ToastLength.Short)?.Show();
            };
            settingsInner.AddView(saveBtn);
            _settingsPane.AddView(settingsInner);
            root.AddView(_settingsPane);

            SetContentView(root);
        }

        private Button MakeHeaderButton(string text, Action onClick)
        {
            var b = new Button(this)
            {
                Text = text,
                Focusable = true
            };
            b.SetTextSize(ComplexUnitType.Dip, 11.5f);
            b.SetAllCaps(false);
            b.SetMinWidth(0);
            b.SetMinimumWidth(0);
            b.SetMinHeight(0);
            b.SetMinimumHeight(0);
            b.SetPadding(Dp(6), Dp(4), Dp(6), Dp(4));
            b.SetTextColor(Color.White);
            b.SetBackgroundResource(Resource.Drawable.dpad_button_bg);
            var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
            lp.SetMargins(Dp(4), 0, 0, 0);
            b.LayoutParameters = lp;
            b.Click += (_, __) => onClick();
            return b;
        }

        private CheckBox MakeCheckBox(string label, Action<bool> setter)
        {
            var cb = new CheckBox(this) { Text = label, Focusable = true };
            cb.SetTextSize(ComplexUnitType.Dip, 14f);
            cb.SetBackgroundResource(Resource.Drawable.dpad_focus_bg);
            cb.CheckedChange += (_, e) => { if (!_syncingPrefs) setter(e.IsChecked); };
            return cb;
        }

        private void SwitchTab(int index)
        {
            if (index == 4 && (_vm.IsHubMode || !_vm.IsTeamsConnected)) index = 0;
            _vm.SelectedTabIndex = index;
            for (var i = 0; i < 5; i++)
            {
                _tabButtons[i].Selected = (i == index);
            }

            if (index == 3)
            {
                _searchBox.Visibility = ViewStates.Gone;
                _listView.Visibility = ViewStates.Gone;
                _settingsPane.Visibility = ViewStates.Visible;
                SyncSettingsUi();
            }
            else
            {
                _settingsPane.Visibility = ViewStates.Gone;
                _searchBox.Visibility = index == 4 ? ViewStates.Gone : ViewStates.Visible;
                _listView.Visibility = ViewStates.Visible;
                _searchBox.Text = string.Empty;

                if (index == 0) _listView.Adapter = _chatAdapter;
                else if (index == 1) _listView.Adapter = _contactAdapter;
                else if (index == 2) _listView.Adapter = _groupAdapter;
                else _listView.Adapter = _teamsAdapter;
                UpdateNoRecentsHintVisibility();
            }
        }

        private void UpdateNoRecentsHintVisibility()
        {
            if (_noRecentsPane == null) return;
            var show = _vm.SelectedTabIndex == 0 && _vm.ChatList.ShowNoRecentContactsHint;
            _noRecentsPane.Visibility = show ? ViewStates.Visible : ViewStates.Gone;
        }

        private void OnChatListPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ChatListViewModel.ShowNoRecentContactsHint))
            {
                RunOnUiThread(UpdateNoRecentsHintVisibility);
            }
        }

        private void ApplySearchQuery(string query)
        {
            if (_vm.SelectedTabIndex == 0) _vm.ChatList.SearchQuery = query;
            else if (_vm.SelectedTabIndex == 1) _vm.Contacts.SearchQuery = query;
            else if (_vm.SelectedTabIndex == 2) _vm.Groups.SearchQuery = query;
        }

        private void OnListItemClick(object? sender, AdapterView.ItemClickEventArgs e)
        {
            if (_vm.SelectedTabIndex == 0 && e.Position < _vm.ChatList.Conversations.Count)
            {
                _vm.ChatList.OpenConversationCommand.Execute(_vm.ChatList.Conversations[e.Position]);
            }
            else if (_vm.SelectedTabIndex == 1 && e.Position < _vm.Contacts.Entries.Count)
            {
                var entry = _vm.Contacts.Entries[e.Position];
                if (entry.IsHeader)
                {
                    var restorePos = e.Position;
                    _vm.Contacts.ToggleCategoryCommand.Execute(entry.CategoryName);
                    _listView.Post(() =>
                    {
                        if (_vm.SelectedTabIndex == 1 && _listView.Count > 0)
                        {
                            var p = Math.Min(restorePos, _listView.Count - 1);
                            _listView.RequestFocus();
                            _listView.SetSelection(p);
                        }
                    });
                }
                else if (entry.Contact != null)
                {
                    _vm.Contacts.OpenContactCommand.Execute(entry.Contact);
                }
            }
            else if (_vm.SelectedTabIndex == 2 && e.Position < _vm.Groups.Groups.Count)
            {
                _vm.Groups.OpenGroupCommand.Execute(_vm.Groups.Groups[e.Position]);
            }
            else if (_vm.SelectedTabIndex == 4 && e.Position < _vm.TeamsConversations.Count)
            {
                _vm.OpenTeamsConversationCommand.Execute(_vm.TeamsConversations[e.Position]);
            }
        }

        private void OnListItemLongClick(object? sender, AdapterView.ItemLongClickEventArgs e)
        {
            if (_vm.SelectedTabIndex != 0 || e.Position < 0 || e.Position >= _vm.ChatList.Conversations.Count)
            {
                e.Handled = false;
                return;
            }

            var conv = _vm.ChatList.Conversations[e.Position];
            var items = new[]
            {
                conv.IsMuted ? "Unmute Notifications" : "Mute Notifications",
                conv.IsPinned ? "Unpin Chat" : "Pin Chat"
            };
            new AlertDialog.Builder(this)!
                .SetTitle(conv.Title)!
                .SetItems(items, (_, args) =>
                {
                    if (args.Which == 0) _vm.ChatList.ToggleMuteCommand.Execute(conv);
                    else if (args.Which == 1) _vm.ChatList.TogglePinCommand.Execute(conv);
                })!
                .Show();
            e.Handled = true;
        }

        public override bool OnKeyDown(Keycode keyCode, KeyEvent? e)
        {
            // Support hardware 1..4 keys for instant tab switching when not typing in EditText.
            if (!(CurrentFocus is EditText))
            {
                if (keyCode == Keycode.Num1) { SwitchTab(0); return true; }
                if (keyCode == Keycode.Num2) { SwitchTab(1); return true; }
                if (keyCode == Keycode.Num3) { SwitchTab(2); return true; }
                if (keyCode == Keycode.Num4) { SwitchTab(3); return true; }
                if (keyCode == Keycode.Num5 && !_vm.IsHubMode && _vm.IsTeamsConnected) { SwitchTab(4); return true; }
                if (keyCode == Keycode.Star && _vm.IsHubMode) { CyclePlatformFilter(); return true; }
            }

            if (keyCode == Keycode.Menu)
            {
                ShowQuickMenu();
                return true;
            }

            return base.OnKeyDown(keyCode, e);
        }

        private void ShowQuickMenu()
        {
            var items = new[] { "Sync Directory & Chats", "Disconnect / Switch Server" };
            new AlertDialog.Builder(this)!
                .SetTitle("Menu")!
                .SetItems(items, async (_, args) =>
                {
                    if (args.Which == 0) await SyncFromUiAsync();
                    else if (args.Which == 1) await _vm.LogoutAsync();
                })!
                .Show();
        }

        private void SyncSettingsUi()
        {
            _syncingPrefs = true;
            try
            {
                _autoLoginCb.Checked = _vm.Settings.AutoLogin;
                _lowBwCb.Checked = _vm.Settings.LowBandwidthMode;
                _enterSendCb.Checked = _vm.Settings.EnterToSend;
                _notifyCb.Checked = _vm.Settings.EnableNotifications;
                _muteGroupsCb.Checked = _vm.Settings.MuteAllGroupsByDefault;
                _teamsEnableCb.Checked = _vm.Settings.EnableTeamsBridge;
                _teamsUrlEdit.Text = _vm.Settings.TeamsBridgeUrl;
                _teamsTokenEdit.Text = _vm.Settings.TeamsBridgeToken;
                RefreshSelfAvatar();
            }
            finally
            {
                _syncingPrefs = false;
            }
        }

        private void OnMainPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            RunOnUiThread(() =>
            {
                _headerTitle.Text = _vm.SelfDisplayName;
                _headerStatus.Text = _vm.SelfHeaderSubtitle;
                _tabButtons[4].Visibility = (!_vm.IsHubMode && _vm.IsTeamsConnected) ? ViewStates.Visible : ViewStates.Gone;
                if ((_vm.IsHubMode || !_vm.IsTeamsConnected) && _vm.SelectedTabIndex == 4) SwitchTab(0);
                if (_platformFilterBar != null)
                {
                    _platformFilterBar.Visibility = _vm.IsHubMode ? ViewStates.Visible : ViewStates.Gone;
                    UpdatePlatformFilterBar();
                }
                if (_teamsSettingsSection != null)
                {
                    _teamsSettingsSection.Visibility = _vm.IsHubMode ? ViewStates.Gone : ViewStates.Visible;
                }
                RefreshSelfAvatar();
            });
        }

        private void RefreshSelfAvatar()
        {
            if (_headerAvatar == null) return;
            if (!_vm.Settings.LowBandwidthMode && !string.IsNullOrEmpty(_vm.SelfAvatarUrl))
            {
                AndroidAppServices.Current.ImageLoader.LoadInto(_headerAvatar, _vm.SelfAvatarUrl, 64);
            }
            else
            {
                _headerAvatar.Visibility = ViewStates.Gone;
            }
        }

        private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            RunOnUiThread(() =>
            {
                _chatAdapter.NotifyDataSetChanged();
                _teamsAdapter.NotifyDataSetChanged();
                _contactAdapter.NotifyDataSetChanged();
                _groupAdapter.NotifyDataSetChanged();
                UpdateNoRecentsHintVisibility();
            });
        }

        public void NavigateToMain() { }
        public void NavigateToServerSettings() => NavigateToLogin();

        public void NavigateToLogin()
        {
            RunOnUiThread(() =>
            {
                var intent = new Intent(this, typeof(LoginActivity));
                intent.PutExtra("manual_logout", true);
                StartActivity(intent);
                Finish();
            });
        }

        public void NavigateToChat(ConversationSummary conversation)
        {
            var intent = new Intent(this, typeof(ChatRoomActivity));
            intent.PutExtra("conv_type", (int)conversation.Key.Type);
            intent.PutExtra("peer_id", conversation.Key.PeerId);
            intent.PutExtra("title", conversation.Title);
            StartActivity(intent);
        }

        public void GoBack() => Finish();

        protected override void OnDestroy()
        {
            _vm.PropertyChanged -= OnMainPropertyChanged;
            _vm.ChatList.PropertyChanged -= OnChatListPropertyChanged;
            _vm.ChatList.Conversations.CollectionChanged -= OnCollectionChanged;
            _vm.TeamsConversations.CollectionChanged -= OnCollectionChanged;
            _vm.Contacts.Entries.CollectionChanged -= OnCollectionChanged;
            _vm.Groups.Groups.CollectionChanged -= OnCollectionChanged;
            AndroidAppServices.Current.SessionStore.ConversationsChanged -= OnStoreConversationsChanged;
            _vm.Dispose();
            base.OnDestroy();
        }

        private int Dp(int dp) => (int)(dp * (Resources?.DisplayMetrics?.Density ?? 1f));

        private void CyclePlatformFilter()
        {
            if (!_vm.IsHubMode || _vm.PlatformFilters.Count == 0) return;
            var currentIdx = -1;
            for (var i = 0; i < _vm.PlatformFilters.Count; i++)
            {
                if (_vm.PlatformFilters[i].IsSelected)
                {
                    currentIdx = i;
                    break;
                }
            }
            var nextIdx = (currentIdx + 1) % _vm.PlatformFilters.Count;
            _vm.SelectPlatformFilterCommand.Execute(_vm.PlatformFilters[nextIdx].Code);
            UpdatePlatformFilterBar();
        }

        private void UpdatePlatformFilterBar()
        {
            if (_platformFilterBar == null) return;
            var activeLabel = "All";
            foreach (var chip in _vm.PlatformFilters)
            {
                if (chip.IsSelected)
                {
                    activeLabel = chip.Label;
                    break;
                }
            }
            var qrHint = string.IsNullOrEmpty(_vm.PlatformQrAlertText) ? string.Empty : $" | {_vm.PlatformQrAlertText}";
            _platformFilterBar.Text = $"[*] Filter: {activeLabel}{qrHint}";
        }

        private sealed class ConversationAdapter : BaseAdapter<ConversationSummary>
        {
            private readonly Context _ctx;
            private readonly IList<ConversationSummary> _items;
            private readonly Func<bool> _isLowBandwidth;
            public ConversationAdapter(Context ctx, IList<ConversationSummary> items, Func<bool> isLowBandwidth)
            {
                _ctx = ctx;
                _items = items;
                _isLowBandwidth = isLowBandwidth;
            }
            public override ConversationSummary this[int position] => _items[position];
            public override int Count => _items.Count;
            public override long GetItemId(int position) => position;

            public override View GetView(int position, View? convertView, ViewGroup? parent)
            {
                var row = convertView as LinearLayout ?? BuildRow(_ctx);
                var item = _items[position];
                var avatar = (ImageView)row.GetChildAt(0)!;
                var textCol = (LinearLayout)row.GetChildAt(1)!;
                var titleTv = (TextView)textCol.GetChildAt(0)!;
                var previewTv = (TextView)textCol.GetChildAt(1)!;
                row.SetBackgroundColor(Color.ParseColor(item.IsPinned ? "#E9E2F6" : "#FFFFFF"));
                if (!_isLowBandwidth() && !string.IsNullOrEmpty(item.AvatarUrl))
                {
                    AndroidAppServices.Current.ImageLoader.LoadInto(avatar, item.AvatarUrl, 80);
                }
                else
                {
                    avatar.Tag = null;
                    avatar.SetImageDrawable(null);
                    avatar.Visibility = ViewStates.Gone;
                }
                var platformPrefix = item.ShowPlatformBadge ? $"[{item.PlatformBadgeText}] " : string.Empty;
                var pinPrefix = item.IsPinned ? "[Pin] " : string.Empty;
                var mutePrefix = item.IsMuted ? "[Mute] " : string.Empty;
                var unreadBadge = item.UnreadCount > 0 ? $" [{item.UnreadCount}]" : string.Empty;
                titleTv.Text = platformPrefix + pinPrefix + mutePrefix + item.Title + unreadBadge;
                previewTv.Text = item.LastMessagePreview;
                return row;
            }

            private static LinearLayout BuildRow(Context ctx)
            {
                var d = ctx.Resources?.DisplayMetrics?.Density ?? 1f;
                var row = new LinearLayout(ctx)
                {
                    Orientation = Orientation.Horizontal,
                    LayoutParameters = new AbsListView.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                };
                row.SetGravity(GravityFlags.CenterVertical);
                row.SetPadding((int)(8 * d), (int)(6 * d), (int)(8 * d), (int)(6 * d));

                var avatar = new ImageView(ctx)
                {
                    LayoutParameters = new LinearLayout.LayoutParams((int)(34 * d), (int)(34 * d)),
                    Visibility = ViewStates.Gone
                };
                avatar.SetScaleType(ImageView.ScaleType.CenterCrop);
                ((LinearLayout.LayoutParams)avatar.LayoutParameters).SetMargins(0, 0, (int)(8 * d), 0);

                var textCol = new LinearLayout(ctx)
                {
                    Orientation = Orientation.Vertical,
                    LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
                };
                var t1 = new TextView(ctx)
                {
                    LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                };
                t1.SetTextSize(ComplexUnitType.Dip, 15f);
                t1.SetTextColor(Color.ParseColor("#222222"));
                t1.SetSingleLine(true);
                t1.Ellipsize = TextUtils.TruncateAt.End;
                var t2 = new TextView(ctx)
                {
                    LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                };
                t2.SetTextSize(ComplexUnitType.Dip, 12.5f);
                t2.SetTextColor(Color.ParseColor("#666666"));
                t2.SetSingleLine(true);
                t2.Ellipsize = TextUtils.TruncateAt.End;
                textCol.AddView(t1);
                textCol.AddView(t2);
                row.AddView(avatar);
                row.AddView(textCol);
                return row;
            }
        }

        private sealed class ContactAdapter : BaseAdapter<ContactListEntry>
        {
            private readonly Context _ctx;
            private readonly IList<ContactListEntry> _items;
            private readonly Func<bool> _isLowBandwidth;
            public ContactAdapter(Context ctx, IList<ContactListEntry> items, Func<bool> isLowBandwidth)
            {
                _ctx = ctx;
                _items = items;
                _isLowBandwidth = isLowBandwidth;
            }
            public override ContactListEntry this[int position] => _items[position];
            public override int Count => _items.Count;
            public override long GetItemId(int position) => position;
            public override int ViewTypeCount => 2;
            public override int GetItemViewType(int position) => _items[position].IsHeader ? 0 : 1;

            public override View GetView(int position, View? convertView, ViewGroup? parent)
            {
                var item = _items[position];
                var d = _ctx.Resources?.DisplayMetrics?.Density ?? 1f;
                if (item.IsHeader)
                {
                    var tv = convertView as TextView ?? new TextView(_ctx)
                    {
                        LayoutParameters = new AbsListView.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                    };
                    tv.SetSingleLine(true);
                    tv.Ellipsize = TextUtils.TruncateAt.End;
                    tv.SetTextSize(ComplexUnitType.Dip, 14f);
                    tv.SetTypeface(null, TypefaceStyle.Bold);
                    tv.SetBackgroundColor(Color.ParseColor("#ECEEF4"));
                    tv.SetTextColor(Color.ParseColor("#333344"));
                    tv.SetPadding((int)(8 * d), (int)(7 * d), (int)(8 * d), (int)(7 * d));
                    var arrow = item.IsExpanded ? "▼" : "▶";
                    tv.Text = $"{arrow} {item.CategoryName} ({item.Count})";
                    return tv;
                }

                var row = convertView as LinearLayout ?? BuildContactRow(_ctx, d);
                var avatar = (ImageView)row.GetChildAt(0)!;
                var nameTv = (TextView)row.GetChildAt(1)!;
                var c = item.Contact;
                if (!_isLowBandwidth() && c != null && !string.IsNullOrEmpty(c.AvatarUrl))
                {
                    AndroidAppServices.Current.ImageLoader.LoadInto(avatar, c.AvatarUrl, 80);
                }
                else
                {
                    avatar.Tag = null;
                    avatar.SetImageDrawable(null);
                    avatar.Visibility = ViewStates.Gone;
                }
                nameTv.Text = c != null ? $"{c.DisplayName} ({c.UserId})" : string.Empty;
                return row;
            }

            private static LinearLayout BuildContactRow(Context ctx, float d)
            {
                var row = new LinearLayout(ctx)
                {
                    Orientation = Orientation.Horizontal,
                    LayoutParameters = new AbsListView.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                };
                row.SetGravity(GravityFlags.CenterVertical);
                row.SetBackgroundColor(Color.White);
                row.SetPadding((int)(14 * d), (int)(6 * d), (int)(8 * d), (int)(6 * d));

                var avatar = new ImageView(ctx)
                {
                    LayoutParameters = new LinearLayout.LayoutParams((int)(28 * d), (int)(28 * d)),
                    Visibility = ViewStates.Gone
                };
                avatar.SetScaleType(ImageView.ScaleType.CenterCrop);
                ((LinearLayout.LayoutParams)avatar.LayoutParameters).SetMargins(0, 0, (int)(8 * d), 0);

                var tv = new TextView(ctx)
                {
                    LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
                };
                tv.SetTextSize(ComplexUnitType.Dip, 14.5f);
                tv.SetTextColor(Color.ParseColor("#222222"));
                tv.SetSingleLine(true);
                tv.Ellipsize = TextUtils.TruncateAt.End;
                row.AddView(avatar);
                row.AddView(tv);
                return row;
            }
        }

        private sealed class GroupAdapter : BaseAdapter<GroupInfo>
        {
            private readonly Context _ctx;
            private readonly IList<GroupInfo> _items;
            private readonly Func<bool> _isLowBandwidth;
            public GroupAdapter(Context ctx, IList<GroupInfo> items, Func<bool> isLowBandwidth)
            {
                _ctx = ctx;
                _items = items;
                _isLowBandwidth = isLowBandwidth;
            }
            public override GroupInfo this[int position] => _items[position];
            public override int Count => _items.Count;
            public override long GetItemId(int position) => position;

            public override View GetView(int position, View? convertView, ViewGroup? parent)
            {
                var d = _ctx.Resources?.DisplayMetrics?.Density ?? 1f;
                var row = convertView as LinearLayout ?? BuildGroupRow(_ctx, d);
                var avatar = (ImageView)row.GetChildAt(0)!;
                var tv = (TextView)row.GetChildAt(1)!;
                var item = _items[position];
                if (!_isLowBandwidth() && !string.IsNullOrEmpty(item.AvatarUrl))
                {
                    AndroidAppServices.Current.ImageLoader.LoadInto(avatar, item.AvatarUrl, 80);
                }
                else
                {
                    avatar.Tag = null;
                    avatar.SetImageDrawable(null);
                    avatar.Visibility = ViewStates.Gone;
                }
                tv.Text = $"{item.Name} ({item.GroupId})";
                return row;
            }

            private static LinearLayout BuildGroupRow(Context ctx, float d)
            {
                var row = new LinearLayout(ctx)
                {
                    Orientation = Orientation.Horizontal,
                    LayoutParameters = new AbsListView.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                };
                row.SetGravity(GravityFlags.CenterVertical);
                row.SetBackgroundColor(Color.White);
                row.SetPadding((int)(8 * d), (int)(6 * d), (int)(8 * d), (int)(6 * d));

                var avatar = new ImageView(ctx)
                {
                    LayoutParameters = new LinearLayout.LayoutParams((int)(28 * d), (int)(28 * d)),
                    Visibility = ViewStates.Gone
                };
                avatar.SetScaleType(ImageView.ScaleType.CenterCrop);
                ((LinearLayout.LayoutParams)avatar.LayoutParameters).SetMargins(0, 0, (int)(8 * d), 0);

                var tv = new TextView(ctx)
                {
                    LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
                };
                tv.SetTextSize(ComplexUnitType.Dip, 14.5f);
                tv.SetTextColor(Color.ParseColor("#222222"));
                tv.SetSingleLine(true);
                tv.Ellipsize = TextUtils.TruncateAt.End;
                row.AddView(avatar);
                row.AddView(tv);
                return row;
            }
        }
    }
}
