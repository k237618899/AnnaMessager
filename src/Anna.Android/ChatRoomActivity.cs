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
        private const int AttachButtonId = 1005;
        private const int InputBoxId = 1002;
        private const int SendButtonId = 1003;
        private const int RequestPermRecordAudio = 2001;
        private const int RequestPermCamera = 2002;
        private const int RequestPickImage = 2003;
        private const int RequestCapturePhoto = 2004;
        private const int MaxVoiceDurationSeconds = 60;
        private const string StatePendingCameraPath = "pending_camera_path";

        private ChatRoomViewModel _vm = null!;
        private TextView _titleView = null!;
        private Button _olderBtn = null!;
        private ListView _messageList = null!;
        private LinearLayout _replyBar = null!;
        private TextView _replyLabel = null!;
        private Button _faceButton = null!;
        private Button _attachButton = null!;
        private EditText _inputBox = null!;
        private Button _sendButton = null!;
        private MessageAdapter _adapter = null!;
        private bool _lowBandwidth;
        private bool _enterToSend = true;
        private bool _isPrepending;
        private int _savedFirstPos;
        private int _savedTopOffset;
        private int _lastPrependedCount;
        private string? _pendingCameraFilePath;
        private global::Android.Media.MediaRecorder? _voiceRecorder;
        private string? _voiceFilePath;
        private AlertDialog? _voiceDialog;
        private AlertDialog? _loadingDialog;
        private AlertDialog? _imageConfirmDialog;
        private Handler? _voiceHandler;
        private Java.Lang.Runnable? _voiceTickRunnable;
        private long _voiceStartElapsedMs;
        private bool _voiceIsRecording;
        private bool _voiceIsStopped;
        private bool _voiceStopFailed;
        private int _voiceElapsedSec;
        private bool _voiceSending;

        protected override async void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            AndroidAppServices.Initialize(this);

            if (savedInstanceState != null)
            {
                _pendingCameraFilePath = savedInstanceState.GetString(StatePendingCameraPath);
            }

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
            _inputBox.Post(() =>
            {
                if (!IsFinishing && !IsDestroyed)
                {
                    _inputBox.RequestFocus();
                }
            });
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
                if (!_olderBtn.Enabled || _vm.IsLoadingHistory) return;
                _lastPrependedCount = 0;
                try
                {
                    await _vm.LoadOlderHistoryAsync();
                    _messageList.Post(() =>
                    {
                        if (IsFinishing || IsDestroyed) return;
                        var added = _lastPrependedCount;
                        if (added > 0)
                        {
                            Toast.MakeText(this, $"Loaded {added} older", ToastLength.Short)?.Show();
                            _messageList.RequestFocus();
                            if (_savedFirstPos == 0)
                            {
                                var focusPos = Math.Max(0, added - 1);
                                _messageList.SetSelection(focusPos);
                            }
                        }
                        else if (_vm.IsHistoryRetryable)
                        {
                            Toast.MakeText(this, _vm.HistoryStatusText ?? "Couldn't load older messages. Tap Retry.", ToastLength.Short)?.Show();
                        }
                        else
                        {
                            Toast.MakeText(this, "No older messages", ToastLength.Short)?.Show();
                        }
                    });
                }
                finally
                {
                    _messageList.Post(() => ApplyHistoryButtonState());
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
                NextFocusRightId = AttachButtonId,
                NextFocusUpId = MessageListId
            };
            _faceButton.SetTextSize(ComplexUnitType.Dip, 14f);
            _faceButton.SetAllCaps(false);
            _faceButton.SetMinWidth(0);
            _faceButton.SetMinimumWidth(0);
            _faceButton.SetMinHeight(0);
            _faceButton.SetMinimumHeight(0);
            _faceButton.SetPadding(Dp(7), Dp(5), Dp(7), Dp(5));
            _faceButton.SetTextColor(Color.White);
            _faceButton.SetBackgroundResource(Resource.Drawable.dpad_button_bg);
            var faceLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
            faceLp.SetMargins(0, 0, Dp(4), 0);
            _faceButton.LayoutParameters = faceLp;
            _faceButton.Click += (_, __) => ShowFacePickerDialog();

            _attachButton = new Button(this)
            {
                Id = AttachButtonId,
                Text = "+",
                Focusable = true,
                NextFocusLeftId = FaceButtonId,
                NextFocusRightId = InputBoxId,
                NextFocusUpId = MessageListId
            };
            _attachButton.SetTextSize(ComplexUnitType.Dip, 14.5f);
            _attachButton.SetAllCaps(false);
            _attachButton.SetMinWidth(0);
            _attachButton.SetMinimumWidth(0);
            _attachButton.SetMinHeight(0);
            _attachButton.SetMinimumHeight(0);
            _attachButton.SetPadding(Dp(7), Dp(5), Dp(7), Dp(5));
            _attachButton.SetTextColor(Color.White);
            _attachButton.SetBackgroundResource(Resource.Drawable.dpad_button_bg);
            var attachLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
            attachLp.SetMargins(0, 0, Dp(4), 0);
            _attachButton.LayoutParameters = attachLp;
            _attachButton.Click += (_, __) => ShowAttachmentMenuDialog();

            _inputBox = new EditText(this)
            {
                Id = InputBoxId,
                Hint = "Message...",
                Focusable = true,
                FocusableInTouchMode = true,
                NextFocusUpId = MessageListId,
                NextFocusLeftId = AttachButtonId,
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
            inputBar.AddView(_attachButton);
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

        private void ShowMessageActionsDialog(UnifiedMessage msg, bool isInsideForward = false)
        {
            var actions = new List<(string Label, Func<System.Threading.Tasks.Task> Run)>();

            var images = msg.Segments.OfType<ImageSegment>().ToList();
            for (int i = 0; i < images.Count; i++)
            {
                var img = images[i];
                var label = images.Count == 1 ? "View Image" : $"View Image {i + 1}";
                actions.Add((label, async () =>
                {
                    var url = await _vm.ResolveImageUrlAsync(img);
                    if (string.IsNullOrEmpty(url) && !isInsideForward)
                    {
                        url = await _vm.RefreshImageUrlAsync(msg, img);
                    }
                    if (!string.IsNullOrEmpty(url))
                    {
                        var intent = new Intent(this, typeof(ImageViewerActivity));
                        intent.PutExtra("image_url", url);
                        StartActivity(intent);
                    }
                    else
                    {
                        Toast.MakeText(this, "Image URL unavailable.", ToastLength.Short)?.Show();
                    }
                }));
            }

            var forwards = msg.Segments.OfType<ForwardSegment>()
                .Where(f => !string.IsNullOrEmpty(f.ForwardId) || (f.InlineMessages != null && f.InlineMessages.Count > 0))
                .ToList();
            for (int i = 0; i < forwards.Count; i++)
            {
                var fwd = forwards[i];
                var label = forwards.Count == 1
                    ? (!string.IsNullOrWhiteSpace(fwd.Title) ? $"View Forwarded ({fwd.Title})" : "View Forwarded")
                    : $"View Forwarded {i + 1}";
                actions.Add((label, () => ShowForwardDialogAsync(fwd)));
            }

            var audios = msg.Segments.OfType<AudioSegment>().ToList();
            for (int i = 0; i < audios.Count; i++)
            {
                var aud = audios[i];
                var label = audios.Count == 1 ? "Play Audio" : $"Play Audio {i + 1}";
                actions.Add((label, async () =>
                {
                    var url = await _vm.ResolveAudioUrlAsync(isInsideForward ? null : msg, aud);
                    OpenExternalMediaIntent(url, "audio/*", "No audio player available.");
                }));
            }

            var videos = msg.Segments.OfType<VideoSegment>().ToList();
            for (int i = 0; i < videos.Count; i++)
            {
                var vid = videos[i];
                var label = videos.Count == 1 ? "Play Video" : $"Play Video {i + 1}";
                actions.Add((label, async () =>
                {
                    var url = await _vm.ResolveMediaSegmentUrlAsync(vid.Url, vid.ResourceId);
                    if (string.IsNullOrEmpty(url) && !isInsideForward)
                    {
                        url = await _vm.RefreshVideoUrlAsync(msg, vid);
                    }
                    OpenExternalMediaIntent(url, "video/*", "No video player available.");
                }));
            }

            var textUrls = new List<string>();
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var txtSeg in msg.Segments.OfType<TextSegment>())
            {
                if (string.IsNullOrWhiteSpace(txtSeg.Text)) continue;
                foreach (var run in LinkTextParser.Parse(txtSeg.Text))
                {
                    if (run.IsLink && run.Uri != null && seenUrls.Add(run.Uri.AbsoluteUri))
                    {
                        textUrls.Add(run.Uri.AbsoluteUri);
                    }
                }
            }
            for (int i = 0; i < textUrls.Count; i++)
            {
                var targetUrl = textUrls[i];
                var shortUrl = targetUrl.Length > 42 ? targetUrl.Substring(0, 42) + "..." : targetUrl;
                var label = textUrls.Count == 1 ? $"Open Link: {shortUrl}" : $"Open Link {i + 1}: {shortUrl}";
                actions.Add((label, () =>
                {
                    try
                    {
                        var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(targetUrl));
                        StartActivity(intent);
                    }
                    catch
                    {
                        Toast.MakeText(this, "No browser available for this link.", ToastLength.Short)?.Show();
                    }
                    return System.Threading.Tasks.Task.CompletedTask;
                }));
            }

            var files = msg.Segments.OfType<FileSegment>().ToList();
            for (int i = 0; i < files.Count; i++)
            {
                var fileSeg = files[i];
                var label = string.IsNullOrWhiteSpace(fileSeg.FileName)
                    ? (files.Count == 1 ? "Open File" : $"Open File {i + 1}")
                    : $"Open File: {fileSeg.FileName}";
                actions.Add((label, async () =>
                {
                    var url = await _vm.ResolveFileUrlAsync(fileSeg);
                    var nameLower = (fileSeg.FileName ?? string.Empty).ToLowerInvariant();
                    if (!string.IsNullOrEmpty(url) &&
                        (nameLower.EndsWith(".jpg") || nameLower.EndsWith(".jpeg") || nameLower.EndsWith(".png") || nameLower.EndsWith(".gif") || nameLower.EndsWith(".bmp") || nameLower.EndsWith(".webp")))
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
                }));
            }

            if (!isInsideForward)
            {
                var replySeg = msg.Segments.OfType<ReplySegment>().FirstOrDefault();
                if (replySeg != null && !string.IsNullOrEmpty(replySeg.TargetMessageId))
                {
                    actions.Add(("Jump to Quoted", async () =>
                    {
                        var target = await _vm.LocateOrLoadMessageAsync(replySeg.TargetMessageId);
                        if (target != null)
                        {
                            var idx = _vm.Messages.IndexOf(target);
                            if (idx >= 0) _messageList.SetSelection(idx);
                        }
                    }));
                }

                actions.Add(("Reply", () =>
                {
                    _vm.ReplyTarget = msg;
                    _inputBox.RequestFocus();
                    return System.Threading.Tasks.Task.CompletedTask;
                }));
            }

            actions.Add(("Copy Text", () =>
            {
                var cm = GetSystemService(ClipboardService) as global::Android.Content.ClipboardManager;
                if (cm != null)
                {
                    cm.PrimaryClip = ClipData.NewPlainText("msg", msg.GetPreviewText());
                    Toast.MakeText(this, "Copied", ToastLength.Short)?.Show();
                }
                return System.Threading.Tasks.Task.CompletedTask;
            }));

            if (!isInsideForward && msg.IsFromSelf)
            {
                actions.Add(("Recall", () => _vm.RecallCommand.ExecuteAsync(msg)));
            }

            var labels = actions.Select(a => a.Label).ToArray();
            new AlertDialog.Builder(this)!
                .SetTitle(msg.SenderName)!
                .SetItems(labels, async (_, args) =>
                {
                    if (args.Which >= 0 && args.Which < actions.Count)
                    {
                        await actions[args.Which].Run();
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
            IList<UnifiedMessage> items = await _vm.GetForwardDetailsAsync(forwardSeg);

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
            var innerAdapter = new MessageAdapter(this, _vm, items, _lowBandwidth, isInsideForward: true);
            listView.Adapter = innerAdapter;

            var dialog = new AlertDialog.Builder(this)!
                .SetTitle(string.IsNullOrEmpty(forwardSeg.Title) ? $"Forwarded ({items.Count})" : forwardSeg.Title)!
                .SetView(listView)!
                .SetPositiveButton("Close", (_, __) => { })!
                .Create()!;

            void OnInnerPropChanged(object? s, System.ComponentModel.PropertyChangedEventArgs ev)
            {
                RunOnUiThread(() => innerAdapter.NotifyDataSetChanged());
            }
            foreach (var innerMsg in items)
            {
                if (innerMsg != null) innerMsg.PropertyChanged += OnInnerPropChanged;
            }
            dialog.DismissEvent += (_, __) =>
            {
                foreach (var innerMsg in items)
                {
                    if (innerMsg != null) innerMsg.PropertyChanged -= OnInnerPropChanged;
                }
            };

            listView.ItemClick += (_, args) =>
            {
                if (args.Position >= 0 && args.Position < items.Count)
                {
                    var inner = items[args.Position];
                    ShowMessageActionsDialog(inner, isInsideForward: true);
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
                ApplyHistoryButtonState();
                _replyBar.Visibility = _vm.HasReplyTarget ? ViewStates.Visible : ViewStates.Gone;
                _replyLabel.Text = _vm.ReplyTarget != null ? $"Reply to {_vm.ReplyTarget.SenderName}" : string.Empty;
            });
        }

        private void ApplyHistoryButtonState()
        {
            _olderBtn.Visibility = _vm.HasOlderHistory ? ViewStates.Visible : ViewStates.Gone;
            _olderBtn.Text = _vm.LoadOlderLabel;
            _olderBtn.Enabled = !_vm.IsLoadingHistory && _vm.LoadOlderCommand.CanExecute(null);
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

        protected override void OnSaveInstanceState(Bundle outState)
        {
            base.OnSaveInstanceState(outState);
            if (!string.IsNullOrEmpty(_pendingCameraFilePath))
            {
                outState.PutString(StatePendingCameraPath, _pendingCameraFilePath);
            }
        }

        protected override void OnPause()
        {
            CancelAndCleanupVoiceRecording();
            base.OnPause();
        }

        protected override void OnDestroy()
        {
            CancelAndCleanupVoiceRecording();
            DismissDialogSafely(ref _loadingDialog);
            DismissDialogSafely(ref _imageConfirmDialog);
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.Messages.CollectionChanged -= OnMessagesChanged;
            _vm.HistoryPrepending -= OnHistoryPrepending;
            _vm.HistoryPrepended -= OnHistoryPrepended;
            _vm.ScrollToBottomRequested -= OnScrollToBottomRequested;
            _vm.Dispose();
            base.OnDestroy();
        }

        private int Dp(int dp) => (int)(dp * (Resources?.DisplayMetrics?.Density ?? 1f));

        private void ShowAttachmentMenuDialog()
        {
            var items = new[]
            {
                "錄製語音",
                "選擇圖片",
                "拍照發送"
            };
            new AlertDialog.Builder(this)!
                .SetTitle("附加內容")!
                .SetItems(items, (_, args) =>
                {
                    switch (args.Which)
                    {
                        case 0:
                            EnsureRecordAudioAndOpenRecorder();
                            break;
                        case 1:
                            LaunchImagePicker();
                            break;
                        case 2:
                            EnsureCameraAndLaunchCapture();
                            break;
                    }
                })!
                .Show();
        }

        private void EnsureRecordAudioAndOpenRecorder()
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(23) &&
                CheckSelfPermission(global::Android.Manifest.Permission.RecordAudio) != Permission.Granted)
            {
                RequestPermissions(new[] { global::Android.Manifest.Permission.RecordAudio }, RequestPermRecordAudio);
                return;
            }
            ShowVoiceRecorderDialog();
        }

        private void EnsureCameraAndLaunchCapture()
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(23) &&
                CheckSelfPermission(global::Android.Manifest.Permission.Camera) != Permission.Granted)
            {
                RequestPermissions(new[] { global::Android.Manifest.Permission.Camera }, RequestPermCamera);
                return;
            }
            LaunchCameraCapture();
        }

        public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(23))
            {
                base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
            }
            var granted = grantResults != null && grantResults.Length > 0 && grantResults[0] == Permission.Granted;

            if (requestCode == RequestPermRecordAudio)
            {
                if (granted)
                {
                    ShowVoiceRecorderDialog();
                }
                else
                {
                    Toast.MakeText(this, "需要麥克風權限才能錄製語音", ToastLength.Short)?.Show();
                }
            }
            else if (requestCode == RequestPermCamera)
            {
                if (granted)
                {
                    LaunchCameraCapture();
                }
                else
                {
                    Toast.MakeText(this, "需要相機權限才能拍照發送", ToastLength.Short)?.Show();
                }
            }
        }

        private void LaunchImagePicker()
        {
            try
            {
                var intent = new Intent(Intent.ActionGetContent);
                intent.SetType("image/*");
                intent.AddCategory(Intent.CategoryOpenable);
                StartActivityForResult(intent, RequestPickImage);
            }
            catch (ActivityNotFoundException)
            {
                Toast.MakeText(this, "找不到圖片選擇器", ToastLength.Short)?.Show();
            }
            catch (Exception ex)
            {
                Toast.MakeText(this, $"無法開啟圖片選擇器: {ex.Message}", ToastLength.Short)?.Show();
            }
        }

        private void LaunchCameraCapture()
        {
            DeleteFileQuietly(_pendingCameraFilePath);
            _pendingCameraFilePath = null;

            string? photoPath = null;
            try
            {
                var photoFile = CameraFileProvider.CreateTempPhotoFile(this);
                photoPath = photoFile.AbsolutePath;
                var photoUri = CameraFileProvider.GetUriForFile(this, photoFile);

                var intent = new Intent(global::Android.Provider.MediaStore.ActionImageCapture);
                intent.PutExtra(global::Android.Provider.MediaStore.ExtraOutput, photoUri);
                intent.AddFlags(ActivityFlags.GrantWriteUriPermission | ActivityFlags.GrantReadUriPermission);
                intent.ClipData = ClipData.NewRawUri("camera_photo", photoUri);

                _pendingCameraFilePath = photoPath;
                StartActivityForResult(intent, RequestCapturePhoto);
            }
            catch (ActivityNotFoundException)
            {
                DeleteFileQuietly(photoPath);
                _pendingCameraFilePath = null;
                Toast.MakeText(this, "找不到相機應用程式", ToastLength.Short)?.Show();
            }
            catch (Exception ex)
            {
                DeleteFileQuietly(photoPath);
                _pendingCameraFilePath = null;
                Toast.MakeText(this, $"無法啟動相機: {ex.Message}", ToastLength.Short)?.Show();
            }
        }

        protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
        {
            base.OnActivityResult(requestCode, resultCode, data);

            if (requestCode == RequestPickImage)
            {
                if (resultCode == Result.Ok && data?.Data != null)
                {
                    ProcessAndConfirmImage(data.Data, tempFilePath: null);
                }
                return;
            }

            if (requestCode == RequestCapturePhoto)
            {
                var path = _pendingCameraFilePath;
                _pendingCameraFilePath = null;

                if (resultCode == Result.Ok && !string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
                {
                    var len = new System.IO.FileInfo(path).Length;
                    if (len > 0)
                    {
                        ProcessAndConfirmImage(uri: null, tempFilePath: path);
                        return;
                    }
                }
                DeleteFileQuietly(path);
            }
        }

        private void ShowVoiceRecorderDialog()
        {
            if (IsFinishing || IsDestroyed) return;
            if (_voiceSending)
            {
                Toast.MakeText(this, "語音發送中，請稍候", ToastLength.Short)?.Show();
                return;
            }

            CancelAndCleanupVoiceRecording();

            var cacheDir = CacheDir;
            if (cacheDir == null)
            {
                Toast.MakeText(this, "無法存取快取目錄", ToastLength.Short)?.Show();
                return;
            }

            var filePath = System.IO.Path.Combine(cacheDir.AbsolutePath, $"voice_{Guid.NewGuid():N}.m4a");
            global::Android.Media.MediaRecorder? recorder = null;
            try
            {
                recorder = OperatingSystem.IsAndroidVersionAtLeast(31)
                    ? new global::Android.Media.MediaRecorder(this)
                    : new global::Android.Media.MediaRecorder();
                recorder.SetAudioSource(global::Android.Media.AudioSource.Mic);
                recorder.SetOutputFormat(global::Android.Media.OutputFormat.Mpeg4);
                recorder.SetAudioEncoder(global::Android.Media.AudioEncoder.Aac);
                recorder.SetAudioSamplingRate(16000);
                recorder.SetAudioChannels(1);
                recorder.SetAudioEncodingBitRate(24000);
                recorder.SetMaxDuration((MaxVoiceDurationSeconds + 1) * 1000);
                recorder.SetOutputFile(filePath);
                recorder.Prepare();
                recorder.Start();
            }
            catch (Exception ex)
            {
                if (recorder != null)
                {
                    try { recorder.Release(); } catch { }
                    try { recorder.Dispose(); } catch { }
                }
                DeleteFileQuietly(filePath);
                Toast.MakeText(this, $"無法啟動錄音: {ex.Message}", ToastLength.Short)?.Show();
                return;
            }

            _voiceRecorder = recorder;
            _voiceFilePath = filePath;
            _voiceStartElapsedMs = SystemClock.ElapsedRealtime();
            _voiceIsRecording = true;
            _voiceIsStopped = false;
            _voiceStopFailed = false;
            _voiceElapsedSec = 0;

            var body = new LinearLayout(this) { Orientation = Orientation.Vertical };
            body.SetGravity(GravityFlags.CenterHorizontal);
            body.SetPadding(Dp(16), Dp(12), Dp(16), Dp(8));

            var statusTv = new TextView(this)
            {
                Text = "錄音中...",
                Gravity = GravityFlags.Center
            };
            statusTv.SetTextSize(ComplexUnitType.Dip, 13.5f);
            statusTv.SetTextColor(Color.ParseColor("#444455"));

            var timerTv = new TextView(this)
            {
                Text = "00:00 / 01:00",
                Gravity = GravityFlags.Center
            };
            timerTv.SetTextSize(ComplexUnitType.Dip, 22f);
            timerTv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            timerTv.SetTextColor(Color.ParseColor("#765CA8"));
            timerTv.SetPadding(0, Dp(6), 0, Dp(4));

            body.AddView(statusTv);
            body.AddView(timerTv);

            var confirmedSend = false;
            var dialog = new AlertDialog.Builder(this)!
                .SetTitle("錄製語音")!
                .SetView(body)!
                .SetCancelable(true)!
                .SetPositiveButton("停止並發送", (_, __) =>
                {
                    confirmedSend = true;
                    var stoppedOk = StopVoiceRecorderSafely();
                    var sendPath = _voiceFilePath;
                    var elapsed = _voiceElapsedSec > 0
                        ? _voiceElapsedSec
                        : (int)Math.Max(0, (SystemClock.ElapsedRealtime() - _voiceStartElapsedMs) / 1000L);
                    if (elapsed > MaxVoiceDurationSeconds) elapsed = MaxVoiceDurationSeconds;
                    _voiceFilePath = null;
                    _voiceDialog = null;

                    if (!stoppedOk)
                    {
                        DeleteFileQuietly(sendPath);
                        if (!IsFinishing && !IsDestroyed)
                        {
                            Toast.MakeText(this, "錄音時間過短或錄音失敗，已取消", ToastLength.Short)?.Show();
                        }
                        return;
                    }

                    if (!string.IsNullOrEmpty(sendPath))
                    {
                        _ = SendVoiceFileAsync(sendPath, elapsed);
                    }
                })!
                .SetNegativeButton("取消", (_, __) =>
                {
                    CancelAndCleanupVoiceRecording();
                })!
                .Create()!;

            dialog.CancelEvent += (_, __) =>
            {
                if (!confirmedSend)
                {
                    CancelAndCleanupVoiceRecording();
                }
            };
            dialog.DismissEvent += (_, __) =>
            {
                StopVoiceTimer();
                if (!confirmedSend)
                {
                    _ = StopVoiceRecorderSafely();
                    DeleteFileQuietly(_voiceFilePath);
                    _voiceFilePath = null;
                }
                if (ReferenceEquals(_voiceDialog, dialog))
                {
                    _voiceDialog = null;
                }
            };

            _voiceDialog = dialog;
            try
            {
                dialog.Show();
            }
            catch
            {
                CancelAndCleanupVoiceRecording();
                return;
            }

            _voiceHandler = new Handler(Looper.MainLooper!);
            _voiceTickRunnable = new Java.Lang.Runnable(() =>
            {
                if (_voiceIsStopped || _voiceDialog == null) return;

                var elapsed = (int)Math.Max(0, (SystemClock.ElapsedRealtime() - _voiceStartElapsedMs) / 1000L);
                if (elapsed >= MaxVoiceDurationSeconds)
                {
                    elapsed = MaxVoiceDurationSeconds;
                    _voiceElapsedSec = elapsed;
                    timerTv.Text = "01:00 / 01:00";
                    statusTv.Text = "已達 01:00 上限，請發送或取消";
                    _ = StopVoiceRecorderSafely();
                    return;
                }

                _voiceElapsedSec = elapsed;
                timerTv.Text = $"{elapsed / 60:00}:{elapsed % 60:00} / 01:00";
                _voiceHandler?.PostDelayed(_voiceTickRunnable!, 250);
            });
            _voiceHandler.PostDelayed(_voiceTickRunnable, 250);
        }

        private async System.Threading.Tasks.Task SendVoiceFileAsync(string filePath, int durationSec)
        {
            _voiceSending = true;
            try
            {
                var base64 = await System.Threading.Tasks.Task.Run(() =>
                {
                    if (!System.IO.File.Exists(filePath)) return string.Empty;
                    var bytes = System.IO.File.ReadAllBytes(filePath);
                    if (bytes.Length == 0 || (durationSec < 1 && bytes.Length < 512)) return string.Empty;
                    return Convert.ToBase64String(bytes);
                });

                if (string.IsNullOrEmpty(base64))
                {
                    if (!IsFinishing && !IsDestroyed)
                    {
                        Toast.MakeText(this, "錄音時間過短，已取消發送", ToastLength.Short)?.Show();
                    }
                    return;
                }

                var sendDuration = durationSec >= 1 ? durationSec : 1;
                if (!IsFinishing && !IsDestroyed)
                {
                    Toast.MakeText(this, "正在發送語音...", ToastLength.Short)?.Show();
                }
                await _vm.SendVoiceAsync(base64, sendDuration);
                if (!IsFinishing && !IsDestroyed)
                {
                    RunOnUiThread(() =>
                    {
                        if (!IsFinishing && !IsDestroyed) ScrollToBottom();
                    });
                }
            }
            catch (Exception ex)
            {
                if (!IsFinishing && !IsDestroyed)
                {
                    Toast.MakeText(this, $"語音發送失敗: {ex.Message}", ToastLength.Short)?.Show();
                }
            }
            finally
            {
                DeleteFileQuietly(filePath);
                _voiceSending = false;
            }
        }

        private void StopVoiceTimer()
        {
            if (_voiceHandler != null && _voiceTickRunnable != null)
            {
                _voiceHandler.RemoveCallbacks(_voiceTickRunnable);
            }
            _voiceTickRunnable?.Dispose();
            _voiceTickRunnable = null;
            _voiceHandler?.Dispose();
            _voiceHandler = null;
        }

        private bool StopVoiceRecorderSafely()
        {
            StopVoiceTimer();
            var rec = _voiceRecorder;
            _voiceRecorder = null;
            var wasRecording = _voiceIsRecording;
            _voiceIsRecording = false;
            _voiceIsStopped = true;

            if (rec == null) return !_voiceStopFailed;

            var ok = true;
            if (wasRecording)
            {
                try { rec.Stop(); }
                catch (Java.Lang.IllegalStateException) { ok = false; }
                catch (Java.Lang.RuntimeException) { ok = false; }
                catch (Exception) { ok = false; }
            }
            if (!ok)
            {
                _voiceStopFailed = true;
            }
            try { rec.Release(); } catch (Exception) { }
            try { rec.Dispose(); } catch (Exception) { }
            return ok;
        }

        private void CancelAndCleanupVoiceRecording()
        {
            _ = StopVoiceRecorderSafely();
            var path = _voiceFilePath;
            _voiceFilePath = null;
            DeleteFileQuietly(path);

            DismissDialogSafely(ref _voiceDialog);
        }

        private static void DismissDialogSafely(ref AlertDialog? dialog)
        {
            var dlg = dialog;
            dialog = null;
            if (dlg == null) return;
            try
            {
                if (dlg.IsShowing) dlg.Dismiss();
            }
            catch { }
        }

        private void ProcessAndConfirmImage(global::Android.Net.Uri? uri, string? tempFilePath)
        {
            if (IsFinishing || IsDestroyed)
            {
                DeleteFileQuietly(tempFilePath);
                return;
            }

            DismissDialogSafely(ref _loadingDialog);
            var loadingMsg = new TextView(this) { Text = "處理圖片中..." };
            loadingMsg.SetPadding(Dp(16), Dp(12), Dp(16), Dp(12));
            loadingMsg.SetTextSize(ComplexUnitType.Dip, 14f);
            var loadingDialog = new AlertDialog.Builder(this)!
                .SetView(loadingMsg)!
                .SetCancelable(false)!
                .Create()!;
            _loadingDialog = loadingDialog;
            try
            {
                loadingDialog.Show();
            }
            catch
            {
                if (ReferenceEquals(_loadingDialog, loadingDialog)) _loadingDialog = null;
                DeleteFileQuietly(tempFilePath);
                return;
            }

            _ = System.Threading.Tasks.Task.Run(() =>
            {
                byte[]? jpegBytes = null;
                Bitmap? previewBmp = null;
                try
                {
                    jpegBytes = uri != null
                        ? ImageSendHelper.CompressImage(this, uri, _lowBandwidth)
                        : (!string.IsNullOrEmpty(tempFilePath)
                            ? ImageSendHelper.CompressImage(tempFilePath, _lowBandwidth)
                            : null);
                }
                catch
                {
                    jpegBytes = null;
                }

                if (jpegBytes != null && jpegBytes.Length > 0)
                {
                    try
                    {
                        previewBmp = ImageSendHelper.DecodePreviewBitmap(jpegBytes, 480);
                    }
                    catch
                    {
                        if (previewBmp != null && !previewBmp.IsRecycled) previewBmp.Recycle();
                        previewBmp = null;
                    }
                }

                RunOnUiThread(() =>
                {
                    if (ReferenceEquals(_loadingDialog, loadingDialog))
                    {
                        DismissDialogSafely(ref _loadingDialog);
                    }
                    else
                    {
                        try { if (loadingDialog.IsShowing) loadingDialog.Dismiss(); } catch { }
                    }

                    if (IsFinishing || IsDestroyed)
                    {
                        if (previewBmp != null && !previewBmp.IsRecycled) previewBmp.Recycle();
                        DeleteFileQuietly(tempFilePath);
                        return;
                    }

                    if (jpegBytes == null || jpegBytes.Length == 0)
                    {
                        if (previewBmp != null && !previewBmp.IsRecycled) previewBmp.Recycle();
                        DeleteFileQuietly(tempFilePath);
                        Toast.MakeText(this, "無法讀取或處理圖片", ToastLength.Short)?.Show();
                        return;
                    }

                    ShowImageConfirmDialog(jpegBytes, previewBmp, tempFilePath);
                });
            });
        }

        private void ShowImageConfirmDialog(byte[] jpegBytes, Bitmap? previewBmp, string? tempFilePath)
        {
            if (IsFinishing || IsDestroyed)
            {
                if (previewBmp != null && !previewBmp.IsRecycled) previewBmp.Recycle();
                DeleteFileQuietly(tempFilePath);
                return;
            }

            DismissDialogSafely(ref _imageConfirmDialog);

            var container = new LinearLayout(this) { Orientation = Orientation.Vertical };
            container.SetGravity(GravityFlags.CenterHorizontal);
            container.SetPadding(Dp(12), Dp(10), Dp(12), Dp(6));

            var previewImg = new ImageView(this)
            {
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            };
            previewImg.SetAdjustViewBounds(true);
            previewImg.SetMaxHeight(Dp(200));
            previewImg.SetScaleType(ImageView.ScaleType.FitCenter);
            if (previewBmp != null && !previewBmp.IsRecycled)
            {
                previewImg.SetImageBitmap(previewBmp);
            }
            else
            {
                previewImg.Visibility = ViewStates.Gone;
            }

            var sizeTv = new TextView(this)
            {
                Text = $"大小: {FormatByteSize(jpegBytes.Length)}",
                Gravity = GravityFlags.Center
            };
            sizeTv.SetTextSize(ComplexUnitType.Dip, 12.5f);
            sizeTv.SetTextColor(Color.ParseColor("#555566"));
            sizeTv.SetPadding(0, Dp(6), 0, 0);

            container.AddView(previewImg);
            container.AddView(sizeTv);

            var dialog = new AlertDialog.Builder(this)!
                .SetTitle("發送圖片")!
                .SetView(container)!
                .SetPositiveButton("發送", async (_, __) =>
                {
                    try
                    {
                        if (!IsFinishing && !IsDestroyed)
                        {
                            Toast.MakeText(this, "正在發送圖片...", ToastLength.Short)?.Show();
                        }
                        var base64 = await System.Threading.Tasks.Task.Run(() => Convert.ToBase64String(jpegBytes));
                        await _vm.SendImageAsync(base64);
                        if (!IsFinishing && !IsDestroyed)
                        {
                            RunOnUiThread(() =>
                            {
                                if (!IsFinishing && !IsDestroyed) ScrollToBottom();
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        if (!IsFinishing && !IsDestroyed)
                        {
                            Toast.MakeText(this, $"圖片發送失敗: {ex.Message}", ToastLength.Short)?.Show();
                        }
                    }
                    finally
                    {
                        DeleteFileQuietly(tempFilePath);
                    }
                })!
                .SetNegativeButton("取消", (_, __) =>
                {
                    DeleteFileQuietly(tempFilePath);
                })!
                .Create()!;

            dialog.DismissEvent += (_, __) =>
            {
                if (ReferenceEquals(_imageConfirmDialog, dialog))
                {
                    _imageConfirmDialog = null;
                }
                previewImg.SetImageDrawable(null);
                if (previewBmp != null && !previewBmp.IsRecycled)
                {
                    previewBmp.Recycle();
                }
                DeleteFileQuietly(tempFilePath);
            };

            _imageConfirmDialog = dialog;
            try
            {
                dialog.Show();
            }
            catch
            {
                if (ReferenceEquals(_imageConfirmDialog, dialog)) _imageConfirmDialog = null;
                previewImg.SetImageDrawable(null);
                if (previewBmp != null && !previewBmp.IsRecycled) previewBmp.Recycle();
                DeleteFileQuietly(tempFilePath);
            }
        }

        private static void DeleteFileQuietly(string? path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
            }
            catch { }
        }

        private static string FormatByteSize(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F0} KB";
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        }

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
            foreach (var b in new[] { qqBtn, favBtn })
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
            var favAdapter = new StickerGridAdapter(this, _vm.CustomStickerUrls, _lowBandwidth, () => _vm.HasMoreStickers);

            void BindMode(bool fav)
            {
                showingFav = fav;
                qqBtn.Selected = !fav;
                favBtn.Selected = fav;
                if (!fav)
                {
                    statusTv.Visibility = ViewStates.Gone;
                    grid.Adapter = qqAdapter;
                }
                else
                {
                    grid.Adapter = favAdapter;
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
                        statusTv.Text = _vm.CustomStickerUrls.Count > 0 ? _vm.StickerCountStatus : "No favorite stickers";
                    });
                }
            };

            grid.ItemClick += async (_, e) =>
            {
                if (!showingFav)
                {
                    dialog.Dismiss();
                    if (e.Position >= 0 && e.Position < QqFaceCatalog.SystemFaces.Count)
                    {
                        try
                        {
                            await _vm.SendFaceAsync(QqFaceCatalog.SystemFaces[e.Position].Id);
                        }
                        catch (Exception ex)
                        {
                            Toast.MakeText(this, "Send face failed: " + ex.Message, ToastLength.Short)?.Show();
                        }
                    }
                }
                else
                {
                    if (e.Position == _vm.CustomStickerUrls.Count && _vm.HasMoreStickers)
                    {
                        var prevCount = _vm.CustomStickerUrls.Count;
                        _vm.LoadMoreStickers();
                        favAdapter.NotifyDataSetChanged();
                        statusTv.Text = _vm.StickerCountStatus;
                        if (_vm.CustomStickerUrls.Count > prevCount)
                        {
                            grid.Post(() =>
                            {
                                if (!IsFinishing && !IsDestroyed)
                                {
                                    grid.SetSelection(prevCount);
                                }
                            });
                        }
                        return;
                    }
                    dialog.Dismiss();
                    if (e.Position >= 0 && e.Position < _vm.CustomStickerUrls.Count)
                    {
                        try
                        {
                            await _vm.SendImageUrlAsync(_vm.CustomStickerUrls[e.Position], isSticker: true);
                        }
                        catch (Exception ex)
                        {
                            Toast.MakeText(this, "Send sticker failed: " + ex.Message, ToastLength.Short)?.Show();
                        }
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
            private const int TypeSticker = 0;
            private const int TypeLoadMore = 1;

            private readonly Context _ctx;
            private readonly IList<string> _urls;
            private readonly bool _lowBandwidth;
            private readonly Func<bool> _hasMore;

            public StickerGridAdapter(Context ctx, IList<string> urls, bool lowBandwidth, Func<bool> hasMore)
            {
                _ctx = ctx;
                _urls = urls;
                _lowBandwidth = lowBandwidth;
                _hasMore = hasMore;
            }

            public override string this[int position] => position < _urls.Count ? _urls[position] : string.Empty;
            public override int Count => _urls.Count + (_hasMore() ? 1 : 0);
            public override int ViewTypeCount => 2;
            public override int GetItemViewType(int position) => position < _urls.Count ? TypeSticker : TypeLoadMore;
            public override long GetItemId(int position) => position;

            public override View GetView(int position, View? convertView, ViewGroup? parent)
            {
                var d = _ctx.Resources?.DisplayMetrics?.Density ?? 1f;
                if (GetItemViewType(position) == TypeLoadMore)
                {
                    var tv = convertView as TextView ?? new TextView(_ctx)
                    {
                        Gravity = GravityFlags.Center,
                        Text = "更多...",
                        LayoutParameters = new AbsListView.LayoutParams(ViewGroup.LayoutParams.MatchParent, (int)(56 * d))
                    };
                    tv.SetTextSize(ComplexUnitType.Dip, 12f);
                    tv.SetTextColor(Color.ParseColor("#765CA8"));
                    tv.SetBackgroundColor(Color.ParseColor("#EFEFF5"));
                    tv.SetPadding((int)(4 * d), (int)(4 * d), (int)(4 * d), (int)(4 * d));
                    return tv;
                }

                var img = convertView as ImageView ?? new ImageView(_ctx)
                {
                    LayoutParameters = new AbsListView.LayoutParams(ViewGroup.LayoutParams.MatchParent, (int)(56 * d))
                };
                img.SetScaleType(ImageView.ScaleType.FitCenter);
                img.SetPadding((int)(3 * d), (int)(3 * d), (int)(3 * d), (int)(3 * d));
                var url = _urls[position];
                img.SetImageDrawable(null);
                if (!_lowBandwidth && !string.IsNullOrEmpty(url))
                {
                    AndroidAppServices.Current.ImageLoader.LoadInto(img, url, 110);
                }
                return img;
            }
        }

        private sealed class MessageAdapter : BaseAdapter<UnifiedMessage>
        {
            private const int MaxInlineImages = 6;
            private readonly Context _ctx;
            private readonly ChatRoomViewModel _vm;
            private readonly IList<UnifiedMessage> _items;
            private readonly bool _lowBandwidth;
            private readonly bool _isInsideForward;

            public MessageAdapter(Context ctx, ChatRoomViewModel vm, IList<UnifiedMessage> items, bool lowBandwidth, bool isInsideForward = false)
            {
                _ctx = ctx;
                _vm = vm;
                _items = items;
                _lowBandwidth = lowBandwidth;
                _isInsideForward = isInsideForward;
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

                var hasDedicatedAttachments = msg.Segments.Any(s =>
                    s is VideoSegment || s is AudioSegment || s is FileSegment || s is ForwardSegment);

                string preview;
                if (msg.SendState == MessageSendState.Recalled)
                {
                    preview = "[Message recalled]";
                }
                else if (hasDedicatedAttachments)
                {
                    var textParts = msg.Segments
                        .Where(s => !(s is ImageSegment) && !(s is VideoSegment) && !(s is AudioSegment) && !(s is FileSegment) && !(s is ForwardSegment))
                        .ToList();
                    preview = textParts.Count > 0 ? SegmentPreviewFormatter.BuildPreviewText(textParts).Trim() : string.Empty;
                }
                else
                {
                    preview = SegmentPreviewFormatter.FormatNonImagePreview(msg);
                }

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

                var attachSummary = BuildAttachmentSummary(msg);
                if (!string.IsNullOrEmpty(attachSummary))
                {
                    holder.Attachments.Text = attachSummary;
                    holder.Attachments.Visibility = ViewStates.Visible;
                }
                else
                {
                    holder.Attachments.Text = string.Empty;
                    holder.Attachments.Visibility = ViewStates.Gone;
                }

                var imgSegs = !_lowBandwidth
                    ? msg.Segments.OfType<ImageSegment>()
                        .Where(s => !string.IsNullOrEmpty(s.Url) || !string.IsNullOrEmpty(s.ResourceId) || !string.IsNullOrEmpty(s.Base64Data))
                        .Take(MaxInlineImages)
                        .ToList()
                    : new List<ImageSegment>();

                var totalImgCount = msg.Segments.OfType<ImageSegment>().Count();
                if (_lowBandwidth && totalImgCount > 0 && string.IsNullOrEmpty(preview))
                {
                    holder.Body.Text = totalImgCount == 1 ? "[圖片]" : $"[圖片 x{totalImgCount}]";
                    holder.Body.Visibility = ViewStates.Visible;
                }

                var tokenBase = $"{msg.MessageId}|{position}|{imgSegs.Count}";
                holder.PendingImageToken = tokenBase;

                if (imgSegs.Count > 0)
                {
                    holder.ThumbsContainer.Visibility = ViewStates.Visible;
                    var hasTextOrAttach = !string.IsNullOrEmpty(preview) || !string.IsNullOrEmpty(attachSummary);
                    if (!hasTextOrAttach)
                    {
                        holder.Body.Text = imgSegs.Count == 1 ? "[圖片載入中...]" : $"[圖片載入中 ({imgSegs.Count})...]";
                        holder.Body.Visibility = ViewStates.Visible;
                    }

                    for (int i = 0; i < holder.ThumbViews.Length; i++)
                    {
                        var iv = holder.ThumbViews[i];
                        if (i >= imgSegs.Count)
                        {
                            iv.Tag = null;
                            iv.SetImageDrawable(null);
                            iv.Visibility = ViewStates.Gone;
                            continue;
                        }

                        var imgSeg = imgSegs[i];
                        var slotToken = $"{tokenBase}|{i}|{imgSeg.ResourceId ?? imgSeg.Url ?? imgSeg.FileName}";
                        if (!string.IsNullOrEmpty(imgSeg.Base64Data))
                        {
                            iv.Tag = null;
                            iv.Visibility = ViewStates.Gone;
                            AndroidAppServices.Current.ImageLoader.LoadBase64Into(iv, imgSeg.Base64Data, 240);
                            if (!hasTextOrAttach && i == 0) holder.Body.Visibility = ViewStates.Gone;
                        }
                        else
                        {
                            // Always resolve through the view model, even when the segment already
                            // carries a URL: in Hub mode that attaches the user credential
                            // (access_token) to same-origin /media/... URLs while preserving the
                            // per-file HMAC "token" already present. Non-Hub backends return the
                            // same URL unchanged.
                            iv.Tag = null;
                            iv.Visibility = ViewStates.Gone;
                            _ = BindImageAsync(holder, iv, msg, imgSeg, tokenBase, hasTextOrAttach, i == 0);
                        }
                    }

                    if (totalImgCount > MaxInlineImages)
                    {
                        holder.Attachments.Text = string.IsNullOrEmpty(holder.Attachments.Text)
                            ? $"[還有 {totalImgCount - MaxInlineImages} 張圖片，點擊查看]"
                            : $"{holder.Attachments.Text}\n[還有 {totalImgCount - MaxInlineImages} 張圖片，點擊查看]";
                        holder.Attachments.Visibility = ViewStates.Visible;
                    }
                }
                else
                {
                    holder.ThumbsContainer.Visibility = ViewStates.Gone;
                    foreach (var iv in holder.ThumbViews)
                    {
                        iv.Tag = null;
                        iv.Visibility = ViewStates.Gone;
                    }
                }

                return holder.Container;
            }

            private static string BuildAttachmentSummary(UnifiedMessage msg)
            {
                var lines = new List<string>();
                foreach (var seg in msg.Segments)
                {
                    switch (seg)
                    {
                        case VideoSegment vid:
                            lines.Add("🎬 影片 (點擊播放)");
                            break;
                        case AudioSegment aud:
                            lines.Add(aud.DurationSeconds > 0
                                ? $"🔊 語音 {aud.DurationSeconds}\" (點擊播放)"
                                : "🔊 語音 (點擊播放)");
                            break;
                        case FileSegment file:
                            var sizeText = FormatFileSize(file.FileSizeBytes);
                            var name = string.IsNullOrWhiteSpace(file.FileName) ? "未命名檔案" : file.FileName;
                            lines.Add(string.IsNullOrEmpty(sizeText)
                                ? $"📎 檔案: {name}"
                                : $"📎 檔案: {name} ({sizeText})");
                            break;
                        case ForwardSegment fwd:
                            var title = !string.IsNullOrWhiteSpace(fwd.Title)
                                ? fwd.Title
                                : (fwd.InlineMessages != null && fwd.InlineMessages.Count > 0
                                    ? $"聊天記錄 ({fwd.InlineMessages.Count} 條)"
                                    : "合併轉發聊天記錄");
                            lines.Add($"📋 {title} (點擊展開)");
                            if (fwd.PreviewLines != null && fwd.PreviewLines.Count > 0)
                            {
                                foreach (var pl in fwd.PreviewLines.Take(3))
                                {
                                    lines.Add($"   {pl}");
                                }
                            }
                            break;
                    }
                }
                return string.Join("\n", lines);
            }

            private static string FormatFileSize(long bytes)
            {
                if (bytes <= 0) return string.Empty;
                if (bytes < 1024) return $"{bytes} B";
                if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
                return $"{bytes / (1024.0 * 1024.0):F1} MB";
            }

            private void LoadUrlWithRefreshFallback(
                Holder holder,
                ImageView targetView,
                UnifiedMessage msg,
                ImageSegment imgSeg,
                string token,
                string? urlToLoad,
                bool hasText,
                bool isFirstSlot,
                bool allowRefresh)
            {
                if (!string.Equals(holder.PendingImageToken, token, StringComparison.Ordinal)) return;

                if (string.IsNullOrEmpty(urlToLoad))
                {
                    if (!allowRefresh)
                    {
                        targetView.Visibility = ViewStates.Gone;
                        if (!hasText && isFirstSlot)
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
                        ((Activity)_ctx).RunOnUiThread(() => LoadUrlWithRefreshFallback(holder, targetView, msg, imgSeg, token, refreshed, hasText, isFirstSlot, false));
                    });
                    return;
                }

                AndroidAppServices.Current.ImageLoader.LoadInto(
                    targetView,
                    urlToLoad,
                    240,
                    onFailed: () =>
                    {
                        if (!string.Equals(holder.PendingImageToken, token, StringComparison.Ordinal)) return;
                        if (!allowRefresh)
                        {
                            targetView.Visibility = ViewStates.Gone;
                            if (!hasText && isFirstSlot)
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
                                    if (string.Equals(holder.PendingImageToken, token, StringComparison.Ordinal) && !hasText && isFirstSlot)
                                    {
                                        holder.Body.Text = "[圖片載入失敗]";
                                        holder.Body.Visibility = ViewStates.Visible;
                                    }
                                });
                                return;
                            }
                            ((Activity)_ctx).RunOnUiThread(() => LoadUrlWithRefreshFallback(holder, targetView, msg, imgSeg, token, refreshed, hasText, isFirstSlot, false));
                        });
                    },
                    onSuccess: () =>
                    {
                        if (string.Equals(holder.PendingImageToken, token, StringComparison.Ordinal) && !hasText && isFirstSlot)
                        {
                            holder.Body.Visibility = ViewStates.Gone;
                        }
                    });
            }

            private async System.Threading.Tasks.Task BindImageAsync(
                Holder holder,
                ImageView targetView,
                UnifiedMessage msg,
                ImageSegment imgSeg,
                string token,
                bool hasText,
                bool isFirstSlot)
            {
                var resolved = await _vm.ResolveImageUrlAsync(imgSeg).ConfigureAwait(false);
                if (!string.Equals(holder.PendingImageToken, token, StringComparison.Ordinal)) return;
                ((Activity)_ctx).RunOnUiThread(() => LoadUrlWithRefreshFallback(holder, targetView, msg, imgSeg, token, resolved, hasText, isFirstSlot, !_isInsideForward));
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
                    LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                };
                body.SetTextSize(ComplexUnitType.Dip, 15f);

                var attachments = new TextView(_ctx)
                {
                    Visibility = ViewStates.Gone,
                    LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                };
                attachments.SetTextSize(ComplexUnitType.Dip, 12.5f);
                attachments.SetTextColor(Color.ParseColor("#4A3B69"));
                attachments.SetBackgroundColor(Color.ParseColor("#F4F1FA"));
                attachments.SetPadding((int)(6 * d), (int)(4 * d), (int)(6 * d), (int)(4 * d));
                ((LinearLayout.LayoutParams)attachments.LayoutParameters).SetMargins(0, (int)(3 * d), 0, (int)(2 * d));

                var thumbsContainer = new LinearLayout(_ctx)
                {
                    Orientation = Orientation.Vertical,
                    Visibility = ViewStates.Gone,
                    LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                };
                var thumbViews = new ImageView[MaxInlineImages];
                for (int i = 0; i < MaxInlineImages; i++)
                {
                    var iv = new ImageView(_ctx) { Visibility = ViewStates.Gone };
                    iv.SetAdjustViewBounds(true);
                    iv.SetMaxHeight((int)(220 * d));
                    var ivLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
                    if (i > 0) ivLp.SetMargins(0, (int)(4 * d), 0, 0);
                    iv.LayoutParameters = ivLp;
                    thumbsContainer.AddView(iv);
                    thumbViews[i] = iv;
                }

                contentCol.AddView(meta);
                contentCol.AddView(body);
                contentCol.AddView(attachments);
                contentCol.AddView(thumbsContainer);
                container.AddView(avatar);
                container.AddView(contentCol);

                var h = new Holder(container, avatar, meta, body, attachments, thumbsContainer, thumbViews);
                container.Tag = h;
                return h;
            }

            private sealed class Holder : Java.Lang.Object
            {
                public Holder(
                    LinearLayout container,
                    ImageView avatar,
                    TextView meta,
                    TextView body,
                    TextView attachments,
                    LinearLayout thumbsContainer,
                    ImageView[] thumbViews)
                {
                    Container = container;
                    Avatar = avatar;
                    Meta = meta;
                    Body = body;
                    Attachments = attachments;
                    ThumbsContainer = thumbsContainer;
                    ThumbViews = thumbViews;
                }

                public LinearLayout Container { get; }
                public ImageView Avatar { get; }
                public TextView Meta { get; }
                public TextView Body { get; }
                public TextView Attachments { get; }
                public LinearLayout ThumbsContainer { get; }
                public ImageView[] ThumbViews { get; }
                public string? PendingImageToken { get; set; }
            }
        }
    }
}
