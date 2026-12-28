using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Anna.Core.Backends.AnnaHub;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Foundation.Metadata;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Popups;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Anna.Core.Domain;
using Anna.Core.ViewModels;
using Anna.UWP.Services;
using NativeHttpClient = Windows.Web.Http.HttpClient;

namespace Anna.UWP.Views
{
    public sealed partial class ChatRoomView : UserControl
    {
        private static readonly bool CanControlAutoPlay =
            ApiInformation.IsPropertyPresent("Windows.UI.Xaml.Media.Imaging.BitmapImage", "AutoPlay");

        private static readonly bool SupportsNativeWebP = DetectNativeWebPSupport();

        private static bool DetectNativeWebPSupport()
        {
            try
            {
                var webpCodecId = new Guid("7693E886-51C9-4070-8419-9F70738EC8FA");
                foreach (var info in BitmapDecoder.GetDecoderInformationEnumerator())
                {
                    if (info.CodecId == webpCodecId) return true;
                    if (info.FileExtensions != null && info.FileExtensions.Any(e => string.Equals(e, ".webp", StringComparison.OrdinalIgnoreCase)))
                        return true;
                    if (info.MimeTypes != null && info.MimeTypes.Any(m => string.Equals(m, "image/webp", StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
            }
            catch
            {
            }
            return false;
        }

        private static readonly Dictionary<string, WeakReference<BitmapImage>> BubbleImageCache =
            new Dictionary<string, WeakReference<BitmapImage>>(StringComparer.Ordinal);

        private static readonly NativeHttpClient MediaHttpClient = CreateMediaHttpClient();

        private static NativeHttpClient CreateMediaHttpClient()
        {
            var client = new NativeHttpClient();
            client.DefaultRequestHeaders.UserAgent.TryParseAdd("Mozilla/5.0");
            return client;
        }

        private static async Task<byte[]> DownloadBytesAsync(string url, CancellationToken ct = default(CancellationToken))
        {
            var resp = await MediaHttpClient.GetAsync(new Uri(url)).AsTask(ct);
            resp.EnsureSuccessStatusCode();
            var buf = await resp.Content.ReadAsBufferAsync().AsTask(ct);
            return buf.ToArray();
        }

        private ChatRoomViewModel _vm;
        private ItemsStackPanel _msgStackPanel;
        private ScrollViewer _scrollViewer;
        private ScrollViewer _stickerScrollViewer;
        private bool _lowBandwidth;
        private bool _isInitialOpening;
        private string _mediaProxyBaseUrl;
        private bool _isHubMediaAuthEnabled;
        private string _hubMediaAccessToken;
        private UnifiedMessage _pendingAnchorItem;
        private double _pendingAnchorOffsetY;
        private bool _isRestoringScrollAnchor;
        private DateTime _autoLoadCooldownUntilUtc;
        private readonly Stack<Tuple<string, object>> _forwardStack = new Stack<Tuple<string, object>>();
        private readonly Dictionary<string, string> _imageErrorDetails = new Dictionary<string, string>(StringComparer.Ordinal);
        private UnifiedMessage _activeAudioMessage;
        private DispatcherTimer _audioProgressTimer;
        private string _playingAudioUrl;
        private string _currentVideoRawUrl;
        private UnifiedMessage _currentVideoMessage;
        private VideoSegment _currentVideoSegment;
        private bool _videoRetryAttempted;
        private CancellationTokenSource _videoTranscodeCts;
        private StorageFile _tempVideoFile;
        private StorageFile _tempAudioFile;
        private IRandomAccessStream _audioStream;
        private byte[] _pendingPhotoBytes;
        private MediaCapture _voiceCapture;
        private InMemoryRandomAccessStream _voiceRecordStream;
        private DispatcherTimer _voiceRecordTimer;
        private DateTime _voiceRecordStartedUtc;
        private bool _isRecordingVoice;
        private bool _useQqFaceTab = true;

        public ChatRoomView()
        {
            InitializeComponent();
            if (ApiInformation.IsPropertyPresent("Windows.UI.Xaml.UIElement", "AllowFocusOnInteraction"))
            {
                SendBtn.AllowFocusOnInteraction = false;
                StickerBtn.AllowFocusOnInteraction = false;
                AttachBtn.AllowFocusOnInteraction = false;
            }
        }

        public async Task LoadConversationAsync(ChatRoomViewModel vm, ConversationKey key, string title)
        {
            DetachViewModel();

            _vm = vm;
            DataContext = _vm;
            _isInitialOpening = true;
            StickerPickerPanel.Visibility = Visibility.Collapsed;
            ImagePreviewOverlay.Visibility = Visibility.Collapsed;
            ForwardDetailOverlay.Visibility = Visibility.Collapsed;
            TextPreviewOverlay.Visibility = Visibility.Collapsed;
            _forwardStack.Clear();
            _imageErrorDetails.Clear();
            ClearPendingPhotoConfirm();
            var __ = StopAndDisposeVoiceRecorderAsync();
            CloseVideoPlayer();
            StopAudioPlayer();
            AudioStatusBanner.Visibility = Visibility.Collapsed;
            ScrollToBottomPill.Visibility = Visibility.Collapsed;

            var prefs = await UwpAppServices.Current.Storage.GetPreferencesAsync();
            _lowBandwidth = prefs != null && prefs.LowBandwidthMode;
            var store = UwpAppServices.Current?.SessionStore;
            var hubMediaProxy = store != null && store.IsHubMode && !string.IsNullOrEmpty(store.EffectiveMediaProxyUrl);
            _mediaProxyBaseUrl = hubMediaProxy
                ? store.EffectiveMediaProxyUrl
                : prefs?.MediaTranscodeProxyUrl;
            _isHubMediaAuthEnabled = hubMediaProxy;
            _hubMediaAccessToken = hubMediaProxy ? store.ActiveProfile?.AccessToken : null;
            InputBox.EnterToSend = prefs == null || prefs.EnterToSend;

            if (UwpAppServices.Current?.SessionStore != null)
            {
                UwpAppServices.Current.SessionStore.PreferencesApplied -= OnStorePreferencesApplied;
                UwpAppServices.Current.SessionStore.PreferencesApplied += OnStorePreferencesApplied;
            }

            if (_vm != null)
            {
                _vm.HistoryPrepending += OnHistoryPrepending;
                _vm.HistoryPrepended += OnHistoryPrepended;
                _vm.ScrollToBottomRequested += OnScrollToBottomRequested;
                _vm.PropertyChanged += OnViewModelPropertyChanged;
                await _vm.OpenAsync(key, title);
                ScrollToBottom();
            }

            var _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => _isInitialOpening = false);
        }

        public bool TryCloseOverlays()
        {
            if (PhotoConfirmOverlay.Visibility == Visibility.Visible)
            {
                ClearPendingPhotoConfirm();
                return true;
            }
            if (ImagePreviewOverlay.Visibility == Visibility.Visible)
            {
                CloseImagePreview();
                return true;
            }
            if (TextPreviewOverlay.Visibility == Visibility.Visible)
            {
                TextPreviewOverlay.Visibility = Visibility.Collapsed;
                TextPreviewBody.Text = string.Empty;
                return true;
            }
            if (VideoPreviewOverlay.Visibility == Visibility.Visible)
            {
                CloseVideoPlayer();
                return true;
            }
            if (ForwardDetailOverlay.Visibility == Visibility.Visible)
            {
                if (_forwardStack.Count > 0)
                {
                    var prev = _forwardStack.Pop();
                    ForwardOverlayTitle.Text = prev.Item1;
                    ForwardDetailList.ItemsSource = prev.Item2;
                    return true;
                }
                ForwardDetailOverlay.Visibility = Visibility.Collapsed;
                ForwardDetailList.ItemsSource = null;
                return true;
            }
            if (_isRecordingVoice)
            {
                var _ = StopAndDisposeVoiceRecorderAsync();
                return true;
            }
            if (StickerPickerPanel.Visibility == Visibility.Visible)
            {
                StickerPickerPanel.Visibility = Visibility.Collapsed;
                _vm?.TrimStickersOnClose();
                return true;
            }
            return false;
        }

        private async void ReplyQuote_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
            var msg = (sender as FrameworkElement)?.DataContext as UnifiedMessage;
            var reply = msg?.Segments?.OfType<ReplySegment>().FirstOrDefault();
            if (reply == null || string.IsNullOrEmpty(reply.TargetMessageId) || _vm == null) return;

            var target = await _vm.LocateOrLoadMessageAsync(reply.TargetMessageId);
            if (target != null)
            {
                MessageListView.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
            }
        }

        public void Detach()
        {
            PreviewFullImage.Source = null;
            ForwardDetailList.ItemsSource = null;
            StickerGrid.ItemsSource = null;
            SystemFaceGrid.ItemsSource = null;
            _forwardStack.Clear();
            _imageErrorDetails.Clear();
            ClearPendingPhotoConfirm();
            var _ = StopAndDisposeVoiceRecorderAsync();
            CloseVideoPlayer();
            StopAudioPlayer();
            if (UwpAppServices.Current?.SessionStore != null)
            {
                UwpAppServices.Current.SessionStore.PreferencesApplied -= OnStorePreferencesApplied;
            }
            DetachViewModel();
            if (_scrollViewer != null)
            {
                _scrollViewer.ViewChanged -= OnListViewScrollChanged;
                _scrollViewer.DirectManipulationCompleted -= OnListViewDirectManipulationCompleted;
                _scrollViewer = null;
            }
            if (_stickerScrollViewer != null)
            {
                _stickerScrollViewer.ViewChanged -= OnStickerScrollChanged;
                _stickerScrollViewer = null;
            }
        }

        private void DetachViewModel()
        {
            if (_vm != null)
            {
                _vm.HistoryPrepending -= OnHistoryPrepending;
                _vm.HistoryPrepended -= OnHistoryPrepended;
                _vm.ScrollToBottomRequested -= OnScrollToBottomRequested;
                _vm.PropertyChanged -= OnViewModelPropertyChanged;
                _vm.Dispose();
                _vm = null;
            }
        }

        private void MsgStackPanel_Loaded(object sender, RoutedEventArgs e)
        {
            _msgStackPanel = sender as ItemsStackPanel;
            SyncScrollUpdatingMode();
        }

        private void MessageListView_Loaded(object sender, RoutedEventArgs e)
        {
            if (_scrollViewer == null)
            {
                _scrollViewer = FindDescendant<ScrollViewer>(MessageListView);
                if (_scrollViewer != null)
                {
                    _scrollViewer.ViewChanged += OnListViewScrollChanged;
                    _scrollViewer.DirectManipulationCompleted += OnListViewDirectManipulationCompleted;
                }
            }
        }

        private void SyncScrollUpdatingMode()
        {
            if (_msgStackPanel == null || _vm == null) return;
            _msgStackPanel.ItemsUpdatingScrollMode = _vm.IsAtBottom
                ? ItemsUpdatingScrollMode.KeepLastItemInView
                : ItemsUpdatingScrollMode.KeepItemsInView;
        }

        private void OnListViewScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            if (_scrollViewer == null || _vm == null || _isRestoringScrollAnchor) return;
            var distanceToBottom = _scrollViewer.ScrollableHeight - _scrollViewer.VerticalOffset;
            if (distanceToBottom <= 24.0)
            {
                _vm.MarkScrolledToBottomCommand.Execute(null);
            }
            else
            {
                _vm.IsAtBottom = false;
            }
            SyncScrollUpdatingMode();

            if (!_vm.IsLoadingHistory &&
                !_isInitialOpening &&
                DateTime.UtcNow >= _autoLoadCooldownUntilUtc &&
                _scrollViewer.VerticalOffset <= 40.0 &&
                _scrollViewer.ScrollableHeight > 0 &&
                _vm.CanAutoLoadOlder)
            {
                var _ = _vm.LoadOlderHistoryAsync();
            }
        }

        private void OnListViewDirectManipulationCompleted(object sender, object e)
        {
            if (_scrollViewer == null || _vm == null || _isInitialOpening || _isRestoringScrollAnchor || _vm.IsLoadingHistory) return;
            if (DateTime.UtcNow >= _autoLoadCooldownUntilUtc &&
                _scrollViewer.VerticalOffset <= 40.0 &&
                _vm.CanAutoLoadOlder)
            {
                var _ = _vm.LoadOlderHistoryAsync();
            }
        }

        private void OnHistoryPrepending(object sender, EventArgs e)
        {
            if (_msgStackPanel != null)
            {
                _msgStackPanel.ItemsUpdatingScrollMode = ItemsUpdatingScrollMode.KeepItemsInView;
            }

            _pendingAnchorItem = null;
            _pendingAnchorOffsetY = 0;
            if (_vm != null && _vm.Messages.Count > 0 && _msgStackPanel != null)
            {
                var idx = _msgStackPanel.FirstVisibleIndex;
                if (idx < 0 || idx >= _vm.Messages.Count) idx = 0;
                _pendingAnchorItem = _vm.Messages[idx];
                var container = MessageListView.ContainerFromIndex(idx) as UIElement;
                if (container != null)
                {
                    _pendingAnchorOffsetY = container.TransformToVisual(MessageListView).TransformPoint(new Point(0, 0)).Y;
                }
            }
        }

        private void OnHistoryPrepended(object sender, int count)
        {
            var anchor = _pendingAnchorItem;
            var targetY = _pendingAnchorOffsetY;
            _pendingAnchorItem = null;

            if (count > 0 && anchor != null)
            {
                _isRestoringScrollAnchor = true;
                var _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    try
                    {
                        if (_msgStackPanel != null)
                        {
                            _msgStackPanel.ItemsUpdatingScrollMode = ItemsUpdatingScrollMode.KeepItemsInView;
                        }
                        MessageListView.UpdateLayout();
                        var container = MessageListView.ContainerFromItem(anchor) as UIElement;
                        if (container != null && _scrollViewer != null)
                        {
                            var currentY = container.TransformToVisual(MessageListView).TransformPoint(new Point(0, 0)).Y;
                            var delta = currentY - targetY;
                            if (Math.Abs(delta) > 2.0)
                            {
                                var targetOffset = Math.Max(0.0, _scrollViewer.VerticalOffset + delta);
                                _scrollViewer.ChangeView(null, targetOffset, null, true);
                            }
                        }
                        else
                        {
                            MessageListView.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        _isRestoringScrollAnchor = false;
                        _autoLoadCooldownUntilUtc = DateTime.UtcNow.AddMilliseconds(500);
                        SyncScrollUpdatingMode();
                    }
                });
            }
            else
            {
                SyncScrollUpdatingMode();
            }
        }

        private void OnScrollToBottomRequested(object sender, EventArgs e)
        {
            ScrollToBottom();
        }

        private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (_vm == null) return;
            if (e.PropertyName == nameof(ChatRoomViewModel.PendingBelowCount) ||
                e.PropertyName == nameof(ChatRoomViewModel.IsAtBottom))
            {
                if (!_vm.IsAtBottom && _vm.PendingBelowCount > 0)
                {
                    ScrollToBottomText.Text = $"↓ {_vm.PendingBelowCount} 則新訊息";
                    ScrollToBottomPill.Visibility = Visibility.Visible;
                }
                else
                {
                    ScrollToBottomPill.Visibility = Visibility.Collapsed;
                }
            }
        }

        private void ScrollToBottomPill_Click(object sender, RoutedEventArgs e)
        {
            if (_vm != null)
            {
                _vm.MarkScrolledToBottomCommand.Execute(null);
            }
            SyncScrollUpdatingMode();
            ScrollToBottom();
        }

        private void ScrollToBottom()
        {
            if (_vm == null || _vm.Messages.Count == 0) return;
            var last = _vm.Messages[_vm.Messages.Count - 1];
            MessageListView.ScrollIntoView(last, ScrollIntoViewAlignment.Leading);
        }

        private void BubbleImage_Loaded(object sender, RoutedEventArgs e)
        {
            var _ = BindBubbleImageAsync(sender as Image);
        }

        private void BubbleImage_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
        {
            var _ = BindBubbleImageAsync(sender as Image);
        }

        private static TextBlock FindSiblingFallback(Image img)
        {
            var panel = img != null ? VisualTreeHelper.GetParent(img) as Panel : null;
            return panel?.Children.OfType<TextBlock>().FirstOrDefault(tb => string.Equals(tb.Tag as string, "ImgFallback", StringComparison.Ordinal));
        }

        private static Image FindSiblingImage(TextBlock fallback)
        {
            var panel = fallback != null ? VisualTreeHelper.GetParent(fallback) as Panel : null;
            return panel?.Children.OfType<Image>().FirstOrDefault();
        }

        private static bool IsWebPImage(string url, ImageSegment seg)
        {
            if (seg != null && !string.IsNullOrEmpty(seg.FileName) &&
                seg.FileName.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!string.IsNullOrEmpty(url))
            {
                var path = url.Split('?')[0];
                if (path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private string RewriteMediaProxyUrl(string kind, string rawUrl, UnifiedMessage msg = null, string fileId = null)
        {
            if (string.IsNullOrWhiteSpace(_mediaProxyBaseUrl) || string.IsNullOrWhiteSpace(rawUrl))
            {
                return rawUrl;
            }

            string chatId = null;
            string messageId = null;
            if (_vm != null && msg != null && !string.IsNullOrEmpty(msg.MessageId) &&
                !msg.MessageId.StartsWith("local_", StringComparison.Ordinal) &&
                !msg.MessageId.StartsWith("inline_", StringComparison.Ordinal))
            {
                chatId = _vm.Conversation.PeerId;
                messageId = msg.MessageId;
            }

            // In Hub mode the proxy is on the Hub origin and itself requires the Hub user token
            // (access_token), while the original raw URL - including its per-file HMAC "token" -
            // is passed through percent-encoded inside url=. Prefer the live profile token so a
            // re-authenticated session never uses a stale credential.
            var hubToken = _hubMediaAccessToken;
            if (_isHubMediaAuthEnabled)
            {
                var liveToken = UwpAppServices.Current?.SessionStore?.ActiveProfile?.AccessToken;
                if (!string.IsNullOrEmpty(liveToken)) hubToken = liveToken;
            }

            return HubMediaUrlBuilder.RewriteMediaProxyUrl(
                _mediaProxyBaseUrl,
                kind,
                rawUrl,
                _isHubMediaAuthEnabled,
                _mediaProxyBaseUrl,
                hubToken,
                chatId,
                messageId,
                fileId);
        }

        private void RecordImageError(string key, string reason)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(reason)) return;
            if (_imageErrorDetails.Count >= 60) _imageErrorDetails.Clear();
            _imageErrorDetails[key] = reason;
        }

        private static void ShowImageFallback(Image img, ImageSegment seg, bool isWebpUnsupported)
        {
            if (img == null) return;
            img.Source = null;
            img.Visibility = Visibility.Collapsed;
            var fallback = FindSiblingFallback(img);
            if (fallback != null)
            {
                var label = !string.IsNullOrWhiteSpace(seg?.Summary) && seg.Summary != "[Image]" ? seg.Summary : "圖片";
                fallback.Text = isWebpUnsupported
                    ? $"🖼️ {label} (WebP 需轉檔代理 · 點擊重試)"
                    : $"🖼️ {label} (載入失敗 · 點擊重試)";
                fallback.Visibility = Visibility.Visible;
            }
        }

        private static void ApplyAspectDimensions(Image img, ImageSegment seg)
        {
            if (img == null) return;
            if (seg != null && seg.Width > 0 && seg.Height > 0)
            {
                var scale = Math.Min(1.0, Math.Min(240.0 / seg.Width, 240.0 / seg.Height));
                img.Width = Math.Max(32.0, Math.Round(seg.Width * scale));
                img.Height = Math.Max(32.0, Math.Round(seg.Height * scale));
            }
            else
            {
                img.Width = double.NaN;
                img.Height = double.NaN;
            }
        }

        private async void BubbleImage_ImageFailed(object sender, ExceptionRoutedEventArgs e)
        {
            var img = sender as Image;
            var msg = img?.DataContext as UnifiedMessage;
            var imgSeg = msg?.Segments?.OfType<ImageSegment>().FirstOrDefault();
            if (img == null || imgSeg == null || _vm == null)
            {
                ShowImageFallback(img, imgSeg, false);
                return;
            }

            var currentTag = img.Tag as string ?? string.Empty;
            var baseToken = $"{msg.MessageId}|{imgSeg.ResourceId ?? imgSeg.Url ?? imgSeg.FileName}";
            var xamlError = string.IsNullOrWhiteSpace(e?.ErrorMessage) ? "BitmapImage 解碼或網路失敗" : e.ErrorMessage;
            RecordImageError(baseToken, xamlError);

            if (!currentTag.EndsWith("|refreshed", StringComparison.Ordinal) &&
                !currentTag.EndsWith("|proxy", StringComparison.Ordinal))
            {
                var refreshedTag = baseToken + "|refreshed";
                img.Tag = refreshedTag;
                var freshUrl = await _vm.RefreshImageUrlAsync(msg, imgSeg);
                if (!string.Equals(img.Tag as string, refreshedTag, StringComparison.Ordinal))
                {
                    return;
                }

                if (!string.IsNullOrWhiteSpace(freshUrl))
                {
                    var useUrl = IsWebPImage(freshUrl, imgSeg) && !string.IsNullOrWhiteSpace(_mediaProxyBaseUrl)
                        ? RewriteMediaProxyUrl("image", freshUrl)
                        : freshUrl;
                    if (Uri.TryCreate(useUrl, UriKind.Absolute, out var freshUri))
                    {
                        try
                        {
                            var bmp = new BitmapImage();
                            var keepOriginal = (imgSeg.IsSticker || imgSeg.Width > 0) && imgSeg.Width <= 240;
                            if (!keepOriginal) bmp.DecodePixelWidth = 240;
                            bmp.UriSource = freshUri;
                            img.Source = bmp;
                            return;
                        }
                        catch (Exception ex)
                        {
                            RecordImageError(baseToken, $"{xamlError} | refresh: {ex.Message}");
                        }
                    }
                }
            }

            var cachedOrCurrentUrl = _vm.TryGetCachedImageUrl(imgSeg) ?? imgSeg.Url;
            if (!currentTag.EndsWith("|proxy", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(_mediaProxyBaseUrl) &&
                !string.IsNullOrWhiteSpace(cachedOrCurrentUrl))
            {
                var proxyTag = baseToken + "|proxy";
                img.Tag = proxyTag;
                var proxyUrl = RewriteMediaProxyUrl("image", cachedOrCurrentUrl);
                if (Uri.TryCreate(proxyUrl, UriKind.Absolute, out var proxyUri))
                {
                    try
                    {
                        var bmp = new BitmapImage { DecodePixelWidth = 240, UriSource = proxyUri };
                        img.Source = bmp;
                        return;
                    }
                    catch (Exception ex)
                    {
                        RecordImageError(baseToken, $"{xamlError} | proxy: {ex.Message}");
                    }
                }
            }

            var webpBlockedNatively = IsWebPImage(cachedOrCurrentUrl, imgSeg) && !SupportsNativeWebP;
            ShowImageFallback(img, imgSeg, webpBlockedNatively && string.IsNullOrWhiteSpace(_mediaProxyBaseUrl));
        }

        private async void ImgFallback_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
            var fallback = sender as TextBlock;
            var msg = fallback?.DataContext as UnifiedMessage;
            var imgSeg = msg?.Segments?.OfType<ImageSegment>().FirstOrDefault();
            var img = FindSiblingImage(fallback);
            if (fallback == null || msg == null || imgSeg == null || _vm == null) return;

            var label = !string.IsNullOrWhiteSpace(imgSeg.Summary) && imgSeg.Summary != "[Image]" ? imgSeg.Summary : "圖片";
            var baseToken = $"{msg.MessageId}|{imgSeg.ResourceId ?? imgSeg.Url ?? imgSeg.FileName}";
            fallback.Text = "🖼️ 重試載入圖片中...";

            string url = null;
            string effectiveUrl = null;
            string probeError = null;
            try
            {
                url = await _vm.RefreshImageUrlAsync(msg, imgSeg);
                if (string.IsNullOrWhiteSpace(url))
                {
                    url = _vm.TryGetCachedImageUrl(imgSeg) ?? imgSeg.Url;
                }

                if (string.IsNullOrWhiteSpace(url))
                {
                    probeError = "後端未回傳有效的圖片 URL (get_msg / get_image 均無連結)。";
                }
                else
                {
                    var isWebP = IsWebPImage(url, imgSeg);
                    effectiveUrl = isWebP && !string.IsNullOrWhiteSpace(_mediaProxyBaseUrl)
                        ? RewriteMediaProxyUrl("image", url)
                        : url;

                    byte[] bytes = null;
                    try
                    {
                        bytes = await DownloadBytesAsync(effectiveUrl);
                    }
                    catch (Exception httpEx) when (!string.IsNullOrWhiteSpace(_mediaProxyBaseUrl) && !string.Equals(effectiveUrl, RewriteMediaProxyUrl("image", url), StringComparison.Ordinal))
                    {
                        effectiveUrl = RewriteMediaProxyUrl("image", url);
                        bytes = await DownloadBytesAsync(effectiveUrl);
                        if (bytes == null || bytes.Length == 0)
                        {
                            probeError = httpEx.Message;
                        }
                    }

                    if (bytes != null && bytes.Length >= 12)
                    {
                        var head = System.Text.Encoding.ASCII.GetString(bytes, 0, Math.Min(16, bytes.Length));
                        var looksWebP = head.StartsWith("RIFF", StringComparison.Ordinal) && head.Contains("WEBP");
                        if (looksWebP && !SupportsNativeWebP)
                        {
                            if (!string.IsNullOrWhiteSpace(_mediaProxyBaseUrl))
                            {
                                effectiveUrl = RewriteMediaProxyUrl("image", url);
                                bytes = await DownloadBytesAsync(effectiveUrl);
                            }
                            else
                            {
                                probeError = "實際圖片檔案為 WebP (RIFF/WEBP)，WP10 無法原生解碼且尚未設定轉檔代理。";
                                bytes = null;
                            }
                        }

                        if (bytes != null && bytes.Length > 0 && img != null)
                        {
                            using (var stream = new InMemoryRandomAccessStream())
                            {
                                await stream.WriteAsync(bytes.AsBuffer());
                                stream.Seek(0);
                                var bmp = new BitmapImage();
                                var keepOriginal = (imgSeg.IsSticker || imgSeg.Width > 0) && imgSeg.Width <= 240;
                                if (!keepOriginal) bmp.DecodePixelWidth = 240;
                                await bmp.SetSourceAsync(stream);
                                img.Tag = $"{baseToken}|manual";
                                img.Source = bmp;
                                img.Visibility = Visibility.Visible;
                                fallback.Visibility = Visibility.Collapsed;
                                return;
                            }
                        }
                    }
                    else if (probeError == null)
                    {
                        probeError = $"下載回傳內容過小或為空 ({bytes?.Length ?? 0} bytes)。";
                    }
                }
            }
            catch (Exception ex)
            {
                probeError = ex.Message;
            }

            fallback.Text = IsWebPImage(url, imgSeg) && !SupportsNativeWebP && string.IsNullOrWhiteSpace(_mediaProxyBaseUrl)
                ? $"🖼️ {label} (WebP 需轉檔代理 · 點擊重試)"
                : $"🖼️ {label} (載入失敗 · 點擊查看原因)";

            _imageErrorDetails.TryGetValue(baseToken, out var prevErr);
            var urlDisplay = string.IsNullOrWhiteSpace(effectiveUrl) ? (url ?? "(無 URL)") : effectiveUrl;
            if (urlDisplay.Length > 180) urlDisplay = urlDisplay.Substring(0, 180) + "…";

            var diag =
                $"訊息 ID: {msg.MessageId}\n" +
                $"檔名: {(string.IsNullOrEmpty(imgSeg.FileName) ? "(無)" : imgSeg.FileName)}\n" +
                $"ResourceId: {(string.IsNullOrEmpty(imgSeg.ResourceId) ? "(無)" : imgSeg.ResourceId)}\n" +
                $"代理狀態: {(string.IsNullOrWhiteSpace(_mediaProxyBaseUrl) ? "未啟用" : _mediaProxyBaseUrl)}\n" +
                $"先前錯誤: {(string.IsNullOrEmpty(prevErr) ? "(無)" : prevErr)}\n" +
                $"重試結果: {probeError ?? "解碼失敗"}\n" +
                $"URL: {urlDisplay}";

            var dlg = new MessageDialog(diag, "圖片載入除錯資訊");
            dlg.Commands.Add(new UICommand("複製資訊", _ =>
            {
                try
                {
                    var pkg = new DataPackage();
                    pkg.SetText(diag);
                    Clipboard.SetContent(pkg);
                }
                catch
                {
                }
            }));
            dlg.Commands.Add(new UICommand("關閉"));
            dlg.DefaultCommandIndex = 1;
            try { await dlg.ShowAsync(); } catch { }
        }

        private static bool HasOrderedMixedContent(UnifiedMessage msg)
        {
            if (msg == null || msg.SendState == MessageSendState.Recalled || msg.Segments == null || msg.Segments.Count < 2)
            {
                return false;
            }
            int imageCount = 0;
            bool seenImage = false;
            for (int i = 0; i < msg.Segments.Count; i++)
            {
                var seg = msg.Segments[i];
                if (seg is ImageSegment)
                {
                    imageCount++;
                    seenImage = true;
                    if (imageCount >= 2) return true;
                }
                else if (seenImage)
                {
                    if (seg is TextSegment t && !string.IsNullOrWhiteSpace(t.Text)) return true;
                    if (seg is MentionSegment || seg is MentionAllSegment) return true;
                }
            }
            return false;
        }

        private async Task BindBubbleImageAsync(Image img)
        {
            if (img == null) return;
            var fallback = FindSiblingFallback(img);
            var parentPanel = VisualTreeHelper.GetParent(img) as StackPanel;
            var orderedPanel = parentPanel?.Children.OfType<StackPanel>()
                .FirstOrDefault(sp => sp.Tag is string s && s.StartsWith("OrderedContentPanel", StringComparison.Ordinal));
            var staticBodyText = parentPanel?.Children.OfType<RichTextBlock>()
                .FirstOrDefault(rtb => string.Equals(rtb.Tag as string, "StaticBodyText", StringComparison.Ordinal));
            var msg = img.DataContext as UnifiedMessage;

            if (HasOrderedMixedContent(msg) && orderedPanel != null && _vm != null)
            {
                // Ordered dynamic rendering for multi-image or interleaved image/text messages
                if (staticBodyText != null) staticBodyText.Visibility = Visibility.Collapsed;
                img.Tag = null;
                img.Source = null;
                img.Visibility = Visibility.Collapsed;
                if (fallback != null) fallback.Visibility = Visibility.Collapsed;
                RenderOrderedContentPanel(orderedPanel, msg);
                return;
            }

            if (orderedPanel != null)
            {
                ClearOrderedContentPanel(orderedPanel);
                orderedPanel.Visibility = Visibility.Collapsed;
            }
            if (staticBodyText != null && msg != null)
            {
                staticBodyText.Visibility = !string.IsNullOrEmpty(SegmentPreviewFormatter.FormatBubbleBodyText(msg))
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            var allImgSegs = msg?.Segments?.OfType<ImageSegment>().ToList();
            var imgSeg = allImgSegs != null && allImgSegs.Count > 0 ? allImgSegs[0] : null;
            if (imgSeg == null || _vm == null)
            {
                img.Tag = null;
                img.Source = null;
                img.Visibility = Visibility.Collapsed;
                if (fallback != null) fallback.Visibility = Visibility.Collapsed;
                return;
            }

            var token = $"{msg.MessageId}|{imgSeg.ResourceId ?? imgSeg.Url ?? imgSeg.FileName}";
            if (string.Equals(img.Tag as string, token, StringComparison.Ordinal))
            {
                return;
            }

            img.Tag = token;
            if (fallback != null) fallback.Visibility = Visibility.Collapsed;
            ApplyAspectDimensions(img, imgSeg);
            img.Visibility = Visibility.Visible;

            await LoadSingleBubbleImageAsync(img, fallback, msg, imgSeg, token);
        }

        private static void ClearOrderedContentPanel(StackPanel orderedPanel)
        {
            for (int i = 0; i < orderedPanel.Children.Count; i++)
            {
                if (orderedPanel.Children[i] is StackPanel slot)
                {
                    for (int j = 0; j < slot.Children.Count; j++)
                    {
                        if (slot.Children[j] is Border b && b.Child is Image bi)
                        {
                            bi.Tag = null;
                            bi.Source = null;
                        }
                        else if (slot.Children[j] is Image directImg)
                        {
                            directImg.Tag = null;
                            directImg.Source = null;
                        }
                    }
                }
            }
            orderedPanel.Tag = "OrderedContentPanel";
            orderedPanel.Children.Clear();
        }

        private void RenderOrderedContentPanel(StackPanel orderedPanel, UnifiedMessage msg)
        {
            var sigParts = new System.Text.StringBuilder();
            sigParts.Append("OrderedContentPanel|").Append(msg.MessageId).Append('|').Append(msg.Segments.Count);
            for (int i = 0; i < msg.Segments.Count; i++)
            {
                if (msg.Segments[i] is ImageSegment iseg)
                {
                    sigParts.Append('|').Append(i).Append(':').Append(iseg.ResourceId ?? iseg.Url ?? iseg.FileName ?? string.Empty);
                }
            }
            var panelToken = sigParts.ToString();
            if (string.Equals(orderedPanel.Tag as string, panelToken, StringComparison.Ordinal))
            {
                return;
            }

            ClearOrderedContentPanel(orderedPanel);
            orderedPanel.Tag = panelToken;
            orderedPanel.Visibility = Visibility.Visible;

            var textBrush = msg.IsFromSelf
                ? new SolidColorBrush(Windows.UI.Colors.White)
                : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 30, 30, 34));
            var textBuf = new System.Text.StringBuilder();

            Action flushText = () =>
            {
                var content = textBuf.ToString().Trim();
                textBuf.Clear();
                if (string.IsNullOrEmpty(content)) return;
                var rtb = new RichTextBlock
                {
                    Margin = new Thickness(0, orderedPanel.Children.Count > 0 ? 4 : 0, 0, 0),
                    FontSize = 14,
                    Foreground = textBrush,
                    IsTextSelectionEnabled = false,
                    TextWrapping = TextWrapping.Wrap
                };
                Anna.UWP.Controls.LinkTextBinder.SetFormattedText(rtb, content);
                orderedPanel.Children.Add(rtb);
            };

            for (int i = 0; i < msg.Segments.Count; i++)
            {
                var seg = msg.Segments[i];
                if (seg is TextSegment t)
                {
                    textBuf.Append(t.Text);
                }
                else if (seg is MentionSegment m)
                {
                    textBuf.Append(!string.IsNullOrEmpty(m.DisplayName) ? $"@{m.DisplayName} " : $"@{m.UserId} ");
                }
                else if (seg is MentionAllSegment)
                {
                    textBuf.Append("@全體成員 ");
                }
                else if (seg is ImageSegment imgSeg)
                {
                    flushText();
                    var slot = new StackPanel
                    {
                        Margin = new Thickness(0, orderedPanel.Children.Count > 0 ? 4 : 0, 0, 0)
                    };
                    var itemImg = new Image
                    {
                        MaxWidth = 240,
                        MaxHeight = 240,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Stretch = Stretch.Uniform,
                        DataContext = msg
                    };
                    var itemFallback = new TextBlock
                    {
                        FontSize = 12,
                        Foreground = textBrush,
                        Opacity = 0.85,
                        Tag = "ImgFallback",
                        TextWrapping = TextWrapping.Wrap,
                        Visibility = Visibility.Collapsed,
                        DataContext = msg
                    };
                    var imgToken = $"{msg.MessageId}|ord{i}|{imgSeg.ResourceId ?? imgSeg.Url ?? imgSeg.FileName}";
                    itemImg.Tag = imgToken;
                    ApplyAspectDimensions(itemImg, imgSeg);

                    var capturedSeg = imgSeg;
                    var capturedMsg = msg;
                    var capturedToken = imgToken;
                    itemImg.Tapped += async (s1, ev) =>
                    {
                        ev.Handled = true;
                        var previewUrl = _vm?.TryGetCachedImageUrl(capturedSeg) ?? capturedSeg.Url;
                        if (string.IsNullOrEmpty(previewUrl) && _vm != null)
                        {
                            previewUrl = await _vm.ResolveImageUrlAsync(capturedSeg);
                        }
                        if (!string.IsNullOrEmpty(previewUrl))
                        {
                            OpenImagePreviewUrl(previewUrl, IsWebPImage(previewUrl, capturedSeg));
                        }
                    };
                    itemImg.ImageFailed += async (s2, ev) =>
                    {
                        await HandleOrderedImageFailedAsync(itemImg, itemFallback, capturedMsg, capturedSeg, ev?.ErrorMessage);
                    };
                    itemFallback.Tapped += async (s3, ev) =>
                    {
                        ev.Handled = true;
                        if (itemFallback.Text != null && itemFallback.Text.Contains("重試載入圖片中")) return;
                        itemFallback.Text = "🖼️ 重試載入圖片中...";
                        var retryToken = capturedToken + "|manual|" + Guid.NewGuid().ToString("N").Substring(0, 4);
                        itemImg.Tag = retryToken;
                        itemFallback.Visibility = Visibility.Collapsed;
                        itemImg.Visibility = Visibility.Visible;
                        await LoadSingleBubbleImageAsync(itemImg, itemFallback, capturedMsg, capturedSeg, retryToken, forceRefresh: true);
                    };

                    var rounded = new Border
                    {
                        CornerRadius = new CornerRadius(6),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Child = itemImg
                    };
                    slot.Children.Add(rounded);
                    slot.Children.Add(itemFallback);
                    orderedPanel.Children.Add(slot);

                    var _ = LoadSingleBubbleImageAsync(itemImg, itemFallback, msg, imgSeg, imgToken);
                }
            }
            flushText();
        }

        private async Task HandleOrderedImageFailedAsync(
            Image img,
            TextBlock fallback,
            UnifiedMessage msg,
            ImageSegment imgSeg,
            string errorMessage)
        {
            if (img == null || imgSeg == null || _vm == null) return;
            var currentTag = img.Tag as string ?? string.Empty;
            var baseToken = $"{msg.MessageId}|{imgSeg.ResourceId ?? imgSeg.Url ?? imgSeg.FileName}";
            var xamlError = string.IsNullOrWhiteSpace(errorMessage) ? "BitmapImage 解碼或網路失敗" : errorMessage;
            RecordImageError(baseToken, xamlError);

            if (!currentTag.EndsWith("|refreshed", StringComparison.Ordinal) &&
                !currentTag.EndsWith("|proxy", StringComparison.Ordinal))
            {
                var refreshedTag = currentTag + "|refreshed";
                img.Tag = refreshedTag;
                var freshUrl = await _vm.RefreshImageUrlAsync(msg, imgSeg);
                if (!string.Equals(img.Tag as string, refreshedTag, StringComparison.Ordinal)) return;
                if (!string.IsNullOrWhiteSpace(freshUrl))
                {
                    var useUrl = IsWebPImage(freshUrl, imgSeg) && !string.IsNullOrWhiteSpace(_mediaProxyBaseUrl)
                        ? RewriteMediaProxyUrl("image", freshUrl)
                        : freshUrl;
                    if (Uri.TryCreate(useUrl, UriKind.Absolute, out var freshUri))
                    {
                        try
                        {
                            var bmp = new BitmapImage();
                            var keepOriginal = (imgSeg.IsSticker || imgSeg.Width > 0) && imgSeg.Width <= 240;
                            if (!keepOriginal) bmp.DecodePixelWidth = 240;
                            bmp.UriSource = freshUri;
                            img.Source = bmp;
                            return;
                        }
                        catch (Exception ex)
                        {
                            RecordImageError(baseToken, $"{xamlError} | refresh: {ex.Message}");
                        }
                    }
                }
            }

            var cachedOrCurrentUrl = _vm.TryGetCachedImageUrl(imgSeg) ?? imgSeg.Url;
            if (!currentTag.EndsWith("|proxy", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(_mediaProxyBaseUrl) &&
                !string.IsNullOrWhiteSpace(cachedOrCurrentUrl))
            {
                var proxyTag = currentTag + "|proxy";
                img.Tag = proxyTag;
                var proxyUrl = RewriteMediaProxyUrl("image", cachedOrCurrentUrl);
                if (Uri.TryCreate(proxyUrl, UriKind.Absolute, out var proxyUri))
                {
                    try
                    {
                        var bmp = new BitmapImage { DecodePixelWidth = 240, UriSource = proxyUri };
                        img.Source = bmp;
                        return;
                    }
                    catch (Exception ex)
                    {
                        RecordImageError(baseToken, $"{xamlError} | proxy: {ex.Message}");
                    }
                }
            }

            ShowImageFallbackExplicit(img, fallback, imgSeg, IsWebPImage(cachedOrCurrentUrl, imgSeg) && !SupportsNativeWebP && string.IsNullOrWhiteSpace(_mediaProxyBaseUrl));
        }

        private static void ShowImageFallbackExplicit(Image img, TextBlock fallback, ImageSegment seg, bool isWebpUnsupported)
        {
            if (img != null)
            {
                img.Source = null;
                img.Visibility = Visibility.Collapsed;
            }
            if (fallback != null)
            {
                var label = !string.IsNullOrWhiteSpace(seg?.Summary) && seg.Summary != "[Image]" ? seg.Summary : "圖片";
                fallback.Text = isWebpUnsupported
                    ? $"🖼️ {label} (WebP 需轉檔代理 · 點擊重試)"
                    : $"🖼️ {label} (載入失敗 · 點擊重試)";
                fallback.Visibility = Visibility.Visible;
            }
        }

        private async Task LoadSingleBubbleImageAsync(
            Image img,
            TextBlock fallback,
            UnifiedMessage msg,
            ImageSegment imgSeg,
            string token,
            bool forceRefresh = false)
        {
            if (!string.IsNullOrEmpty(imgSeg.Base64Data) && string.IsNullOrEmpty(imgSeg.Url) && string.IsNullOrEmpty(imgSeg.ResourceId))
            {
                try
                {
                    var rawBytes = Convert.FromBase64String(imgSeg.Base64Data);
                    using (var stream = new InMemoryRandomAccessStream())
                    {
                        await stream.WriteAsync(rawBytes.AsBuffer());
                        stream.Seek(0);
                        var localBmp = new BitmapImage();
                        if (!(imgSeg.IsSticker || (imgSeg.Width > 0 && imgSeg.Width <= 240)))
                        {
                            localBmp.DecodePixelWidth = 240;
                        }
                        await localBmp.SetSourceAsync(stream);
                        if (string.Equals(img.Tag as string, token, StringComparison.Ordinal))
                        {
                            img.Source = localBmp;
                            return;
                        }
                    }
                }
                catch
                {
                }
            }

            var url = forceRefresh ? null : _vm.TryGetCachedImageUrl(imgSeg);
            if (string.IsNullOrEmpty(url))
            {
                img.Source = null;
                if (forceRefresh && !string.IsNullOrEmpty(msg.MessageId) && !msg.MessageId.StartsWith("local_", StringComparison.Ordinal))
                {
                    url = await _vm.RefreshImageUrlAsync(msg, imgSeg);
                }
                if (string.IsNullOrEmpty(url))
                {
                    url = await _vm.ResolveImageUrlAsync(imgSeg);
                }
                if (string.IsNullOrEmpty(url) && !string.IsNullOrEmpty(msg.MessageId) && !msg.MessageId.StartsWith("local_", StringComparison.Ordinal))
                {
                    url = await _vm.RefreshImageUrlAsync(msg, imgSeg);
                }
                if (!string.Equals(img.Tag as string, token, StringComparison.Ordinal))
                {
                    return;
                }
            }

            var isWebP = IsWebPImage(url, imgSeg);
            if (isWebP && !SupportsNativeWebP)
            {
                if (!string.IsNullOrWhiteSpace(_mediaProxyBaseUrl) && !string.IsNullOrWhiteSpace(url))
                {
                    url = RewriteMediaProxyUrl("image", url);
                }
                else
                {
                    ShowImageFallbackExplicit(img, fallback, imgSeg, isWebpUnsupported: true);
                    return;
                }
            }

            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                ShowImageFallbackExplicit(img, fallback, imgSeg, isWebpUnsupported: false);
                return;
            }

            try
            {
                var keepOriginalSize = (imgSeg.IsSticker || imgSeg.Width > 0) && imgSeg.Width <= 240;
                var cacheKey = $"{(keepOriginalSize ? "orig" : "240")}|{(_lowBandwidth ? "lb" : "hb")}|{url}";
                if (!forceRefresh && BubbleImageCache.TryGetValue(cacheKey, out var weak) && weak.TryGetTarget(out var cachedBmp))
                {
                    img.Source = cachedBmp;
                    return;
                }

                if (BubbleImageCache.Count >= 80)
                {
                    BubbleImageCache.Clear();
                }

                var bmp = new BitmapImage();
                if (!keepOriginalSize)
                {
                    bmp.DecodePixelWidth = 240;
                }
                if (_lowBandwidth && CanControlAutoPlay)
                {
                    bmp.AutoPlay = false;
                }
                bmp.UriSource = uri;
                BubbleImageCache[cacheKey] = new WeakReference<BitmapImage>(bmp);
                img.Source = bmp;
            }
            catch
            {
                ShowImageFallbackExplicit(img, fallback, imgSeg, isWebpUnsupported: isWebP);
            }
        }

        private async void ForwardCard_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
            var msg = (sender as FrameworkElement)?.DataContext as UnifiedMessage;
            var fwd = msg?.Segments?.OfType<ForwardSegment>().FirstOrDefault();
            if (fwd == null || _vm == null) return;
            if (string.IsNullOrEmpty(fwd.ForwardId) && (fwd.InlineMessages == null || fwd.InlineMessages.Count == 0)) return;

            if (ForwardDetailOverlay.Visibility == Visibility.Visible && ForwardDetailList.ItemsSource != null)
            {
                _forwardStack.Push(Tuple.Create(ForwardOverlayTitle.Text, ForwardDetailList.ItemsSource));
            }

            ForwardOverlayTitle.Text = !string.IsNullOrEmpty(fwd.Title) ? fwd.Title : "聊天記錄";
            ForwardDetailOverlay.Visibility = Visibility.Visible;
            ForwardDetailList.ItemsSource = null;
            var items = await _vm.GetForwardDetailsAsync(fwd);
            ForwardDetailList.ItemsSource = items;
        }

        private void CloseForwardOverlay_Click(object sender, RoutedEventArgs e)
        {
            if (_forwardStack.Count > 0)
            {
                var prev = _forwardStack.Pop();
                ForwardOverlayTitle.Text = prev.Item1;
                ForwardDetailList.ItemsSource = prev.Item2;
                return;
            }
            ForwardDetailOverlay.Visibility = Visibility.Collapsed;
            ForwardDetailList.ItemsSource = null;
        }

        private void AudioStatusBanner_Click(object sender, RoutedEventArgs e)
        {
            StopAudioPlayer();
            AudioStatusBanner.Visibility = Visibility.Collapsed;
        }

        private void ShowAudioStatus(string message)
        {
            AudioStatusText.Text = message;
            AudioStatusBanner.Visibility = Visibility.Visible;
        }

        private void EnsureAudioProgressTimer()
        {
            if (_audioProgressTimer != null) return;
            _audioProgressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _audioProgressTimer.Tick += OnAudioProgressTick;
        }

        private void OnAudioProgressTick(object sender, object e)
        {
            if (_activeAudioMessage == null)
            {
                _audioProgressTimer?.Stop();
                return;
            }

            if (AudioPlayer.CurrentState != MediaElementState.Playing &&
                AudioPlayer.CurrentState != MediaElementState.Buffering &&
                AudioPlayer.CurrentState != MediaElementState.Opening)
            {
                return;
            }

            if (AudioPlayer.NaturalDuration.HasTimeSpan)
            {
                var total = AudioPlayer.NaturalDuration.TimeSpan;
                var seg = _activeAudioMessage.Segments?.OfType<AudioSegment>().FirstOrDefault();
                if (seg != null && seg.DurationSeconds <= 0 && total.TotalSeconds >= 1.0)
                {
                    seg.DurationSeconds = (int)Math.Ceiling(total.TotalSeconds);
                }

                var remaining = Math.Max(0, (int)Math.Ceiling((total - AudioPlayer.Position).TotalSeconds));
                _activeAudioMessage.UpdateAudioPlaybackState(true, remaining);
            }
        }

        private async void AudioBubble_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
            var msg = (sender as FrameworkElement)?.DataContext as UnifiedMessage;
            var audio = msg?.Segments?.OfType<AudioSegment>().FirstOrDefault();
            if (audio == null || _vm == null) return;

            if (ReferenceEquals(_activeAudioMessage, msg) && !string.IsNullOrEmpty(_playingAudioUrl))
            {
                if (AudioPlayer.CurrentState == MediaElementState.Playing)
                {
                    AudioPlayer.Pause();
                    _audioProgressTimer?.Stop();
                    var rem = AudioPlayer.NaturalDuration.HasTimeSpan
                        ? Math.Max(0, (int)Math.Ceiling((AudioPlayer.NaturalDuration.TimeSpan - AudioPlayer.Position).TotalSeconds))
                        : (int?)null;
                    msg.UpdateAudioPlaybackState(false, rem);
                    return;
                }
                if (AudioPlayer.CurrentState == MediaElementState.Paused)
                {
                    AudioPlayer.Play();
                    EnsureAudioProgressTimer();
                    _audioProgressTimer.Start();
                    var rem = AudioPlayer.NaturalDuration.HasTimeSpan
                        ? Math.Max(0, (int)Math.Ceiling((AudioPlayer.NaturalDuration.TimeSpan - AudioPlayer.Position).TotalSeconds))
                        : (int?)null;
                    msg.UpdateAudioPlaybackState(true, rem);
                    return;
                }
            }

            StopAudioPlayer();
            _activeAudioMessage = msg;
            msg.UpdateAudioPlaybackState(false, null, "載入...");

            var url = await _vm.ResolveAudioUrlAsync(msg, audio);
            if (string.IsNullOrWhiteSpace(url))
            {
                msg.UpdateAudioPlaybackState(false, null, null);
                ShowAudioStatus("語音連結無效或無法取得");
                return;
            }

            try
            {
                byte[] bytes;
                if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("base64://", StringComparison.OrdinalIgnoreCase))
                {
                    var b64 = url.StartsWith("base64://", StringComparison.OrdinalIgnoreCase)
                        ? url.Substring("base64://".Length)
                        : url.Substring(url.IndexOf("base64,", StringComparison.OrdinalIgnoreCase) + 7);
                    bytes = Convert.FromBase64String(b64);
                }
                else
                {
                    var targetUrl = !string.IsNullOrWhiteSpace(_mediaProxyBaseUrl)
                        ? RewriteMediaProxyUrl("audio", url, msg, audio.ResourceId)
                        : url;
                    bytes = await DownloadBytesAsync(targetUrl);
                }

                if (bytes == null || bytes.Length < 4)
                {
                    msg.UpdateAudioPlaybackState(false, null, null);
                    ShowAudioStatus("語音檔案下載為空");
                    return;
                }

                var headerAscii = System.Text.Encoding.ASCII.GetString(bytes, 0, Math.Min(12, bytes.Length));
                if (headerAscii.Contains("#!SILK"))
                {
                    msg.UpdateAudioPlaybackState(false, null, null);
                    ShowAudioStatus("此語音為騰訊 SILK 格式，WP 需於設定開啟 FFmpeg 代理");
                    return;
                }

                var ext = ".mp3";
                var mime = "audio/mpeg";
                if (headerAscii.StartsWith("#!AMR", StringComparison.Ordinal))
                {
                    ext = ".amr";
                    mime = "audio/amr";
                }
                else if (headerAscii.StartsWith("RIFF", StringComparison.Ordinal))
                {
                    ext = ".wav";
                    mime = "audio/wav";
                }
                else if (headerAscii.StartsWith("OggS", StringComparison.Ordinal))
                {
                    ext = ".ogg";
                    mime = "audio/ogg";
                }
                else if (headerAscii.Contains("ftyp"))
                {
                    ext = ".m4a";
                    mime = "audio/mp4";
                }

                _tempAudioFile = await ApplicationData.Current.TemporaryFolder.CreateFileAsync(
                    $"anna_voice_{Guid.NewGuid():N}{ext}",
                    CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteBytesAsync(_tempAudioFile, bytes);
                _audioStream = await _tempAudioFile.OpenAsync(FileAccessMode.Read);
                _playingAudioUrl = url;
                AudioPlayer.SetSource(_audioStream, mime);
                AudioPlayer.Play();
                EnsureAudioProgressTimer();
                _audioProgressTimer.Start();
                msg.UpdateAudioPlaybackState(true, audio.DurationSeconds > 0 ? audio.DurationSeconds : (int?)null);
                AudioStatusBanner.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                msg.UpdateAudioPlaybackState(false, null, null);
                ShowAudioStatus($"語音播放失敗: {ex.Message}");
            }
        }

        private void AudioPlayer_MediaEnded(object sender, RoutedEventArgs e)
        {
            StopAudioPlayer();
            AudioStatusBanner.Visibility = Visibility.Collapsed;
        }

        private void AudioPlayer_MediaFailed(object sender, ExceptionRoutedEventArgs e)
        {
            var err = e?.ErrorMessage;
            StopAudioPlayer();
            ShowAudioStatus(string.IsNullOrWhiteSpace(err) ? "語音解碼失敗 (不支援的格式)" : $"語音失敗: {err}");
        }

        private void StopAudioPlayer()
        {
            _audioProgressTimer?.Stop();
            if (_activeAudioMessage != null)
            {
                _activeAudioMessage.UpdateAudioPlaybackState(false, null, null);
                _activeAudioMessage = null;
            }
            try
            {
                AudioPlayer.Stop();
                AudioPlayer.Source = null;
            }
            catch
            {
            }
            var oldStream = _audioStream;
            _audioStream = null;
            if (oldStream != null)
            {
                try { oldStream.Dispose(); } catch { }
            }
            _playingAudioUrl = null;
            var oldAudio = _tempAudioFile;
            _tempAudioFile = null;
            var _ = CleanupTempFileAsync(oldAudio);
        }

        private async void VideoBubble_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
            var msg = (sender as FrameworkElement)?.DataContext as UnifiedMessage;
            var video = msg?.Segments?.OfType<VideoSegment>().FirstOrDefault();
            if (video == null || _vm == null) return;

            var url = await _vm.ResolveMediaSegmentUrlAsync(video.Url, video.ResourceId);
            OpenVideoPreviewUrl(url, msg, video, isRetry: false);
        }

        private void OpenVideoPreviewUrl(string url, UnifiedMessage msg = null, VideoSegment video = null, bool isRetry = false)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;

            StopAudioPlayer();
            CancelVideoTranscode();
            _currentVideoRawUrl = url;
            _currentVideoMessage = msg;
            _currentVideoSegment = video;
            _videoRetryAttempted = isRetry;
            VideoPreviewOverlay.Visibility = Visibility.Visible;

            if (!string.IsNullOrWhiteSpace(_mediaProxyBaseUrl))
            {
                VideoOverlayStatus.Text = isRetry ? "重新轉碼串流中 (H.264)..." : "代理轉碼串流中 (H.264)...";
                VideoTranscodeBtn.Visibility = Visibility.Collapsed;
                if (Uri.TryCreate(RewriteMediaProxyUrl("video", url, msg, video?.ResourceId), UriKind.Absolute, out var proxyUri))
                {
                    uri = proxyUri;
                }
            }
            else
            {
                VideoOverlayStatus.Text = "影片播放 (卡頓時請點右側轉碼)";
                VideoTranscodeBtn.Visibility = Visibility.Visible;
                VideoTranscodeBtn.IsEnabled = true;
            }

            VideoPlayer.Source = uri;
            VideoPlayer.Play();
        }

        private async void VideoTranscodeBtn_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_currentVideoRawUrl)) return;

            CancelVideoTranscode();
            var cts = new CancellationTokenSource();
            _videoTranscodeCts = cts;
            VideoTranscodeBtn.IsEnabled = false;

            StorageFile rawInFile = null;
            try
            {
                VideoPlayer.Stop();
                VideoPlayer.Source = null;
                VideoOverlayStatus.Text = "下載原始影片中...";

                var rawBytes = await DownloadBytesAsync(_currentVideoRawUrl, cts.Token);
                cts.Token.ThrowIfCancellationRequested();

                rawInFile = await ApplicationData.Current.TemporaryFolder.CreateFileAsync(
                    $"anna_vin_{Guid.NewGuid():N}.mp4",
                    CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteBytesAsync(rawInFile, rawBytes);
                cts.Token.ThrowIfCancellationRequested();

                await CleanupTempFileAsync(_tempVideoFile);
                _tempVideoFile = await ApplicationData.Current.TemporaryFolder.CreateFileAsync(
                    $"anna_vout_{Guid.NewGuid():N}.mp4",
                    CreationCollisionOption.ReplaceExisting);

                VideoOverlayStatus.Text = "準備 H.264 轉碼...";
                var transcoder = new MediaTranscoder
                {
                    HardwareAccelerationEnabled = true
                };
                var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Wvga);
                var prep = await transcoder.PrepareFileTranscodeAsync(rawInFile, _tempVideoFile, profile);
                if (!prep.CanTranscode)
                {
                    transcoder.HardwareAccelerationEnabled = false;
                    prep = await transcoder.PrepareFileTranscodeAsync(rawInFile, _tempVideoFile, profile);
                }
                if (!prep.CanTranscode)
                {
                    VideoOverlayStatus.Text = prep.FailureReason == TranscodeFailureReason.CodecNotFound
                        ? "手機缺乏此影片(HEVC)解碼器，請使用後端轉碼代理"
                        : $"無法轉碼: {prep.FailureReason}";
                    return;
                }

                var transcodeOp = prep.TranscodeAsync();
                transcodeOp.Progress = (info, percent) =>
                {
                    var _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        if (!cts.IsCancellationRequested)
                        {
                            VideoOverlayStatus.Text = $"H.264 轉碼中 {(int)percent}%...";
                        }
                    });
                };

                using (cts.Token.Register(() => transcodeOp.Cancel()))
                {
                    await transcodeOp;
                }

                cts.Token.ThrowIfCancellationRequested();
                VideoOverlayStatus.Text = "播放 H.264 相容影片";
                VideoPlayer.Source = new Uri($"ms-appdata:///temp/{_tempVideoFile.Name}");
                VideoPlayer.Play();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                VideoOverlayStatus.Text = $"轉碼失敗: {ex.Message}";
            }
            finally
            {
                VideoTranscodeBtn.IsEnabled = true;
                var _ = CleanupTempFileAsync(rawInFile);
            }
        }

        private void VideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
        {
            VideoOverlayStatus.Text = !string.IsNullOrWhiteSpace(_mediaProxyBaseUrl)
                ? "播放中 (H.264 代理)"
                : "影片播放中";
        }

        private void VideoPlayer_CurrentStateChanged(object sender, RoutedEventArgs e)
        {
            switch (VideoPlayer.CurrentState)
            {
                case MediaElementState.Opening:
                    VideoOverlayStatus.Text = !string.IsNullOrWhiteSpace(_mediaProxyBaseUrl)
                        ? "代理轉碼串流中 (H.264)..."
                        : "開啟影片中...";
                    break;
                case MediaElementState.Buffering:
                    VideoOverlayStatus.Text = "緩衝中...";
                    break;
                case MediaElementState.Playing:
                    VideoOverlayStatus.Text = !string.IsNullOrWhiteSpace(_mediaProxyBaseUrl)
                        ? "播放中 (H.264 代理)"
                        : "影片播放中";
                    break;
            }
        }

        private async void VideoPlayer_MediaFailed(object sender, ExceptionRoutedEventArgs e)
        {
            if (!_videoRetryAttempted && _vm != null && _currentVideoMessage != null && _currentVideoSegment != null)
            {
                _videoRetryAttempted = true;
                VideoOverlayStatus.Text = "影片連結可能已過期，重新取得中...";
                var prevUrl = _currentVideoRawUrl;
                try
                {
                    var freshUrl = await _vm.RefreshVideoUrlAsync(_currentVideoMessage, _currentVideoSegment);
                    if (!string.IsNullOrWhiteSpace(freshUrl) && !string.Equals(freshUrl, prevUrl, StringComparison.Ordinal))
                    {
                        OpenVideoPreviewUrl(freshUrl, _currentVideoMessage, _currentVideoSegment, isRetry: true);
                        return;
                    }
                }
                catch
                {
                }
            }

            if (!string.IsNullOrWhiteSpace(_mediaProxyBaseUrl))
            {
                var detail = string.IsNullOrWhiteSpace(e?.ErrorMessage) ? "不支援的格式或連結已過期" : e.ErrorMessage;
                VideoOverlayStatus.Text = $"代理播放失敗: {detail}";
            }
            else
            {
                VideoOverlayStatus.Text = "播放器不支援此編碼，請點右側 H.264 轉碼";
            }
        }

        private void CancelVideoTranscode()
        {
            var cts = Interlocked.Exchange(ref _videoTranscodeCts, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
            }
        }

        private static async Task CleanupTempFileAsync(StorageFile file)
        {
            if (file == null) return;
            try { await file.DeleteAsync(); } catch { }
        }

        private void CloseVideoOverlay_Click(object sender, RoutedEventArgs e) => CloseVideoPlayer();

        private void CloseVideoPlayer()
        {
            CancelVideoTranscode();
            VideoPreviewOverlay.Visibility = Visibility.Collapsed;
            try
            {
                VideoPlayer.Stop();
                VideoPlayer.Source = null;
            }
            catch
            {
            }
            _currentVideoRawUrl = null;
            _currentVideoMessage = null;
            _currentVideoSegment = null;
            _videoRetryAttempted = false;
            var oldVideo = _tempVideoFile;
            _tempVideoFile = null;
            var _ = CleanupTempFileAsync(oldVideo);
        }

        private async void BubbleImage_Tapped(object sender, TappedRoutedEventArgs e)
        {
            var img = sender as Image;
            var msg = img?.DataContext as UnifiedMessage;
            var imgSeg = msg?.Segments?.OfType<ImageSegment>().FirstOrDefault();
            if (imgSeg == null || _vm == null) return;

            var url = await _vm.ResolveImageUrlAsync(imgSeg);
            if (string.IsNullOrWhiteSpace(url) && !string.IsNullOrEmpty(msg.MessageId) && !msg.MessageId.StartsWith("local_", StringComparison.Ordinal))
            {
                url = await _vm.RefreshImageUrlAsync(msg, imgSeg);
            }
            if (!string.IsNullOrWhiteSpace(url))
            {
                OpenImagePreviewUrl(url, IsWebPImage(url, imgSeg));
                return;
            }
            if (!string.IsNullOrWhiteSpace(imgSeg.Base64Data))
            {
                await OpenImagePreviewBase64Async(imgSeg.Base64Data);
            }
        }

        private async Task OpenImagePreviewBase64Async(string base64)
        {
            try
            {
                var bytes = Convert.FromBase64String(base64);
                using (var stream = new InMemoryRandomAccessStream())
                {
                    await stream.WriteAsync(bytes.AsBuffer());
                    stream.Seek(0);
                    var bmp = new BitmapImage();
                    await bmp.SetSourceAsync(stream);
                    SyncPreviewImageBounds();
                    PreviewFullImage.Source = bmp;
                    PreviewZoomLabel.Text = "1.0x";
                    ImagePreviewOverlay.Visibility = Visibility.Visible;
                    var _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
                    {
                        SyncPreviewImageBounds();
                        PreviewZoomScrollViewer.ChangeView(0, 0, 1.0f, true);
                    });
                }
            }
            catch
            {
            }
        }

        private void OpenImagePreviewUrl(string url, bool isWebP)
        {
            if (!string.IsNullOrWhiteSpace(url) && isWebP && !SupportsNativeWebP && !string.IsNullOrWhiteSpace(_mediaProxyBaseUrl))
            {
                url = RewriteMediaProxyUrl("image", url);
            }
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;

            SyncPreviewImageBounds();
            PreviewFullImage.Source = new BitmapImage(uri);
            PreviewZoomLabel.Text = "1.0x";
            ImagePreviewOverlay.Visibility = Visibility.Visible;
            var _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
            {
                SyncPreviewImageBounds();
                PreviewZoomScrollViewer.ChangeView(0, 0, 1.0f, true);
            });
        }

        private void SyncPreviewImageBounds()
        {
            var w = PreviewZoomScrollViewer.ViewportWidth;
            var h = PreviewZoomScrollViewer.ViewportHeight;
            if (w <= 0) w = Window.Current?.Bounds.Width ?? 0;
            if (h <= 0) h = Math.Max(200, (Window.Current?.Bounds.Height ?? 0) - 64);
            if (w > 0 && h > 0)
            {
                PreviewImageHost.Width = w;
                PreviewImageHost.Height = h;
                PreviewFullImage.MaxWidth = w;
                PreviewFullImage.MaxHeight = h;
            }
        }

        private void PreviewZoomScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            SyncPreviewImageBounds();
        }

        private void PreviewZoomScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            PreviewZoomLabel.Text = $"{PreviewZoomScrollViewer.ZoomFactor:F1}x";
        }

        private void PreviewZoomIn_Click(object sender, RoutedEventArgs e)
        {
            var next = Math.Min(5.0f, PreviewZoomScrollViewer.ZoomFactor * 1.4f);
            PreviewZoomScrollViewer.ChangeView(null, null, next, false);
        }

        private void PreviewZoomOut_Click(object sender, RoutedEventArgs e)
        {
            var next = Math.Max(1.0f, PreviewZoomScrollViewer.ZoomFactor / 1.4f);
            PreviewZoomScrollViewer.ChangeView(null, null, next, false);
        }

        private void PreviewZoomReset_Click(object sender, RoutedEventArgs e)
        {
            PreviewZoomScrollViewer.ChangeView(0, 0, 1.0f, false);
        }

        private void PreviewFullImage_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            if (PreviewZoomScrollViewer.ZoomFactor > 1.15f)
            {
                PreviewZoomScrollViewer.ChangeView(0, 0, 1.0f, false);
            }
            else
            {
                PreviewZoomScrollViewer.ChangeView(null, null, 2.4f, false);
            }
        }

        private void CloseImagePreview()
        {
            ImagePreviewOverlay.Visibility = Visibility.Collapsed;
            PreviewFullImage.Source = null;
        }

        private void CloseImagePreview_Click(object sender, RoutedEventArgs e) => CloseImagePreview();

        private void CloseTextPreview_Click(object sender, RoutedEventArgs e)
        {
            TextPreviewOverlay.Visibility = Visibility.Collapsed;
            TextPreviewBody.Text = string.Empty;
        }

        private void StickerGrid_Loaded(object sender, RoutedEventArgs e)
        {
            EnsureStickerScrollHooked();
        }

        private void EnsureStickerScrollHooked()
        {
            if (_stickerScrollViewer == null)
            {
                _stickerScrollViewer = FindDescendant<ScrollViewer>(StickerGrid);
                if (_stickerScrollViewer != null)
                {
                    _stickerScrollViewer.ViewChanged += OnStickerScrollChanged;
                }
            }
        }

        private void OnStickerScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            if (_stickerScrollViewer == null || _vm == null || !_vm.HasMoreStickers) return;
            var remaining = _stickerScrollViewer.ScrollableHeight - _stickerScrollViewer.VerticalOffset;
            if (remaining <= 100.0)
            {
                _vm.LoadMoreStickers();
            }
        }

        private async void StickerBtn_Click(object sender, RoutedEventArgs e)
        {
            if (StickerPickerPanel.Visibility == Visibility.Visible)
            {
                StickerPickerPanel.Visibility = Visibility.Collapsed;
                _vm?.TrimStickersOnClose();
                return;
            }

            StickerPickerPanel.Visibility = Visibility.Visible;
            await ApplyEmojiTabAsync();
        }

        private async void TabQqFaces_Click(object sender, RoutedEventArgs e)
        {
            _useQqFaceTab = true;
            await ApplyEmojiTabAsync();
        }

        private async void TabCustomStickers_Click(object sender, RoutedEventArgs e)
        {
            _useQqFaceTab = false;
            await ApplyEmojiTabAsync();
        }

        private async Task ApplyEmojiTabAsync()
        {
            var showQqFaces = _useQqFaceTab || _vm == null || !_vm.SupportsCustomStickers;
            SystemFaceGrid.Visibility = showQqFaces ? Visibility.Visible : Visibility.Collapsed;
            StickerGrid.Visibility = showQqFaces ? Visibility.Collapsed : Visibility.Visible;
            StickerCountLabel.Visibility = showQqFaces ? Visibility.Collapsed : Visibility.Visible;
            LoadMoreStickersBtn.Visibility = (!showQqFaces && _vm != null && _vm.HasMoreStickers) ? Visibility.Visible : Visibility.Collapsed;

            var accent = Application.Current.Resources["AnnaAccentBrush"] as Brush;
            TabQqFacesBtn.Background = showQqFaces ? accent : new SolidColorBrush(Windows.UI.Colors.Transparent);
            TabQqFacesBtn.Foreground = showQqFaces ? new SolidColorBrush(Windows.UI.Colors.White) : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 51, 51, 51));
            TabCustomStickersBtn.Background = !showQqFaces ? accent : new SolidColorBrush(Windows.UI.Colors.Transparent);
            TabCustomStickersBtn.Foreground = !showQqFaces ? new SolidColorBrush(Windows.UI.Colors.White) : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 51, 51, 51));

            if (!showQqFaces && _vm != null)
            {
                var _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, EnsureStickerScrollHooked);
                try
                {
                    await _vm.LoadStickersCommand.ExecuteAsync();
                    LoadMoreStickersBtn.Visibility = _vm.HasMoreStickers ? Visibility.Visible : Visibility.Collapsed;
                    var __ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, EnsureStickerScrollHooked);
                }
                catch
                {
                }
            }
        }

        private async void SystemFaceGrid_ItemClick(object sender, ItemClickEventArgs e)
        {
            var item = e.ClickedItem as QqFaceItem;
            if (item == null || _vm == null) return;
            StickerPickerPanel.Visibility = Visibility.Collapsed;
            try
            {
                await _vm.SendFaceAsync(item.Id);
            }
            catch
            {
            }
        }

        private void FaceIcon_Loaded(object sender, RoutedEventArgs e) => BindFaceIcon(sender as Image);
        private void FaceIcon_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args) => BindFaceIcon(sender as Image);

        private static void BindFaceIcon(Image img)
        {
            if (img == null) return;
            var url = (img.DataContext as FaceSegment)?.ImageUrl ?? (img.DataContext as QqFaceItem)?.ImageUrl;
            var panel = VisualTreeHelper.GetParent(img) as Panel;
            var fallback = panel?.Children.OfType<TextBlock>().FirstOrDefault(tb => string.Equals(tb.Tag as string, "FaceFallback", StringComparison.Ordinal));

            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                img.Tag = null;
                img.Source = null;
                img.Visibility = Visibility.Collapsed;
                if (fallback != null) fallback.Visibility = Visibility.Visible;
                return;
            }

            if (string.Equals(img.Tag as string, url, StringComparison.Ordinal))
            {
                return;
            }

            img.Tag = url;
            img.Visibility = Visibility.Visible;
            if (fallback != null) fallback.Visibility = Visibility.Collapsed;

            try
            {
                var key = $"face|64|{url}";
                if (BubbleImageCache.TryGetValue(key, out var weak) && weak.TryGetTarget(out var cached))
                {
                    img.Source = cached;
                    return;
                }
                if (BubbleImageCache.Count >= 80) BubbleImageCache.Clear();

                var bmp = new BitmapImage { DecodePixelWidth = 64 };
                if (CanControlAutoPlay)
                {
                    try { bmp.AutoPlay = false; } catch { }
                }
                bmp.UriSource = uri;
                BubbleImageCache[key] = new WeakReference<BitmapImage>(bmp);
                img.Source = bmp;
            }
            catch
            {
                img.Source = null;
                img.Visibility = Visibility.Collapsed;
                if (fallback != null) fallback.Visibility = Visibility.Visible;
            }
        }

        private void FaceIcon_ImageFailed(object sender, ExceptionRoutedEventArgs e)
        {
            var img = sender as Image;
            if (img == null) return;
            img.Source = null;
            img.Visibility = Visibility.Collapsed;
            var panel = VisualTreeHelper.GetParent(img) as Panel;
            var fallback = panel?.Children.OfType<TextBlock>().FirstOrDefault(tb => string.Equals(tb.Tag as string, "FaceFallback", StringComparison.Ordinal));
            if (fallback != null) fallback.Visibility = Visibility.Visible;
        }

        private void StickerThumb_Loaded(object sender, RoutedEventArgs e)
        {
            BindStickerThumb(sender as Image);
        }

        private void StickerThumb_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
        {
            BindStickerThumb(sender as Image);
        }

        private static void BindStickerThumb(Image img)
        {
            if (img == null) return;
            var url = img.DataContext as string;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                img.Tag = null;
                img.Source = null;
                return;
            }

            if (string.Equals(img.Tag as string, url, StringComparison.Ordinal))
            {
                return;
            }

            img.Tag = url;
            try
            {
                var bmp = new BitmapImage
                {
                    DecodePixelWidth = 72
                };
                if (CanControlAutoPlay)
                {
                    try { bmp.AutoPlay = false; } catch { }
                }
                bmp.UriSource = uri;
                img.Source = bmp;
            }
            catch
            {
                img.Source = null;
            }
        }

        private async void StickerGrid_ItemClick(object sender, ItemClickEventArgs e)
        {
            var url = e.ClickedItem as string;
            if (string.IsNullOrWhiteSpace(url) || _vm == null) return;
            StickerPickerPanel.Visibility = Visibility.Collapsed;
            _vm.TrimStickersOnClose();
            try
            {
                await _vm.SendImageUrlAsync(url, isSticker: true);
            }
            catch
            {
            }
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

        private void OnStorePreferencesApplied(object sender, Anna.Core.Abstractions.AppPreferences prefs)
        {
            if (prefs == null) return;
            var _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                _lowBandwidth = prefs.LowBandwidthMode;
                var store = UwpAppServices.Current?.SessionStore;
                var hubMediaProxy = store != null && store.IsHubMode && !string.IsNullOrEmpty(store.EffectiveMediaProxyUrl);
                _mediaProxyBaseUrl = hubMediaProxy
                    ? store.EffectiveMediaProxyUrl
                    : prefs.MediaTranscodeProxyUrl;
                _isHubMediaAuthEnabled = hubMediaProxy;
                _hubMediaAccessToken = hubMediaProxy ? store.ActiveProfile?.AccessToken : null;
                InputBox.EnterToSend = prefs.EnterToSend;
            });
        }

        private async void InputBox_SendRequested(object sender, EventArgs e)
        {
            await SendInputKeepingKeyboardAsync();
        }

        private async void InputBox_Paste(object sender, TextControlPasteEventArgs e)
        {
            if (_vm == null) return;
            try
            {
                var content = Clipboard.GetContent();
                if (content == null) return;

                byte[] bytes = null;
                if (content.Contains(StandardDataFormats.Bitmap))
                {
                    e.Handled = true;
                    var bmpRef = await content.GetBitmapAsync();
                    using (var stream = await bmpRef.OpenReadAsync())
                    {
                        try
                        {
                            var decoder = await BitmapDecoder.CreateAsync(stream);
                            using (var softBmp = await decoder.GetSoftwareBitmapAsync())
                            using (var pngStream = new InMemoryRandomAccessStream())
                            {
                                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, pngStream);
                                encoder.SetSoftwareBitmap(softBmp);
                                await encoder.FlushAsync();
                                pngStream.Seek(0);
                                using (var ms = new MemoryStream())
                                {
                                    await pngStream.AsStreamForRead().CopyToAsync(ms);
                                    bytes = ms.ToArray();
                                }
                            }
                        }
                        catch
                        {
                            stream.Seek(0);
                            using (var ms = new MemoryStream())
                            {
                                await stream.AsStreamForRead().CopyToAsync(ms);
                                bytes = ms.ToArray();
                            }
                        }
                    }
                }
                else if (content.Contains(StandardDataFormats.StorageItems))
                {
                    var items = await content.GetStorageItemsAsync();
                    var imgFile = items?.OfType<StorageFile>().FirstOrDefault(f =>
                    {
                        var ext = (f.FileType ?? string.Empty).ToLowerInvariant();
                        return ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".gif" || ext == ".webp" || ext == ".bmp";
                    });
                    if (imgFile != null)
                    {
                        e.Handled = true;
                        using (var stream = await imgFile.OpenReadAsync())
                        using (var ms = new MemoryStream())
                        {
                            await stream.AsStreamForRead().CopyToAsync(ms);
                            bytes = ms.ToArray();
                        }
                    }
                }

                if (bytes == null || bytes.Length == 0) return;

                var preview = new BitmapImage();
                using (var mem = new InMemoryRandomAccessStream())
                using (var writer = new DataWriter(mem.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(bytes);
                    await writer.StoreAsync();
                    mem.Seek(0);
                    await preview.SetSourceAsync(mem);
                }

                var dialog = new ContentDialog
                {
                    Title = "發送剪貼簿圖片",
                    Content = new Image
                    {
                        Source = preview,
                        MaxWidth = 320,
                        MaxHeight = 320,
                        Stretch = Stretch.Uniform
                    },
                    PrimaryButtonText = "發送",
                    SecondaryButtonText = "取消"
                };

                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    await _vm.SendImageAsync(Convert.ToBase64String(bytes));
                }
            }
            catch
            {
                // Ignore clipboard errors (e.g., locked clipboard or non-image content)
            }
        }

        private async void SendBtn_Click(object sender, RoutedEventArgs e)
        {
            await SendInputKeepingKeyboardAsync();
        }

        private async Task SendInputKeepingKeyboardAsync()
        {
            if (_vm == null || !_vm.CanSendText) return;
            await _vm.SendTextAsync();
            InputBox.Focus(FocusState.Programmatic);
        }

        private void MessageBubble_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            var element = sender as FrameworkElement;
            if (element != null)
            {
                FlyoutBase.ShowAttachedFlyout(element);
            }
        }

        private void ReplyMenu_Click(object sender, RoutedEventArgs e)
        {
            var msg = (sender as FrameworkElement)?.DataContext as UnifiedMessage;
            if (msg != null && _vm != null) _vm.ReplyTarget = msg;
        }

        private void CopyMenu_Click(object sender, RoutedEventArgs e)
        {
            var msg = (sender as FrameworkElement)?.DataContext as UnifiedMessage;
            if (msg == null) return;
            var pkg = new DataPackage();
            pkg.SetText(msg.GetPreviewText());
            Clipboard.SetContent(pkg);
        }

        private async void RecallMenu_Click(object sender, RoutedEventArgs e)
        {
            var msg = (sender as FrameworkElement)?.DataContext as UnifiedMessage;
            if (msg != null && _vm != null)
            {
                await _vm.RecallCommand.ExecuteAsync(msg);
            }
        }

        private async void FileCard_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
            var msg = (sender as FrameworkElement)?.DataContext as UnifiedMessage;
            var fileSeg = msg?.Segments?.OfType<FileSegment>().FirstOrDefault();
            if (fileSeg == null || _vm == null) return;

            ShowAudioStatus($"📎 取得 {fileSeg.FileName} 連結...");
            try
            {
                var url = await _vm.ResolveFileUrlAsync(fileSeg);
                if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                {
                    ShowAudioStatus("無法取得檔案下載連結");
                    return;
                }

                var ext = Path.GetExtension(fileSeg.FileName ?? string.Empty).ToLowerInvariant();
                if (ext == ".jpg" || ext == ".jpeg" || ext == ".png" || ext == ".gif" || ext == ".bmp" || ext == ".webp")
                {
                    AudioStatusBanner.Visibility = Visibility.Collapsed;
                    OpenImagePreviewUrl(url, ext == ".webp");
                    return;
                }

                if (ext == ".mp4" || ext == ".mkv" || ext == ".mov" || ext == ".avi" || ext == ".wmv" || ext == ".flv" || ext == ".webm" || ext == ".ts" || ext == ".m4v")
                {
                    AudioStatusBanner.Visibility = Visibility.Collapsed;
                    OpenVideoPreviewUrl(url);
                    return;
                }

                if (ext == ".mp3" || ext == ".wav" || ext == ".m4a" || ext == ".amr" || ext == ".aac" || ext == ".ogg")
                {
                    var playUrl = !string.IsNullOrWhiteSpace(_mediaProxyBaseUrl) ? RewriteMediaProxyUrl("audio", url) : url;
                    var bytes = await DownloadBytesAsync(playUrl);
                    var mime = ext == ".amr" ? "audio/amr" : ext == ".wav" ? "audio/wav" : ext == ".ogg" ? "audio/ogg" : "audio/mpeg";
                    StopAudioPlayer();
                    _tempAudioFile = await ApplicationData.Current.TemporaryFolder.CreateFileAsync(
                        $"anna_file_aud_{Guid.NewGuid():N}{ext}",
                        CreationCollisionOption.ReplaceExisting);
                    await FileIO.WriteBytesAsync(_tempAudioFile, bytes);
                    _audioStream = await _tempAudioFile.OpenAsync(FileAccessMode.Read);
                    _playingAudioUrl = url;
                    AudioPlayer.SetSource(_audioStream, mime);
                    AudioPlayer.Play();
                    ShowAudioStatus($"🔊 播放 {fileSeg.FileName} 中 (點擊停止)");
                    return;
                }

                if ((ext == ".txt" || ext == ".log" || ext == ".md" || ext == ".json" || ext == ".xml" ||
                     ext == ".csv" || ext == ".ini" || ext == ".conf" || ext == ".yaml" || ext == ".yml" ||
                     ext == ".cs" || ext == ".py" || ext == ".js" || ext == ".html") &&
                    (fileSeg.FileSizeBytes <= 0 || fileSeg.FileSizeBytes <= 1024 * 1024))
                {
                    var textBytes = await DownloadBytesAsync(url);
                    var decoded = System.Text.Encoding.UTF8.GetString(textBytes);
                    AudioStatusBanner.Visibility = Visibility.Collapsed;
                    TextPreviewTitle.Text = fileSeg.FileName;
                    TextPreviewBody.Text = decoded;
                    TextPreviewOverlay.Visibility = Visibility.Visible;
                    return;
                }

                AudioStatusBanner.Visibility = Visibility.Collapsed;
                await Launcher.LaunchUriAsync(uri);
            }
            catch (Exception ex)
            {
                ShowAudioStatus($"開啟檔案失敗: {ex.Message}");
            }
        }

        private async void CameraCapture_Click(object sender, RoutedEventArgs e)
        {
            AttachFlyout.Hide();
            try
            {
                var captureUi = new CameraCaptureUI();
                captureUi.PhotoSettings.Format = CameraCaptureUIPhotoFormat.Jpeg;
                captureUi.PhotoSettings.MaxResolution = CameraCaptureUIMaxPhotoResolution.MediumXga;
                var file = await captureUi.CaptureFileAsync(CameraCaptureUIMode.Photo);
                if (file == null) return;

                byte[] bytes;
                try
                {
                    bytes = await ReadAndResizeImageBytesAsync(file, maxDimension: 1280);
                }
                finally
                {
                    try { await file.DeleteAsync(StorageDeleteOption.PermanentDelete); } catch { }
                }

                await ShowPhotoConfirmOverlayAsync(bytes);
            }
            catch (Exception ex)
            {
                ShowAudioStatus($"無法開啟相機: {ex.Message}");
            }
        }

        private async void PickImage_Click(object sender, RoutedEventArgs e)
        {
            AttachFlyout.Hide();
            try
            {
                var picker = new FileOpenPicker
                {
                    SuggestedStartLocation = PickerLocationId.PicturesLibrary
                };
                picker.FileTypeFilter.Add(".jpg");
                picker.FileTypeFilter.Add(".jpeg");
                picker.FileTypeFilter.Add(".png");
                picker.FileTypeFilter.Add(".gif");
                picker.FileTypeFilter.Add(".bmp");
                var file = await picker.PickSingleFileAsync();
                if (file == null) return;

                var bytes = await ReadAndResizeImageBytesAsync(file, maxDimension: 1280);
                await ShowPhotoConfirmOverlayAsync(bytes);
            }
            catch (Exception ex)
            {
                ShowAudioStatus($"選取圖片失敗: {ex.Message}");
            }
        }

        private async void PickFile_Click(object sender, RoutedEventArgs e)
        {
            AttachFlyout.Hide();
            if (_vm == null) return;
            try
            {
                var picker = new FileOpenPicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary
                };
                picker.FileTypeFilter.Add("*");
                var file = await picker.PickSingleFileAsync();
                if (file == null) return;

                var props = await file.GetBasicPropertiesAsync();
                if (props.Size > 25UL * 1024UL * 1024UL)
                {
                    ShowAudioStatus("檔案超過 25MB 上限，為避免手機記憶體不足已取消");
                    return;
                }

                ShowAudioStatus($"📎 傳送 {file.Name} 中...");
                var buf = await FileIO.ReadBufferAsync(file);
                var bytes = buf.ToArray();
                await _vm.SendFileAsync(file.Name, Convert.ToBase64String(bytes), bytes.Length);
                AudioStatusBanner.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                ShowAudioStatus($"傳送檔案失敗: {ex.Message}");
            }
        }

        private static async Task<byte[]> ReadAndResizeImageBytesAsync(StorageFile file, uint maxDimension)
        {
            var rawBuf = await FileIO.ReadBufferAsync(file);
            var rawBytes = rawBuf.ToArray();
            if (string.Equals(file.FileType, ".gif", StringComparison.OrdinalIgnoreCase))
            {
                return rawBytes;
            }

            using (var srcStream = new InMemoryRandomAccessStream())
            {
                await srcStream.WriteAsync(rawBytes.AsBuffer());
                srcStream.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(srcStream);
                if (decoder.PixelWidth <= maxDimension && decoder.PixelHeight <= maxDimension && rawBytes.Length <= 800 * 1024)
                {
                    return rawBytes;
                }

                var scale = Math.Min(1.0, Math.Min((double)maxDimension / decoder.PixelWidth, (double)maxDimension / decoder.PixelHeight));
                var targetW = Math.Max(1U, (uint)Math.Round(decoder.PixelWidth * scale));
                var targetH = Math.Max(1U, (uint)Math.Round(decoder.PixelHeight * scale));

                using (var dstStream = new InMemoryRandomAccessStream())
                {
                    var encoder = await BitmapEncoder.CreateForTranscodingAsync(dstStream, decoder);
                    encoder.BitmapTransform.ScaledWidth = targetW;
                    encoder.BitmapTransform.ScaledHeight = targetH;
                    encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
                    await encoder.FlushAsync();
                    dstStream.Seek(0);
                    var outBuf = new byte[dstStream.Size];
                    await dstStream.ReadAsync(outBuf.AsBuffer(), (uint)outBuf.Length, InputStreamOptions.None);
                    return outBuf;
                }
            }
        }

        private async Task ShowPhotoConfirmOverlayAsync(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return;
            _pendingPhotoBytes = bytes;
            using (var stream = new InMemoryRandomAccessStream())
            {
                await stream.WriteAsync(bytes.AsBuffer());
                stream.Seek(0);
                var bmp = new BitmapImage();
                await bmp.SetSourceAsync(stream);
                ConfirmPhotoImage.Source = bmp;
            }
            PhotoConfirmOverlay.Visibility = Visibility.Visible;
        }

        private void ClearPendingPhotoConfirm()
        {
            _pendingPhotoBytes = null;
            ConfirmPhotoImage.Source = null;
            PhotoConfirmOverlay.Visibility = Visibility.Collapsed;
        }

        private void CancelPhotoConfirm_Click(object sender, RoutedEventArgs e)
        {
            ClearPendingPhotoConfirm();
        }

        private async void SendPhotoConfirm_Click(object sender, RoutedEventArgs e)
        {
            var bytes = _pendingPhotoBytes;
            ClearPendingPhotoConfirm();
            if (bytes == null || bytes.Length == 0 || _vm == null) return;

            try
            {
                await _vm.SendImageAsync(Convert.ToBase64String(bytes));
            }
            catch (Exception ex)
            {
                ShowAudioStatus($"傳送圖片失敗: {ex.Message}");
            }
        }

        private async void VoiceRecordBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_isRecordingVoice)
            {
                VoiceSend_Click(sender, e);
                return;
            }

            try
            {
                StopAudioPlayer();
                _voiceCapture = new MediaCapture();
                await _voiceCapture.InitializeAsync(new MediaCaptureInitializationSettings
                {
                    StreamingCaptureMode = StreamingCaptureMode.Audio
                });
                _voiceRecordStream = new InMemoryRandomAccessStream();
                await _voiceCapture.StartRecordToStreamAsync(
                    MediaEncodingProfile.CreateM4a(AudioEncodingQuality.Low),
                    _voiceRecordStream);

                _isRecordingVoice = true;
                _voiceRecordStartedUtc = DateTime.UtcNow;
                VoiceRecordStatusText.Text = "🎤 錄音中 0:00";
                VoiceRecordBar.Visibility = Visibility.Visible;

                if (_voiceRecordTimer == null)
                {
                    _voiceRecordTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                    _voiceRecordTimer.Tick += (_, __) =>
                    {
                        var sec = Math.Max(0, (int)(DateTime.UtcNow - _voiceRecordStartedUtc).TotalSeconds);
                        VoiceRecordStatusText.Text = $"🎤 錄音中 {sec / 60}:{sec % 60:00}";
                    };
                }
                _voiceRecordTimer.Start();
            }
            catch (Exception ex)
            {
                await StopAndDisposeVoiceRecorderAsync();
                ShowAudioStatus($"無法開啟麥克風: {ex.Message}");
            }
        }

        private async void VoiceCancel_Click(object sender, RoutedEventArgs e)
        {
            await StopAndDisposeVoiceRecorderAsync();
        }

        private async void VoiceSend_Click(object sender, RoutedEventArgs e)
        {
            if (!_isRecordingVoice || _voiceCapture == null || _voiceRecordStream == null || _vm == null)
            {
                await StopAndDisposeVoiceRecorderAsync();
                return;
            }

            var elapsedSec = Math.Max(1, (int)Math.Round((DateTime.UtcNow - _voiceRecordStartedUtc).TotalSeconds));
            byte[] audioBytes = null;
            try
            {
                _voiceRecordTimer?.Stop();
                await _voiceCapture.StopRecordAsync();
                _voiceRecordStream.Seek(0);
                audioBytes = new byte[_voiceRecordStream.Size];
                await _voiceRecordStream.ReadAsync(audioBytes.AsBuffer(), (uint)audioBytes.Length, InputStreamOptions.None);
            }
            catch (Exception ex)
            {
                ShowAudioStatus($"錄音儲存失敗: {ex.Message}");
                audioBytes = null;
            }
            finally
            {
                await StopAndDisposeVoiceRecorderAsync();
            }

            if (audioBytes != null && audioBytes.Length > 0)
            {
                try
                {
                    await _vm.SendVoiceAsync(Convert.ToBase64String(audioBytes), elapsedSec);
                }
                catch (Exception ex)
                {
                    ShowAudioStatus($"傳送語音失敗: {ex.Message}");
                }
            }
        }

        private async Task StopAndDisposeVoiceRecorderAsync()
        {
            _isRecordingVoice = false;
            _voiceRecordTimer?.Stop();
            VoiceRecordBar.Visibility = Visibility.Collapsed;

            var capture = _voiceCapture;
            _voiceCapture = null;
            if (capture != null)
            {
                try { await capture.StopRecordAsync(); } catch { }
                try { capture.Dispose(); } catch { }
            }

            var stream = _voiceRecordStream;
            _voiceRecordStream = null;
            if (stream != null)
            {
                try { stream.Dispose(); } catch { }
            }
        }
    }
}
