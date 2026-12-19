using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using Anna.Android.Services;
using Anna.Core.Domain;
using Anna.Core.ViewModels;

namespace Anna.Android
{
    [Activity(Label = "Chat", ScreenOrientation = ScreenOrientation.Portrait, ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden)]
    public sealed class ChatRoomActivity : Activity
    {
        private const int OlderButtonId = 1000;
        private const int MessageListId = 1001;
        private const int FaceButtonId = 1004;
        private const int InputBoxId = 1002;
        private const int SendButtonId = 1003;

        private ChatRoomViewModel _vm = null!;
        private TextView _titleView = null!;
        private Button _olderBtn = null!;
        private ListView _messageList = null!;
        private LinearLayout _replyBar = null!;
        private TextView _replyLabel = null!;
        private Button _faceButton = null!;
        private EditText _inputBox = null!;
        private Button _sendButton = null!;
        private MessageAdapter _adapter = null!;
        private bool _lowBandwidth;
        private bool _enterToSend = true;
        private bool _isPrepending;
        private int _savedFirstPos;
        private int _savedTopOffset;
        private int _lastPrependedCount;

        protected override async void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            AndroidAppServices.Initialize(this);

            var convType = (ConversationType)(Intent?.GetIntExtra("conv_type", 0) ?? 0);
            var peerId = Intent?.GetStringExtra("peer_id") ?? string.Empty;
            var title = Intent?.GetStringExtra("title") ?? peerId;

            var prefs = await AndroidAppServices.Current.Storage.GetPreferencesAsync();
            _lowBandwidth = prefs.LowBandwidthMode;
            _enterToSend = prefs.EnterToSend;

            _vm = AndroidAppServices.Current.CreateChatRoomViewModel();
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            _vm.Messages.CollectionChanged += OnMessagesChanged;
            _vm.HistoryPrepending += OnHistoryPrepending;
            _vm.HistoryPrepended += OnHistoryPrepended;
            _vm.ScrollToBottomRequested += OnScrollToBottomRequested;

            BuildLayout();
            await _vm.OpenAsync(new ConversationKey(convType, peerId), title);
            ScrollToBottom();
        }

        private void BuildLayout()
        {
            var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
            root.SetBackgroundColor(Color.White);

            // Header
            var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            header.SetGravity(GravityFlags.CenterVertical);
            header.SetBackgroundColor(Color.ParseColor("#765CA8"));
            header.SetPadding(Dp(6), Dp(5), Dp(6), Dp(5));

            _titleView = new TextView(this)
            {
                Text = "Chat",
                LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
            };
            _titleView.SetTextSize(ComplexUnitType.Dip, 15f);
            _titleView.SetTextColor(Color.White);
            _titleView.SetSingleLine(true);
            _titleView.Ellipsize = TextUtils.TruncateAt.End;
            header.AddView(_titleView);

            _olderBtn = new Button(this)
            {
                Id = OlderButtonId,
                Text = "Older",
                Focusable = true,
                NextFocusDownId = MessageListId
            };
            _olderBtn.SetTextSize(ComplexUnitType.Dip, 12f);
            _olderBtn.SetAllCaps(false);
            _olderBtn.SetMinWidth(0);
            _olderBtn.SetMinimumWidth(0);
            _olderBtn.SetMinHeight(0);
            _olderBtn.SetMinimumHeight(0);
            _olderBtn.SetTextColor(Color.White);
            _olderBtn.SetBackgroundResource(Resource.Drawable.dpad_button_bg);
            _olderBtn.SetPadding(Dp(6), Dp(4), Dp(6), Dp(4));
            _olderBtn.Click += async (_, __) =>
            {
                if (!_olderBtn.Enabled) return;
                _olderBtn.Enabled = false;
                _olderBtn.Text = "...";
                _lastPrependedCount = 0;
                try
                {
                    await _vm.LoadOlderHistoryAsync();
                    _messageList.Post(() =>
                    {
                        var added = _lastPrependedCount;
                        if (added <= 0)
                        {
                            Toast.MakeText(this, "No older messages", ToastLength.Short)?.Show();
                        }
                        else
                        {
                            Toast.MakeText(this, $"Loaded {added} older", ToastLength.Short)?.Show();
                        }
                    });
                }
                finally
                {
                    _olderBtn.Text = "Older";
                    _olderBtn.Enabled = true;
                }
            };
            header.AddView(_olderBtn);
            root.AddView(header);

            // Message ListView
            _messageList = new ListView(this)
            {
                Id = MessageListId,
                Focusable = true,
                DividerHeight = 1,
                StackFromBottom = true,
                TranscriptMode = TranscriptMode.Normal,
                NextFocusUpId = OlderButtonId,
                NextFocusDownId = InputBoxId,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f)
            };
            _messageList.SetDrawSelectorOnTop(true);
            _messageList.SetSelector(Resource.Drawable.dpad_list_selector);
            _messageList.ItemClick += OnMessageItemClick;
            _messageList.Scroll += OnMessageListScroll;
            _adapter = new MessageAdapter(this, _vm, _vm.Messages, _lowBandwidth);
            _messageList.Adapter = _adapter;
            root.AddView(_messageList);

            // Reply Banner
            _replyBar = new LinearLayout(this)
            {
                Orientation = Orientation.Horizontal,
                Visibility = ViewStates.Gone
            };
            _replyBar.SetBackgroundColor(Color.ParseColor("#EFEFF5"));
            _replyBar.SetPadding(Dp(6), Dp(4), Dp(6), Dp(4));
            _replyLabel = new TextView(this)
            {
                LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
            };
            _replyLabel.SetTextSize(ComplexUnitType.Dip, 13f);
            _replyLabel.SetSingleLine(true);
            _replyLabel.Ellipsize = TextUtils.TruncateAt.End;
            var cancelReplyBtn = new Button(this) { Text = "×", Focusable = true };
            cancelReplyBtn.SetTextSize(ComplexUnitType.Dip, 13f);
            cancelReplyBtn.SetAllCaps(false);
            cancelReplyBtn.SetMinWidth(0);
            cancelReplyBtn.SetMinimumWidth(0);
            cancelReplyBtn.SetMinHeight(0);
            cancelReplyBtn.SetMinimumHeight(0);
            cancelReplyBtn.SetPadding(Dp(6), Dp(2), Dp(6), Dp(2));
            cancelReplyBtn.Click += (_, __) => _vm.ReplyTarget = null;
            _replyBar.AddView(_replyLabel);
            _replyBar.AddView(cancelReplyBtn);
            root.AddView(_replyBar);

            // Bottom Input Bar (100% D-Pad focusable)
            var inputBar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            inputBar.SetGravity(GravityFlags.CenterVertical);
            inputBar.SetBackgroundColor(Color.ParseColor("#F7F8FA"));
            inputBar.SetPadding(Dp(6), Dp(4), Dp(6), Dp(4));

            _faceButton = new Button(this)
            {
                Id = FaceButtonId,
                Text = "☺",
                Focusable = true,
                NextFocusRightId = InputBoxId,
                NextFocusUpId = MessageListId
            };
            _faceButton.SetTextSize(ComplexUnitType.Dip, 14f);
            _faceButton.SetAllCaps(false);
            _faceButton.SetMinWidth(0);
            _faceButton.SetMinimumWidth(0);
            _faceButton.SetMinHeight(0);
            _faceButton.SetMinimumHeight(0);
            _faceButton.SetPadding(Dp(8), Dp(5), Dp(8), Dp(5));
            _faceButton.SetTextColor(Color.White);
            _faceButton.SetBackgroundResource(Resource.Drawable.dpad_button_bg);
            var faceLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
            faceLp.SetMargins(0, 0, Dp(5), 0);
            _faceButton.LayoutParameters = faceLp;
            _faceButton.Click += (_, __) => ShowFacePickerDialog();

            _inputBox = new EditText(this)
            {
                Id = InputBoxId,
                Hint = "Message...",
                Focusable = true,
                FocusableInTouchMode = true,
                NextFocusUpId = MessageListId,
                NextFocusLeftId = FaceButtonId,
                NextFocusRightId = SendButtonId,
                ImeOptions = ImeAction.Send,
                LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
            };
            _inputBox.SetTextSize(ComplexUnitType.Dip, 14.5f);
            _inputBox.SetMaxLines(3);
            _inputBox.SetBackgroundResource(Resource.Drawable.dpad_focus_bg);
            _inputBox.SetPadding(Dp(6), Dp(5), Dp(6), Dp(5));
            _inputBox.TextChanged += (_, __) => _vm.InputText = _inputBox.Text ?? string.Empty;
            _inputBox.EditorAction += async (_, e) =>
            {
                if (e.ActionId == ImeAction.Send)
                {
                    e.Handled = true;
                    await SendAndClearAsync();
                }
            };
            _inputBox.KeyPress += async (_, e) =>
            {
                if (_enterToSend && e.KeyCode == Keycode.Enter && e.Event?.Action == KeyEventActions.Down)
                {
                    e.Handled = true;
                    await SendAndClearAsync();
                }
                else
                {
                    e.Handled = false;
                }
            };

            _sendButton = new Button(this)
            {
                Id = SendButtonId,
                Text = "Send",
                Focusable = true,
                NextFocusLeftId = InputBoxId,
                NextFocusUpId = MessageListId
            };
            _sendButton.SetTextSize(ComplexUnitType.Dip, 12.5f);
            _sendButton.SetAllCaps(false);
            _sendButton.SetMinWidth(0);
            _sendButton.SetMinimumWidth(0);
            _sendButton.SetMinHeight(0);
            _sendButton.SetMinimumHeight(0);
            _sendButton.SetPadding(Dp(8), Dp(6), Dp(8), Dp(6));
            _sendButton.SetTextColor(Color.White);
            _sendButton.SetBackgroundResource(Resource.Drawable.dpad_button_bg);
            var sendLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
            sendLp.SetMargins(Dp(5), 0, 0, 0);
            _sendButton.LayoutParameters = sendLp;
            _sendButton.Click += async (_, __) => await SendAndClearAsync();

            inputBar.AddView(_faceButton);
            inputBar.AddView(_inputBox);
            inputBar.AddView(_sendButton);
            root.AddView(inputBar);

            SetContentView(root);
        }

        private async System.Threading.Tasks.Task SendAndClearAsync()
        {
            await _vm.SendTextAsync();
            RunOnUiThread(() =>
            {
                _inputBox.Text = string.Empty;
                ScrollToBottom();
            });
        }

        private void OpenExternalMediaIntent(string url, string mimeType, string fallbackError)
        {
            if (string.IsNullOrEmpty(url))
            {
                Toast.MakeText(this, "Media URL unavailable.", ToastLength.Short)?.Show();
                return;
            }

            try
            {
                var intent = new Intent(Intent.ActionView);
                intent.SetDataAndType(global::Android.Net.Uri.Parse(url), mimeType);
                StartActivity(intent);
            }
            catch
            {
                Toast.MakeText(this, fallbackError, ToastLength.Short)?.Show();
            }
        }

        private void OnMessageItemClick(object? sender, AdapterView.ItemClickEventArgs e)
        {
            if (e.Position < 0 || e.Position >= _vm.Messages.Count) return;
            ShowMessageActionsDialog(_vm.Messages[e.Position]);
        }

        private void ShowMessageActionsDialog(UnifiedMessage msg)
        {
            var firstImg = msg.Segments.OfType<ImageSegment>().FirstOrDefault();
            var replySeg = msg.Segments.OfType<ReplySegment>().FirstOrDefault();
            var forwardSeg = msg.Segments.OfType<ForwardSegment>().FirstOrDefault();
            var audioSeg = msg.Segments.OfType<AudioSegment>().FirstOrDefault();
            var videoSeg = msg.Segments.OfType<VideoSegment>().FirstOrDefault();
            var fileSeg = msg.Segments.OfType<FileSegment>().FirstOrDefault();

            var actions = new List<string>();
            if (firstImg != null) actions.Add("View Image");
            if (forwardSeg != null && !string.IsNullOrEmpty(forwardSeg.ForwardId)) actions.Add("View Forwarded");
            if (audioSeg != null) actions.Add("Play Audio");
            if (videoSeg != null) actions.Add("Play Video");
            if (fileSeg != null) actions.Add("Open File");
            if (replySeg != null && !string.IsNullOrEmpty(replySeg.TargetMessageId)) actions.Add("Jump to Quoted");
            actions.Add("Reply");
            actions.Add("Copy Text");
            if (msg.IsFromSelf) actions.Add("Recall");

            new AlertDialog.Builder(this)!
                .SetTitle(msg.SenderName)!
                .SetItems(actions.ToArray(), async (_, args) =>
                {
                    var chosen = actions[args.Which];
                    if (chosen == "View Image" && firstImg != null)
                    {
                        var url = await _vm.ResolveImageUrlAsync(firstImg);
                        if (!string.IsNullOrEmpty(url))
                        {
                            var intent = new Intent(this, typeof(ImageViewerActivity));
                            intent.PutExtra("image_url", url);
                            StartActivity(intent);
                        }
                    }
                    else if (chosen == "View Forwarded" && forwardSeg != null)
                    {
                        await ShowForwardDialogAsync(forwardSeg);
                    }
                    else if (chosen == "Play Audio" && audioSeg != null)
                    {
                        var url = await _vm.ResolveAudioUrlAsync(msg, audioSeg);
                        OpenExternalMediaIntent(url, "audio/*", "No audio player available.");
                    }
                    else if (chosen == "Play Video" && videoSeg != null)
                    {
                        var url = await _vm.ResolveMediaSegmentUrlAsync(videoSeg.Url, videoSeg.ResourceId);
                        OpenExternalMediaIntent(url, "video/*", "No video player available.");
                    }
                    else if (chosen == "Open File" && fileSeg != null)
                    {
                        var url = await _vm.ResolveFileUrlAsync(fileSeg);
                        var nameLower = (fileSeg.FileName ?? string.Empty).ToLowerInvariant();
                        if (!string.IsNullOrEmpty(url) &&
                            (nameLower.EndsWith(".jpg") || nameLower.EndsWith(".jpeg") || nameLower.EndsWith(".png") || nameLower.EndsWith(".gif") || nameLower.EndsWith(".bmp")))
                        {
                            var intent = new Intent(this, typeof(ImageViewerActivity));
                            intent.PutExtra("image_url", url);
                            StartActivity(intent);
                        }
                        else if (!string.IsNullOrEmpty(url) &&
                                 (nameLower.EndsWith(".mp4") || nameLower.EndsWith(".mkv") || nameLower.EndsWith(".mov") || nameLower.EndsWith(".webm") || nameLower.EndsWith(".avi")))
                        {
                            OpenExternalMediaIntent(url, "video/*", "No video player available.");
                        }
                        else if (!string.IsNullOrEmpty(url) &&
                                 (nameLower.EndsWith(".mp3") || nameLower.EndsWith(".wav") || nameLower.EndsWith(".m4a") || nameLower.EndsWith(".amr") || nameLower.EndsWith(".ogg")))
                        {
                            OpenExternalMediaIntent(url, "audio/*", "No audio player available.");
                        }
                        else
                        {
                            OpenExternalMediaIntent(url, "*/*", "No app available to open file.");
                        }
                    }
                    else if (chosen == "Jump to Quoted" && replySeg != null)
                    {
                        var target = await _vm.LocateOrLoadMessageAsync(replySeg.TargetMessageId);
                        if (target != null)
                        {
                            var idx = _vm.Messages.IndexOf(target);
                            if (idx >= 0) _messageList.SetSelection(idx);
                        }
                    }
                    else if (chosen == "Reply")
                    {
                        _vm.ReplyTarget = msg;
                        _inputBox.RequestFocus();
                    }
                    else if (chosen == "Copy Text")
                    {
                        var cm = GetSystemService(ClipboardService) as global::Android.Content.ClipboardManager;
                        if (cm != null)
                        {
                            cm.PrimaryClip = ClipData.NewPlainText("msg", msg.GetPreviewText());
                            Toast.MakeText(this, "Copied", ToastLength.Short)?.Show();
                        }
                    }
                    else if (chosen == "Recall")
                    {
                        await _vm.RecallCommand.ExecuteAsync(msg);
                    }
                })!
                .Show();
        }

        public override bool OnKeyDown(Keycode keyCode, KeyEvent? e)
        {
            if (keyCode == Keycode.Menu)
            {
                var jumpLabel = _vm.PendingBelowCount > 0 ? $"Jump to Bottom ({_vm.PendingBelowCount})" : "Jump to Bottom";
                var items = new[] { jumpLabel, "Load Older Messages" };
                new AlertDialog.Builder(this)!
                    .SetTitle("Chat Actions")!
                    .SetItems(items, async (_, args) =>
                    {
                        if (args.Which == 0)
                        {
                            _vm.MarkScrolledToBottomCommand.Execute(null);
                            ScrollToBottom();
                        }
                        else if (args.Which == 1)
                        {
                            await _vm.LoadOlderHistoryAsync();
                        }
                    })!
                    .Show();
                return true;
            }
            return base.OnKeyDown(keyCode, e);
        }

        private void OnMessageListScroll(object? sender, AbsListView.ScrollEventArgs e)
        {
            if (_isPrepending || _vm.IsLoadingHistory) return;
            if (e.TotalItemCount == 0)
            {
                _vm.MarkScrolledToBottomCommand.Execute(null);
                return;
            }

            var lastVisible = e.FirstVisibleItem + e.VisibleItemCount;
            if (lastVisible >= e.TotalItemCount)
            {
                var lastChild = _messageList.GetChildAt(_messageList.ChildCount - 1);
                var atBottom = lastChild == null || lastChild.Bottom <= (_messageList.Height - _messageList.PaddingBottom + 24);
                if (atBottom)
                {
                    _vm.MarkScrolledToBottomCommand.Execute(null);
                    return;
                }
            }
            _vm.IsAtBottom = false;
        }

        private void OnHistoryPrepending(object? sender, EventArgs e)
        {
            _isPrepending = true;
            _savedFirstPos = _messageList.FirstVisiblePosition;
            _savedTopOffset = _messageList.GetChildAt(0)?.Top ?? 0;
        }

        private void OnHistoryPrepended(object? sender, int addedCount)
        {
            _isPrepending = false;
            _lastPrependedCount = addedCount;
            _adapter.NotifyDataSetChanged();
            if (addedCount > 0 && _vm.Messages.Count > addedCount)
            {
                _messageList.SetSelectionFromTop(_savedFirstPos + addedCount, _savedTopOffset);
            }
        }

        private async System.Threading.Tasks.Task ShowForwardDialogAsync(ForwardSegment forwardSeg)
        {
            IList<UnifiedMessage> items = forwardSeg.InlineMessages != null && forwardSeg.InlineMessages.Count > 0
                ? forwardSeg.InlineMessages
                : await _vm.GetForwardDetailsAsync(forwardSeg.ForwardId);

            if (items == null || items.Count == 0)
            {
                new AlertDialog.Builder(this)!
                    .SetTitle(string.IsNullOrEmpty(forwardSeg.Title) ? "Forwarded Messages" : forwardSeg.Title)!
                    .SetMessage("No forwarded messages found.")!
                    .SetPositiveButton("Close", (_, __) => { })!
                    .Show();
                return;
            }

            var listView = new ListView(this)
            {
                Focusable = true,
                DividerHeight = 1
            };
            listView.SetDrawSelectorOnTop(true);
            listView.SetSelector(Resource.Drawable.dpad_list_selector);
            listView.Adapter = new MessageAdapter(this, _vm, items, _lowBandwidth);

            var dialog = new AlertDialog.Builder(this)!
                .SetTitle(string.IsNullOrEmpty(forwardSeg.Title) ? $"Forwarded ({items.Count})" : forwardSeg.Title)!
                .SetView(listView)!
                .SetPositiveButton("Close", (_, __) => { })!
                .Create()!;

            listView.ItemClick += (_, args) =>
            {
                if (args.Position >= 0 && args.Position < items.Count)
                {
                    var inner = items[args.Position];
                    ShowMessageActionsDialog(inner);
                }
            };

            dialog.Show();
        }

        private void OnScrollToBottomRequested(object? sender, EventArgs e)
        {
            ScrollToBottom();
        }

        private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            RunOnUiThread(() =>
            {
                _titleView.Text = _vm.Title;
                _olderBtn.Visibility = _vm.HasMoreHistory ? ViewStates.Visible : ViewStates.Gone;
                _replyBar.Visibility = _vm.HasReplyTarget ? ViewStates.Visible : ViewStates.Gone;
                _replyLabel.Text = _vm.ReplyTarget != null ? $"Reply to {_vm.ReplyTarget.SenderName}" : string.Empty;
            });
        }

        private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (_isPrepending) return;
            RunOnUiThread(() => _adapter.NotifyDataSetChanged());
        }

        private void ScrollToBottom()
        {
            if (_vm.Messages.Count > 0)
            {
                _messageList.SetSelection(_vm.Messages.Count - 1);
            }
        }

        protected override void OnDestroy()
        {
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.Messages.CollectionChanged -= OnMessagesChanged;
            _vm.HistoryPrepending -= OnHistoryPrepending;
            _vm.HistoryPrepended -= OnHistoryPrepended;
            _vm.ScrollToBottomRequested -= OnScrollToBottomRequested;
            _vm.Dispose();
            base.OnDestroy();
        }

        private int Dp(int dp) => (int)(dp * (Resources?.DisplayMetrics?.Density ?? 1f));

        private void ShowFacePickerDialog()
        {
            var dialog = new Dialog(this);
            dialog.SetTitle("表情 / Stickers");

            var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
            root.SetBackgroundColor(Color.White);
            root.SetPadding(Dp(6), Dp(6), Dp(6), Dp(6));

            var topBar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            var qqBtn = new Button(this) { Text = "QQ 表情", Focusable = true, LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) };
            var favBtn = new Button(this) { Text = "收藏表情", Focusable = true, LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) };
            var moreBtn = new Button(this) { Text = "More", Focusable = true, Visibility = ViewStates.Gone };
            foreach (var b in new[] { qqBtn, favBtn, moreBtn })
            {
                b.SetTextSize(ComplexUnitType.Dip, 12.5f);
                b.SetAllCaps(false);
                b.SetMinWidth(0);
                b.SetMinimumWidth(0);
                b.SetMinHeight(0);
                b.SetMinimumHeight(0);
                b.SetPadding(Dp(6), Dp(5), Dp(6), Dp(5));
                b.SetTextColor(Color.White);
                b.SetBackgroundResource(Resource.Drawable.dpad_tab_bg);
            }
            ((LinearLayout.LayoutParams)favBtn.LayoutParameters!).SetMargins(Dp(4), 0, 0, 0);
            topBar.AddView(qqBtn);
            topBar.AddView(favBtn);
            topBar.AddView(moreBtn);
            root.AddView(topBar);

            var statusTv = new TextView(this) { Visibility = ViewStates.Gone };
            statusTv.SetTextSize(ComplexUnitType.Dip, 12f);
            statusTv.SetTextColor(Color.ParseColor("#666677"));
            statusTv.SetPadding(Dp(4), Dp(4), Dp(4), Dp(4));
            root.AddView(statusTv);

            var grid = new GridView(this)
            {
                NumColumns = 5,
                StretchMode = StretchMode.StretchColumnWidth,
                Focusable = true,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(240))
            };
            grid.SetSelector(Resource.Drawable.dpad_list_selector);
            grid.SetDrawSelectorOnTop(true);
            root.AddView(grid);

            var showingFav = false;
            var qqAdapter = new QqFaceGridAdapter(this, QqFaceCatalog.SystemFaces, _lowBandwidth);
            var favAdapter = new StickerGridAdapter(this, _vm.CustomStickerUrls, _lowBandwidth);

            void BindMode(bool fav)
            {
                showingFav = fav;
                qqBtn.Selected = !fav;
                favBtn.Selected = fav;
                if (!fav)
                {
                    moreBtn.Visibility = ViewStates.Gone;
                    statusTv.Visibility = ViewStates.Gone;
                    grid.Adapter = qqAdapter;
                }
                else
                {
                    grid.Adapter = favAdapter;
                    moreBtn.Visibility = _vm.HasMoreStickers ? ViewStates.Visible : ViewStates.Gone;
                    statusTv.Text = _vm.CustomStickerUrls.Count > 0 ? _vm.StickerCountStatus : "Loading...";
                    statusTv.Visibility = ViewStates.Visible;
                }
            }

            qqBtn.Click += (_, __) => BindMode(false);
            favBtn.Click += async (_, __) =>
            {
                BindMode(true);
                if (_vm.CustomStickerUrls.Count == 0)
                {
                    await _vm.LoadStickersAsync();
                    RunOnUiThread(() =>
                    {
                        favAdapter.NotifyDataSetChanged();
                        moreBtn.Visibility = _vm.HasMoreStickers ? ViewStates.Visible : ViewStates.Gone;
                        statusTv.Text = _vm.CustomStickerUrls.Count > 0 ? _vm.StickerCountStatus : "No favorite stickers";
                    });
                }
            };
            moreBtn.Click += (_, __) =>
            {
                _vm.LoadMoreStickers();
                grid.Post(() =>
                {
                    favAdapter.NotifyDataSetChanged();
                    moreBtn.Visibility = _vm.HasMoreStickers ? ViewStates.Visible : ViewStates.Gone;
                    statusTv.Text = _vm.StickerCountStatus;
                });
            };

            grid.ItemClick += async (_, e) =>
            {
                dialog.Dismiss();
                if (!showingFav)
                {
                    if (e.Position >= 0 && e.Position < QqFaceCatalog.SystemFaces.Count)
                    {
                        await _vm.SendFaceAsync(QqFaceCatalog.SystemFaces[e.Position].Id);
                    }
                }
                else
                {
                    if (e.Position >= 0 && e.Position < _vm.CustomStickerUrls.Count)
                    {
                        await _vm.SendImageUrlAsync(_vm.CustomStickerUrls[e.Position], isSticker: true);
                    }
                }
            };

            BindMode(false);
            dialog.SetContentView(root);
            dialog.Show();
            grid.RequestFocus();
        }

        private sealed class QqFaceGridAdapter : BaseAdapter<QqFaceItem>
        {
            private readonly Context _ctx;
            private readonly IReadOnlyList<QqFaceItem> _items;
            private readonly bool _lowBandwidth;
            public QqFaceGridAdapter(Context ctx, IReadOnlyList<QqFaceItem> items, bool lowBandwidth) { _ctx = ctx; _items = items; _lowBandwidth = lowBandwidth; }
            public override QqFaceItem this[int position] => _items[position];
            public override int Count => _items.Count;
            public override long GetItemId(int position) => position;

            public override View GetView(int position, View? convertView, ViewGroup? parent)
            {
                var d = _ctx.Resources?.DisplayMetrics?.Density ?? 1f;
                var cell = convertView as LinearLayout ?? BuildCell(d);
                var img = (ImageView)cell.GetChildAt(0)!;
                var label = (TextView)cell.GetChildAt(1)!;
                var item = _items[position];
                label.Text = item.Name;
                if (!_lowBandwidth && !string.IsNullOrEmpty(item.ImageUrl))
                {
                    AndroidAppServices.Current.ImageLoader.LoadInto(img, item.ImageUrl, 72);
                }
                else
                {
                    img.Visibility = ViewStates.Gone;
                }
                return cell;
            }

            private LinearLayout BuildCell(float d)
            {
                var cell = new LinearLayout(_ctx)
                {
                    Orientation = Orientation.Vertical,
                    LayoutParameters = new AbsListView.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                };
                cell.SetGravity(GravityFlags.Center);
                cell.SetPadding((int)(3 * d), (int)(4 * d), (int)(3 * d), (int)(4 * d));
                var img = new ImageView(_ctx)
                {
                    LayoutParameters = new LinearLayout.LayoutParams((int)(32 * d), (int)(32 * d))
                };
                img.SetScaleType(ImageView.ScaleType.FitCenter);
                var tv = new TextView(_ctx) { Gravity = GravityFlags.Center };
                tv.SetTextSize(ComplexUnitType.Dip, 10f);
                tv.SetTextColor(Color.ParseColor("#444444"));
                tv.SetSingleLine(true);
                tv.Ellipsize = TextUtils.TruncateAt.End;
                cell.AddView(img);
                cell.AddView(tv);
                return cell;
            }
        }

        private sealed class StickerGridAdapter : BaseAdapter<string>
        {
            private readonly Context _ctx;
            private readonly IList<string> _urls;
            private readonly bool _lowBandwidth;
            public StickerGridAdapter(Context ctx, IList<string> urls, bool lowBandwidth) { _ctx = ctx; _urls = urls; _lowBandwidth = lowBandwidth; }
            public override string this[int position] => _urls[position];
            public override int Count => _urls.Count;
            public override long GetItemId(int position) => position;

            public override View GetView(int position, View? convertView, ViewGroup? parent)
            {
                var d = _ctx.Resources?.DisplayMetrics?.Density ?? 1f;
                var img = convertView as ImageView ?? new ImageView(_ctx)
                {
                    LayoutParameters = new AbsListView.LayoutParams(ViewGroup.LayoutParams.MatchParent, (int)(56 * d))
                };
                img.SetScaleType(ImageView.ScaleType.FitCenter);
                img.SetPadding((int)(3 * d), (int)(3 * d), (int)(3 * d), (int)(3 * d));
                var url = _urls[position];
                if (!_lowBandwidth && !string.IsNullOrEmpty(url))
                {
                    AndroidAppServices.Current.ImageLoader.LoadInto(img, url, 110);
                }
                else
                {
                    img.SetImageDrawable(null);
                }
                return img;
            }
        }

        private sealed class MessageAdapter : BaseAdapter<UnifiedMessage>
        {
            private readonly Context _ctx;
            private readonly ChatRoomViewModel _vm;
            private readonly IList<UnifiedMessage> _items;
            private readonly bool _lowBandwidth;

            public MessageAdapter(Context ctx, ChatRoomViewModel vm, IList<UnifiedMessage> items, bool lowBandwidth)
            {
                _ctx = ctx;
                _vm = vm;
                _items = items;
                _lowBandwidth = lowBandwidth;
            }

            public override UnifiedMessage this[int position] => _items[position];
            public override int Count => _items.Count;
            public override long GetItemId(int position) => position;

            public override View GetView(int position, View? convertView, ViewGroup? parent)
            {
                var holder = convertView?.Tag as Holder ?? CreateHolder();
                var msg = _items[position];

                holder.Container.SetBackgroundColor(Color.ParseColor(msg.IsFromSelf ? "#F3EEFA" : "#FFFFFF"));
                if (!_lowBandwidth && !string.IsNullOrEmpty(msg.SenderAvatarUrl))
                {
                    AndroidAppServices.Current.ImageLoader.LoadInto(holder.Avatar, msg.SenderAvatarUrl, 80);
                }
                else
                {
                    holder.Avatar.Tag = null;
                    holder.Avatar.SetImageDrawable(null);
                    holder.Avatar.Visibility = ViewStates.Gone;
                }

                var titlePrefix = !string.IsNullOrEmpty(msg.SenderTitle) ? $"[{msg.SenderTitle}] " : string.Empty;
                var senderLabel = msg.IsFromSelf && string.IsNullOrEmpty(msg.SenderName) ? "Me" : msg.SenderName;
                holder.Meta.Text = $"{titlePrefix}{senderLabel} · {msg.Timestamp.ToLocalTime():HH:mm}";
                holder.Meta.SetTextColor(Color.ParseColor(msg.IsFromSelf ? "#6B4FA2" : "#666677"));

                var preview = SegmentPreviewFormatter.FormatNonImagePreview(msg);
                foreach (var face in msg.Segments.OfType<FaceSegment>())
                {
                    if (!string.IsNullOrEmpty(face.FaceId))
                    {
                        preview = preview.Replace($"[Face:{face.FaceId}]", face.DisplayName);
                    }
                }
                holder.Body.Text = preview;
                holder.Body.Visibility = string.IsNullOrEmpty(preview) ? ViewStates.Gone : ViewStates.Visible;
                holder.Body.SetTextColor(Color.ParseColor("#222222"));
                holder.Body.SetLinkTextColor(Color.ParseColor("#1565C0"));

                var imgSeg = !_lowBandwidth ? msg.Segments.OfType<ImageSegment>().FirstOrDefault(s => !string.IsNullOrEmpty(s.Url) || !string.IsNullOrEmpty(s.ResourceId) || !string.IsNullOrEmpty(s.Base64Data)) : null;
                if (imgSeg != null)
                {
                    var token = $"{msg.MessageId}|{imgSeg.ResourceId ?? imgSeg.Url ?? imgSeg.FileName}";
                    var hasText = !string.IsNullOrEmpty(preview);
                    holder.PendingImageToken = token;
                    if (!hasText)
                    {
                        holder.Body.Text = "[圖片載入中...]";
                        holder.Body.Visibility = ViewStates.Visible;
                    }

                    if (!string.IsNullOrEmpty(imgSeg.Base64Data))
                    {
                        holder.Thumb.Tag = null;
                        holder.Thumb.Visibility = ViewStates.Gone;
                        AndroidAppServices.Current.ImageLoader.LoadBase64Into(holder.Thumb, imgSeg.Base64Data, 240);
                        if (!hasText) holder.Body.Visibility = ViewStates.Gone;
                    }
                    else if (!string.IsNullOrEmpty(imgSeg.Url))
                    {
                        // Synchronous cache hit avoids flicker on NotifyDataSetChanged!
                        LoadUrlWithRefreshFallback(holder, msg, imgSeg, token, imgSeg.Url!, hasText, allowRefresh: true);
                    }
                    else
                    {
                        holder.Thumb.Tag = null;
                        holder.Thumb.Visibility = ViewStates.Gone;
                        _ = BindImageAsync(holder, msg, imgSeg, token, hasText);
                    }
                }
                else
                {
                    holder.PendingImageToken = null;
                    holder.Thumb.Tag = null;
                    holder.Thumb.Visibility = ViewStates.Gone;
                }

                return holder.Container;
            }

            private void LoadUrlWithRefreshFallback(Holder holder, UnifiedMessage msg, ImageSegment imgSeg, string token, string? urlToLoad, bool hasText, bool allowRefresh)
            {
                if (!string.Equals(holder.PendingImageToken, token, StringComparison.Ordinal)) return;

                if (string.IsNullOrEmpty(urlToLoad))
                {
                    if (!allowRefresh)
                    {
                        holder.Thumb.Visibility = ViewStates.Gone;
                        if (!hasText)
                        {
                            holder.Body.Text = "[圖片載入失敗]";
                            holder.Body.Visibility = ViewStates.Visible;
                        }
                        return;
                    }
                    _ = System.Threading.Tasks.Task.Run(async () =>
                    {
                        var refreshed = await _vm.RefreshImageUrlAsync(msg, imgSeg).ConfigureAwait(false);
                        if (!string.Equals(holder.PendingImageToken, token, StringComparison.Ordinal)) return;
                        ((Activity)_ctx).RunOnUiThread(() => LoadUrlWithRefreshFallback(holder, msg, imgSeg, token, refreshed, hasText, false));
                    });
                    return;
                }

                AndroidAppServices.Current.ImageLoader.LoadInto(
                    holder.Thumb,
                    urlToLoad,
                    240,
                    onFailed: () =>
                    {
                        if (!string.Equals(holder.PendingImageToken, token, StringComparison.Ordinal)) return;
                        if (!allowRefresh)
                        {
                            holder.Thumb.Visibility = ViewStates.Gone;
                            if (!hasText)
                            {
                                holder.Body.Text = "[圖片載入失敗]";
                                holder.Body.Visibility = ViewStates.Visible;
                            }
                            return;
                        }
                        _ = System.Threading.Tasks.Task.Run(async () =>
                        {
                            var refreshed = await _vm.RefreshImageUrlAsync(msg, imgSeg).ConfigureAwait(false);
                            if (!string.Equals(holder.PendingImageToken, token, StringComparison.Ordinal) || string.IsNullOrEmpty(refreshed) || string.Equals(refreshed, urlToLoad, StringComparison.Ordinal))
                            {
                                ((Activity)_ctx).RunOnUiThread(() =>
                                {
                                    if (string.Equals(holder.PendingImageToken, token, StringComparison.Ordinal) && !hasText)
                                    {
                                        holder.Body.Text = "[圖片載入失敗]";
                                        holder.Body.Visibility = ViewStates.Visible;
                                    }
                                });
                                return;
                            }
                            ((Activity)_ctx).RunOnUiThread(() => LoadUrlWithRefreshFallback(holder, msg, imgSeg, token, refreshed, hasText, false));
                        });
                    },
                    onSuccess: () =>
                    {
                        if (string.Equals(holder.PendingImageToken, token, StringComparison.Ordinal) && !hasText)
                        {
                            holder.Body.Visibility = ViewStates.Gone;
                        }
                    });
            }

            private async System.Threading.Tasks.Task BindImageAsync(Holder holder, UnifiedMessage msg, ImageSegment imgSeg, string token, bool hasText)
            {
                var resolved = await _vm.ResolveImageUrlAsync(imgSeg).ConfigureAwait(false);
                if (!string.Equals(holder.PendingImageToken, token, StringComparison.Ordinal)) return;
                ((Activity)_ctx).RunOnUiThread(() => LoadUrlWithRefreshFallback(holder, msg, imgSeg, token, resolved, hasText, true));
            }

            private Holder CreateHolder()
            {
                var d = _ctx.Resources?.DisplayMetrics?.Density ?? 1f;
                var container = new LinearLayout(_ctx)
                {
                    Orientation = Orientation.Horizontal,
                    LayoutParameters = new AbsListView.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                };
                container.SetPadding((int)(8 * d), (int)(6 * d), (int)(8 * d), (int)(6 * d));

                var avatar = new ImageView(_ctx)
                {
                    LayoutParameters = new LinearLayout.LayoutParams((int)(30 * d), (int)(30 * d)),
                    Visibility = ViewStates.Gone
                };
                avatar.SetScaleType(ImageView.ScaleType.CenterCrop);
                ((LinearLayout.LayoutParams)avatar.LayoutParameters).SetMargins(0, (int)(2 * d), (int)(8 * d), 0);

                var contentCol = new LinearLayout(_ctx)
                {
                    Orientation = Orientation.Vertical,
                    LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
                };

                var meta = new TextView(_ctx);
                meta.SetTextSize(ComplexUnitType.Dip, 11.5f);
                var body = new TextView(_ctx)
                {
                    AutoLinkMask = global::Android.Text.Util.MatchOptions.WebUrls,
                    LinksClickable = true,
                    LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                };
                body.SetTextSize(ComplexUnitType.Dip, 15f);
                var thumb = new ImageView(_ctx) { Visibility = ViewStates.Gone };
                thumb.SetAdjustViewBounds(true);
                thumb.SetMaxHeight((int)(220 * d));

                contentCol.AddView(meta);
                contentCol.AddView(body);
                contentCol.AddView(thumb);
                container.AddView(avatar);
                container.AddView(contentCol);

                var h = new Holder(container, avatar, meta, body, thumb);
                container.Tag = h;
                return h;
            }

            private sealed class Holder : Java.Lang.Object
            {
                public Holder(LinearLayout container, ImageView avatar, TextView meta, TextView body, ImageView thumb)
                {
                    Container = container;
                    Avatar = avatar;
                    Meta = meta;
                    Body = body;
                    Thumb = thumb;
                }

                public LinearLayout Container { get; }
                public ImageView Avatar { get; }
                public TextView Meta { get; }
                public TextView Body { get; }
                public ImageView Thumb { get; }
                public string? PendingImageToken { get; set; }
            }
        }
    }
}
