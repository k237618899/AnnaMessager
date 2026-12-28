using System;
using System.Collections.Specialized;
using Windows.UI.Core;
using Windows.UI.Input;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;
using Anna.Core.Domain;
using Anna.Core.ViewModels;
using Anna.UWP.Services;

namespace Anna.UWP.Views
{
    public sealed partial class MainShellPage : Page
    {
        private const string PaneWidthSettingKey = "ChatListPaneWidth";
        private const double DefaultPaneWidth = 340.0;
        private const double MinPaneWidth = 240.0;
        private const double MaxPaneWidth = 560.0;
        private MainViewModel _vm;
        private ScrollViewer _chatScrollViewer;
        private bool _isChatListAtTop = true;
        private bool _isPinningChatListTop;
        private bool _isDraggingSplitter;
        private double _dragStartX;
        private double _dragStartWidth;
        private double _savedPaneWidth = DefaultPaneWidth;

        public MainShellPage()
        {
            InitializeComponent();
            SyncTeamsPivotVisibility(false);
            LoadSavedPaneWidth();
        }

        private void LoadSavedPaneWidth()
        {
            try
            {
                var settings = Windows.Storage.ApplicationData.Current.LocalSettings;
                if (settings.Values.TryGetValue(PaneWidthSettingKey, out var raw) && raw is double w)
                {
                    _savedPaneWidth = ClampPaneWidth(w);
                }
            }
            catch
            {
                _savedPaneWidth = DefaultPaneWidth;
            }
            ApplyPaneWidthIfWide();
        }

        private static double ClampPaneWidth(double width)
        {
            if (double.IsNaN(width) || double.IsInfinity(width)) return DefaultPaneWidth;
            return Math.Max(MinPaneWidth, Math.Min(MaxPaneWidth, width));
        }

        private void ApplyPaneWidthIfWide()
        {
            if (LeftColumn == null || DetailPane == null) return;
            if (DetailPane.Visibility == Visibility.Visible)
            {
                LeftColumn.Width = new GridLength(_savedPaneWidth, GridUnitType.Pixel);
            }
        }

        private void AdaptiveStates_CurrentStateChanged(object sender, VisualStateChangedEventArgs e)
        {
            if (e?.NewState?.Name == "WideState")
            {
                ApplyPaneWidthIfWide();
            }
        }

        private void PaneSplitter_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            try { Window.Current.CoreWindow.PointerCursor = new CoreCursor(CoreCursorType.SizeWestEast, 1); } catch { }
        }

        private void PaneSplitter_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (_isDraggingSplitter) return;
            try { Window.Current.CoreWindow.PointerCursor = new CoreCursor(CoreCursorType.Arrow, 0); } catch { }
        }

        private void PaneSplitter_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (DetailPane.Visibility != Visibility.Visible) return;
            _isDraggingSplitter = true;
            _dragStartX = e.GetCurrentPoint(this).Position.X;
            _dragStartWidth = LeftColumn.ActualWidth > 0 ? LeftColumn.ActualWidth : _savedPaneWidth;
            PaneSplitter.CapturePointer(e.Pointer);
            e.Handled = true;
        }

        private void PaneSplitter_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDraggingSplitter) return;
            var currentX = e.GetCurrentPoint(this).Position.X;
            var nextWidth = ClampPaneWidth(_dragStartWidth + (currentX - _dragStartX));
            _savedPaneWidth = nextWidth;
            LeftColumn.Width = new GridLength(nextWidth, GridUnitType.Pixel);
            e.Handled = true;
        }

        private void PaneSplitter_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDraggingSplitter) return;
            _isDraggingSplitter = false;
            try { PaneSplitter.ReleasePointerCapture(e.Pointer); } catch { }
            try { Window.Current.CoreWindow.PointerCursor = new CoreCursor(CoreCursorType.Arrow, 0); } catch { }
            try
            {
                Windows.Storage.ApplicationData.Current.LocalSettings.Values[PaneWidthSettingKey] = _savedPaneWidth;
            }
            catch
            {
            }
            e.Handled = true;
        }

        private void PaneSplitter_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            _savedPaneWidth = DefaultPaneWidth;
            ApplyPaneWidthIfWide();
            try
            {
                Windows.Storage.ApplicationData.Current.LocalSettings.Values[PaneWidthSettingKey] = _savedPaneWidth;
            }
            catch
            {
            }
            e.Handled = true;
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            if (Frame != null && Frame.BackStack.Count > 0)
            {
                Frame.BackStack.Clear();
                SystemNavigationManager.GetForCurrentView().AppViewBackButtonVisibility = AppViewBackButtonVisibility.Collapsed;
            }
            SystemNavigationManager.GetForCurrentView().BackRequested += OnBackRequested;
            if (_vm == null)
            {
                _vm = UwpAppServices.Current.CreateMainViewModel();
                _vm.ChatList.Conversations.CollectionChanged += OnConversationsCollectionChanged;
                _vm.PropertyChanged += OnMainViewModelPropertyChanged;
                DataContext = _vm;
            }
            SyncTeamsPivotVisibility(!_vm.IsHubMode && _vm.IsTeamsConnected);
            UwpAppServices.Current.BackgroundController.StatusChanged -= OnBackgroundStatusChanged;
            UwpAppServices.Current.BackgroundController.StatusChanged += OnBackgroundStatusChanged;
            await _vm.Settings.LoadAsync();
            UpdateBackgroundStatusText();
            await _vm.EnsureConnectedOnStartupAsync();
        }

        private void OnMainViewModelPropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if ((e.PropertyName == nameof(MainViewModel.IsTeamsConnected) || e.PropertyName == nameof(MainViewModel.IsHubMode)) && _vm != null)
            {
                UwpAppServices.Current.Dispatcher.Post(() => SyncTeamsPivotVisibility(!_vm.IsHubMode && _vm.IsTeamsConnected));
            }
        }

        private void PlatformFilterChip_Click(object sender, RoutedEventArgs e)
        {
            if (_vm != null && sender is FrameworkElement fe && fe.Tag is string code)
            {
                _vm.SelectPlatformFilterCommand.Execute(code);
            }
        }

        private void SyncTeamsPivotVisibility(bool show)
        {
            if (MainPivot == null || TeamsPivotItem == null) return;
            var contains = MainPivot.Items.Contains(TeamsPivotItem);
            if (show && !contains)
            {
                MainPivot.Items.Add(TeamsPivotItem);
            }
            else if (!show && contains)
            {
                if (MainPivot.SelectedItem == TeamsPivotItem)
                {
                    MainPivot.SelectedIndex = 0;
                }
                MainPivot.Items.Remove(TeamsPivotItem);
            }
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            SystemNavigationManager.GetForCurrentView().BackRequested -= OnBackRequested;
            UwpAppServices.Current.BackgroundController.StatusChanged -= OnBackgroundStatusChanged;
        }

        private void OnBackgroundStatusChanged(object sender, EventArgs e)
        {
            UwpAppServices.Current.Dispatcher.Post(UpdateBackgroundStatusText);
        }

        private void UpdateBackgroundStatusText()
        {
            if (BackgroundModeStatusText != null)
            {
                BackgroundModeStatusText.Text = UwpAppServices.Current.BackgroundController.StatusText;
            }
        }

        private void OnBackRequested(object sender, BackRequestedEventArgs e)
        {
            if (TryCloseOverlays())
            {
                e.Handled = true;
            }
        }

        public bool TryCloseOverlays()
        {
            if (SettingsOverlay.Visibility == Visibility.Visible)
            {
                SettingsOverlay.Visibility = Visibility.Collapsed;
                if (_vm != null)
                {
                    var _ = _vm.Settings.SaveAsync();
                }
                return true;
            }
            if (InlineRoomView.Visibility == Visibility.Visible && InlineRoomView.TryCloseOverlays())
            {
                return true;
            }
            return false;
        }

        private void SelfProfile_Tapped(object sender, TappedRoutedEventArgs e)
        {
            UpdateBackgroundStatusText();
            SettingsOverlay.Visibility = Visibility.Visible;
        }

        private void SettingsBtn_Click(object sender, RoutedEventArgs e)
        {
            UpdateBackgroundStatusText();
            SettingsOverlay.Visibility = SettingsOverlay.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private async void CloseSettings_Click(object sender, RoutedEventArgs e)
        {
            SettingsOverlay.Visibility = Visibility.Collapsed;
            if (_vm != null)
            {
                await _vm.Settings.SaveAsync();
            }
        }

        private void ChatItem_Holding(object sender, HoldingRoutedEventArgs e)
        {
            if (e.HoldingState != HoldingState.Started) return;
            var element = sender as FrameworkElement;
            var conv = element?.DataContext as ConversationSummary;
            if (element != null && conv != null && _vm != null)
            {
                e.Handled = true;
                ShowChatContextMenu(element, conv);
            }
        }

        private void ChatItem_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            var element = sender as FrameworkElement;
            var conv = element?.DataContext as ConversationSummary;
            if (element != null && conv != null && _vm != null)
            {
                e.Handled = true;
                ShowChatContextMenu(element, conv);
            }
        }

        private void ShowChatContextMenu(FrameworkElement target, ConversationSummary conv)
        {
            var flyout = new MenuFlyout();
            var muteItem = new MenuFlyoutItem
            {
                Text = conv.IsMuted ? "取消靜音通知 (Unmute)" : "靜音通知 (Mute)"
            };
            muteItem.Click += (_, __) => _vm?.ChatList.ToggleMuteCommand.Execute(conv);

            var pinItem = new MenuFlyoutItem
            {
                Text = conv.IsPinned ? "取消置頂 (Unpin)" : "置頂會話 (Pin)"
            };
            pinItem.Click += (_, __) => _vm?.ChatList.TogglePinCommand.Execute(conv);

            flyout.Items.Add(muteItem);
            flyout.Items.Add(pinItem);
            flyout.ShowAt(target);
        }

        private void GoToFriends_Click(object sender, RoutedEventArgs e)
        {
            if (_vm != null)
            {
                _vm.SelectedTabIndex = 1;
            }
        }

        public bool TryOpenInPlace(ConversationSummary conversation)
        {
            if (conversation == null) return false;
            if (DetailPane.Visibility != Visibility.Visible) return false;

            EmptyDetailText.Visibility = Visibility.Collapsed;
            InlineRoomView.Visibility = Visibility.Visible;
            var roomVm = UwpAppServices.Current.CreateChatRoomViewModel();
            var _ = InlineRoomView.LoadConversationAsync(roomVm, conversation.Key, conversation.Title);
            return true;
        }

        private void ChatListView_Loaded(object sender, RoutedEventArgs e)
        {
            if (_chatScrollViewer == null)
            {
                _chatScrollViewer = FindDescendant<ScrollViewer>(ChatListView);
                if (_chatScrollViewer != null)
                {
                    _chatScrollViewer.ViewChanged += OnChatScrollViewerViewChanged;
                    _isChatListAtTop = _chatScrollViewer.VerticalOffset <= 8.0;
                }
            }
        }

        private void OnChatScrollViewerViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            if (_chatScrollViewer == null || _isPinningChatListTop) return;
            _isChatListAtTop = _chatScrollViewer.VerticalOffset <= 8.0;
        }

        private void OnConversationsCollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (!_isChatListAtTop || _chatScrollViewer == null) return;
            if (e.Action != NotifyCollectionChangedAction.Move &&
                e.Action != NotifyCollectionChangedAction.Add &&
                e.Action != NotifyCollectionChangedAction.Reset)
            {
                return;
            }

            if (e.Action != NotifyCollectionChangedAction.Reset && e.NewStartingIndex != 0 && e.OldStartingIndex != 0)
            {
                return;
            }

            _isPinningChatListTop = true;
            var _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
            {
                try
                {
                    if (_isChatListAtTop && _chatScrollViewer != null && _chatScrollViewer.VerticalOffset > 0.5)
                    {
                        _chatScrollViewer.ChangeView(null, 0.0, null, true);
                    }
                }
                finally
                {
                    _isPinningChatListTop = false;
                }
            });
        }

        private static T FindDescendant<T>(DependencyObject root) where T : DependencyObject
        {
            if (root == null) return null;
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T typed) return typed;
                var nested = FindDescendant<T>(child);
                if (nested != null) return nested;
            }
            return null;
        }

        private void ChatList_ItemClick(object sender, ItemClickEventArgs e)
        {
            var conv = e.ClickedItem as ConversationSummary;
            if (conv != null && _vm != null)
            {
                _vm.ChatList.OpenConversationCommand.Execute(conv);
            }
        }

        private void ContactList_ItemClick(object sender, ItemClickEventArgs e)
        {
            var entry = e.ClickedItem as ContactListEntry;
            if (entry == null || _vm == null) return;
            if (entry.IsHeader)
            {
                _vm.Contacts.ToggleCategoryCommand.Execute(entry.CategoryName);
            }
            else if (entry.Contact != null)
            {
                _vm.Contacts.OpenContactCommand.Execute(entry.Contact);
            }
        }

        private void GroupList_ItemClick(object sender, ItemClickEventArgs e)
        {
            var group = e.ClickedItem as GroupInfo;
            if (group != null && _vm != null)
            {
                _vm.Groups.OpenGroupCommand.Execute(group);
            }
        }

        private void TeamsList_ItemClick(object sender, ItemClickEventArgs e)
        {
            var conv = e.ClickedItem as ConversationSummary;
            if (conv != null && _vm != null)
            {
                _vm.OpenTeamsConversationCommand.Execute(conv);
            }
        }
    }
}
