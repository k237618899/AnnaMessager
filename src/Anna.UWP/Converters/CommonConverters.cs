using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Data;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Anna.Core.Domain;
using Anna.Core.ViewModels;

namespace Anna.UWP.Converters
{
    public sealed class BoolToVisibilityConverter : IValueConverter
    {
        public bool Invert { get; set; }

        public object Convert(object value, Type targetType, object parameter, string language)
        {
            var flag = value is bool b && b;
            if (Invert) flag = !flag;
            return flag ? Visibility.Visible : Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language)
        {
            var visible = value is Visibility v && v == Visibility.Visible;
            return Invert ? !visible : visible;
        }
    }

    public sealed class CountToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            return value is int count && count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class NullOrEmptyToVisibilityConverter : IValueConverter
    {
        public bool Invert { get; set; }

        public object Convert(object value, Type targetType, object parameter, string language)
        {
            var hasValue = !string.IsNullOrEmpty(value as string);
            if (Invert) hasValue = !hasValue;
            return hasValue ? Visibility.Visible : Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class MessageAlignmentConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            return value is bool isSelf && isSelf ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class MessageBubbleBrushConverter : IValueConverter
    {
        private static readonly SolidColorBrush SelfBrush = new SolidColorBrush(Color.FromArgb(255, 118, 92, 168));
        private static readonly SolidColorBrush OtherBrush = new SolidColorBrush(Color.FromArgb(255, 240, 242, 247));

        public object Convert(object value, Type targetType, object parameter, string language)
        {
            return value is bool isSelf && isSelf ? SelfBrush : OtherBrush;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class MessageTextBrushConverter : IValueConverter
    {
        private static readonly SolidColorBrush SelfBrush = new SolidColorBrush(Colors.White);
        private static readonly SolidColorBrush OtherBrush = new SolidColorBrush(Color.FromArgb(255, 30, 30, 34));

        public object Convert(object value, Type targetType, object parameter, string language)
        {
            return value is bool isSelf && isSelf ? SelfBrush : OtherBrush;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class ConnectionStateBrushConverter : IValueConverter
    {
        private static readonly SolidColorBrush ConnectedBrush = new SolidColorBrush(Color.FromArgb(255, 46, 204, 113));
        private static readonly SolidColorBrush ReconnectingBrush = new SolidColorBrush(Color.FromArgb(255, 241, 196, 15));
        private static readonly SolidColorBrush OfflineBrush = new SolidColorBrush(Color.FromArgb(255, 231, 76, 60));

        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is ConnectionState state)
            {
                if (state == ConnectionState.Connected) return ConnectedBrush;
                if (state == ConnectionState.Connecting || state == ConnectionState.Reconnecting) return ReconnectingBrush;
            }
            return OfflineBrush;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class DateTimeShortConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is DateTimeOffset dto && dto != default(DateTimeOffset))
            {
                var local = dto.ToLocalTime();
                return local.Date == DateTimeOffset.Now.Date ? local.ToString("HH:mm") : local.ToString("MM/dd HH:mm");
            }
            return string.Empty;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class MessagePreviewConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg)
            {
                return SegmentPreviewFormatter.FormatNonImagePreview(msg);
            }
            if (value is IList<UnifiedSegment> segs)
            {
                return SegmentPreviewFormatter.BuildPreviewText(segs);
            }
            return string.Empty;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class MessageNonImageTextVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg)
            {
                var text = SegmentPreviewFormatter.FormatNonImagePreview(msg);
                return !string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
            }
            return Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class BubbleBodyTextConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            return value is UnifiedMessage msg ? SegmentPreviewFormatter.FormatBubbleBodyText(msg) : string.Empty;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class BubbleBodyTextVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg)
            {
                return !string.IsNullOrEmpty(SegmentPreviewFormatter.FormatBubbleBodyText(msg))
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
            return Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class FirstReplyTextConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg && msg.SendState != MessageSendState.Recalled && msg.Segments != null)
            {
                var reply = msg.Segments.OfType<ReplySegment>().FirstOrDefault();
                if (reply != null)
                {
                    if (!string.IsNullOrEmpty(reply.QuotedPreview))
                    {
                        return !string.IsNullOrEmpty(reply.SenderName)
                            ? $"↩ {reply.SenderName}: {reply.QuotedPreview}"
                            : $"↩ {reply.QuotedPreview}";
                    }
                    return !string.IsNullOrEmpty(reply.TargetMessageId)
                        ? $"↩ 引用訊息 #{reply.TargetMessageId}"
                        : "↩ 引用訊息";
                }
            }
            return string.Empty;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class FirstReplyVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg && msg.SendState != MessageSendState.Recalled && msg.Segments != null)
            {
                return msg.Segments.Any(s => s is ReplySegment) ? Visibility.Visible : Visibility.Collapsed;
            }
            return Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class ForwardTitleConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg && msg.Segments != null)
            {
                var fwd = msg.Segments.OfType<ForwardSegment>().FirstOrDefault();
                if (fwd != null)
                {
                    return !string.IsNullOrEmpty(fwd.Title) ? $"📄 {fwd.Title}" : "📄 聊天記錄（載入中…）";
                }
            }
            return "📄 聊天記錄";
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class ForwardPreviewConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg && msg.Segments != null)
            {
                var fwd = msg.Segments.OfType<ForwardSegment>().FirstOrDefault();
                if (fwd != null && fwd.PreviewLines != null && fwd.PreviewLines.Count > 0)
                {
                    return string.Join("\n", fwd.PreviewLines);
                }
            }
            return "點擊查看合併轉發內容";
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class ForwardVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg && msg.SendState != MessageSendState.Recalled && msg.Segments != null)
            {
                return msg.Segments.Any(s => s is ForwardSegment) ? Visibility.Visible : Visibility.Collapsed;
            }
            return Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class AudioTextConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg && msg.Segments != null)
            {
                var audio = msg.Segments.OfType<AudioSegment>().FirstOrDefault();
                if (audio != null)
                {
                    return audio.DurationSeconds > 0 ? $"🔊 語音訊息 ({audio.DurationSeconds}秒) · 點擊播放" : "🔊 語音訊息 · 點擊播放";
                }
            }
            return "🔊 語音訊息";
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class AudioVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg && msg.SendState != MessageSendState.Recalled && msg.Segments != null)
            {
                return msg.Segments.Any(s => s is AudioSegment) ? Visibility.Visible : Visibility.Collapsed;
            }
            return Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class VideoTextConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg && msg.Segments != null)
            {
                var video = msg.Segments.OfType<VideoSegment>().FirstOrDefault();
                if (video != null)
                {
                    return video.DurationSeconds > 0 ? $"🎬 影片訊息 ({video.DurationSeconds}秒) · 點擊播放" : "🎬 影片訊息 · 點擊播放";
                }
            }
            return "🎬 影片訊息";
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class VideoVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg && msg.SendState != MessageSendState.Recalled && msg.Segments != null)
            {
                return msg.Segments.Any(s => s is VideoSegment) ? Visibility.Visible : Visibility.Collapsed;
            }
            return Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class FileTitleConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg && msg.Segments != null)
            {
                var file = msg.Segments.OfType<FileSegment>().FirstOrDefault();
                if (file != null)
                {
                    return !string.IsNullOrEmpty(file.FileName) ? $"📎 {file.FileName}" : "📎 檔案";
                }
            }
            return "📎 檔案";
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class FileSubtitleConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg && msg.Segments != null)
            {
                var file = msg.Segments.OfType<FileSegment>().FirstOrDefault();
                if (file != null)
                {
                    return file.FileSizeBytes > 0
                        ? $"{FormatBytes(file.FileSizeBytes)} · 點擊下載/開啟"
                        : "點擊下載/開啟檔案";
                }
            }
            return "點擊下載/開啟檔案";
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
            return $"{bytes / (1024.0 * 1024.0):F2} MB";
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class FileVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg && msg.SendState != MessageSendState.Recalled && msg.Segments != null)
            {
                return msg.Segments.Any(s => s is FileSegment) ? Visibility.Visible : Visibility.Collapsed;
            }
            return Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class FaceItemsConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg && msg.Segments != null)
            {
                return msg.Segments.OfType<FaceSegment>().Take(12).ToList();
            }
            return new List<FaceSegment>();
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class FaceVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is UnifiedMessage msg && msg.SendState != MessageSendState.Recalled && msg.Segments != null)
            {
                return msg.Segments.Any(s => s is FaceSegment) ? Visibility.Visible : Visibility.Collapsed;
            }
            return Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class AvatarImageConverter : IValueConverter
    {
        private static readonly Dictionary<string, WeakReference<BitmapImage>> Cache =
            new Dictionary<string, WeakReference<BitmapImage>>(StringComparer.Ordinal);
        private static readonly Dictionary<string, byte[]> BytesCache =
            new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, DateTimeOffset> FailedUntil =
            new ConcurrentDictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, bool> InFlight =
            new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        private static readonly SemaphoreSlim HubAvatarSlots = new SemaphoreSlim(8, 8);
        private static readonly HttpClient AvatarHttpClient = CreateAvatarHttpClient();
        private static readonly string DiskCacheDir = InitDiskCacheDir();

        private static string InitDiskCacheDir()
        {
            try
            {
                var dir = Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "avatar_cache");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return dir;
            }
            catch
            {
                return null;
            }
        }

        private static string GetDiskCachePath(string url)
        {
            if (string.IsNullOrEmpty(DiskCacheDir)) return null;
            try
            {
                var hashAlg = HashAlgorithmProvider.OpenAlgorithm(HashAlgorithmNames.Sha256);
                var data = CryptographicBuffer.ConvertStringToBinary(url, BinaryStringEncoding.Utf8);
                var hash = hashAlg.HashData(data);
                return Path.Combine(DiskCacheDir, CryptographicBuffer.EncodeToHexString(hash) + ".bin");
            }
            catch
            {
                return null;
            }
        }

        private static byte[] TryReadDiskCache(string url)
        {
            var path = GetDiskCachePath(url);
            if (path == null) return null;
            try
            {
                if (!File.Exists(path)) return null;
                var info = new FileInfo(path);
                if (info.Length == 0 || info.Length > 2 * 1024 * 1024) return null;
                return File.ReadAllBytes(path);
            }
            catch
            {
                return null;
            }
        }

        private static void WriteDiskCache(string url, byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0 || bytes.Length > 2 * 1024 * 1024) return;
            var path = GetDiskCachePath(url);
            if (path == null) return;
            try
            {
                File.WriteAllBytes(path, bytes);
            }
            catch
            {
            }
        }

        private static HttpClient CreateAvatarHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "AnnaNext-UWP/1.0");
            return client;
        }

        public object Convert(object value, Type targetType, object parameter, string language)
        {
            var url = value as string;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return null;
            }

            if (Cache.TryGetValue(url, out var weak) && weak.TryGetTarget(out var cached))
            {
                return cached;
            }

            if (FailedUntil.TryGetValue(url, out var until))
            {
                if (until > DateTimeOffset.UtcNow)
                {
                    return null;
                }
                FailedUntil.TryRemove(url, out _);
            }

            if (Cache.Count >= 400)
            {
                Cache.Clear();
            }

            var isHubMedia = uri.AbsolutePath.StartsWith("/media/", StringComparison.OrdinalIgnoreCase);
            if (!isHubMedia)
            {
                var bmp = new BitmapImage
                {
                    DecodePixelWidth = 64,
                    UriSource = uri
                };
                bmp.ImageFailed += (s, e) =>
                {
                    Cache.Remove(url);
                };
                Cache[url] = new WeakReference<BitmapImage>(bmp);
                return bmp;
            }

            var hubBmp = new BitmapImage { DecodePixelWidth = 64 };
            Cache[url] = new WeakReference<BitmapImage>(hubBmp);
            var dispatcher = Window.Current?.Dispatcher;
            if (dispatcher != null && InFlight.TryAdd(url, true))
            {
                _ = LoadHubAvatarAsync(url, uri, hubBmp, dispatcher);
            }
            return hubBmp;
        }

        private static async Task LoadHubAvatarAsync(string url, Uri uri, BitmapImage target, CoreDispatcher dispatcher)
        {
            try
            {
                byte[] bytes = null;
                lock (BytesCache)
                {
                    BytesCache.TryGetValue(url, out bytes);
                }

                if (bytes == null)
                {
                    bytes = TryReadDiskCache(url);
                    if (bytes != null && bytes.Length > 0)
                    {
                        lock (BytesCache)
                        {
                            if (BytesCache.Count >= 400) BytesCache.Clear();
                            BytesCache[url] = bytes;
                        }
                    }
                }

                if (bytes == null)
                {
                    await HubAvatarSlots.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        for (var attempt = 0; attempt < 2; attempt++)
                        {
                            try
                            {
                                using (var resp = await AvatarHttpClient.GetAsync(uri).ConfigureAwait(false))
                                {
                                    if (resp.IsSuccessStatusCode)
                                    {
                                        bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                                        if (bytes != null && bytes.Length > 0)
                                        {
                                            break;
                                        }
                                    }
                                    var code = (int)resp.StatusCode;
                                    if (attempt == 0 && (code >= 500 || code == 429 || code == 408))
                                    {
                                        await Task.Delay(800).ConfigureAwait(false);
                                        continue;
                                    }
                                    break;
                                }
                            }
                            catch
                            {
                                if (attempt == 0)
                                {
                                    await Task.Delay(800).ConfigureAwait(false);
                                    continue;
                                }
                            }
                        }
                    }
                    finally
                    {
                        HubAvatarSlots.Release();
                    }

                    if (bytes != null && bytes.Length > 0)
                    {
                        lock (BytesCache)
                        {
                            if (BytesCache.Count >= 400) BytesCache.Clear();
                            BytesCache[url] = bytes;
                        }
                        WriteDiskCache(url, bytes);
                    }
                }

                if (bytes == null || bytes.Length == 0)
                {
                    FailedUntil[url] = DateTimeOffset.UtcNow.AddSeconds(60);
                    await dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => Cache.Remove(url));
                    return;
                }

                await dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
                {
                    try
                    {
                        using (var stream = new InMemoryRandomAccessStream())
                        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                        {
                            writer.WriteBytes(bytes);
                            await writer.StoreAsync();
                            stream.Seek(0);
                            await target.SetSourceAsync(stream);
                        }
                    }
                    catch
                    {
                        Cache.Remove(url);
                    }
                });
            }
            catch
            {
                FailedUntil[url] = DateTimeOffset.UtcNow.AddSeconds(60);
            }
            finally
            {
                InFlight.TryRemove(url, out _);
            }
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class ContactHeaderArrowConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            return value is bool expanded && expanded ? "\u25BC" : "\u25B6";
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class MessageBubbleTemplateSelector : DataTemplateSelector
    {
        public DataTemplate TextBubbleTemplate { get; set; }
        public DataTemplate MediaBubbleTemplate { get; set; }

        protected override DataTemplate SelectTemplateCore(object item) => SelectTemplateCore(item, null);

        protected override DataTemplate SelectTemplateCore(object item, DependencyObject container)
        {
            if (item is UnifiedMessage msg && msg.Segments != null)
            {
                var hasMedia = msg.Segments.Any(s =>
                    s is ImageSegment ||
                    s is FaceSegment ||
                    s is ReplySegment ||
                    s is ForwardSegment ||
                    s is AudioSegment ||
                    s is VideoSegment ||
                    s is FileSegment);
                if (hasMedia && MediaBubbleTemplate != null)
                {
                    return MediaBubbleTemplate;
                }
            }
            return TextBubbleTemplate ?? base.SelectTemplateCore(item, container);
        }
    }

    public sealed class ContactEntryTemplateSelector : DataTemplateSelector
    {
        public DataTemplate HeaderTemplate { get; set; }
        public DataTemplate ContactTemplate { get; set; }

        protected override DataTemplate SelectTemplateCore(object item) => SelectTemplateCore(item, null);

        protected override DataTemplate SelectTemplateCore(object item, DependencyObject container)
        {
            if (item is ContactListEntry entry && entry.IsHeader && HeaderTemplate != null)
            {
                return HeaderTemplate;
            }
            return ContactTemplate ?? base.SelectTemplateCore(item, container);
        }
    }

    public sealed class FirstImageUrlConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is IList<UnifiedSegment> segs)
            {
                foreach (var seg in segs)
                {
                    if (seg is ImageSegment img && !string.IsNullOrEmpty(img.Url))
                    {
                        return img.Url;
                    }
                }
            }
            return null;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class FirstImageVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is IList<UnifiedSegment> segs)
            {
                foreach (var seg in segs)
                {
                    if (seg is ImageSegment img && !string.IsNullOrEmpty(img.Url))
                    {
                        return Visibility.Visible;
                    }
                }
            }
            return Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class PinnedBackgroundConverter : IValueConverter
    {
        private static readonly SolidColorBrush PinnedBrush = new SolidColorBrush(Color.FromArgb(255, 233, 226, 246));
        private static readonly SolidColorBrush NormalBrush = new SolidColorBrush(Colors.Transparent);

        public object Convert(object value, Type targetType, object parameter, string language)
        {
            return value is bool isPinned && isPinned ? PinnedBrush : NormalBrush;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class HexToBrushConverter : IValueConverter
    {
        private static readonly ConcurrentDictionary<string, SolidColorBrush> Cache = new ConcurrentDictionary<string, SolidColorBrush>(StringComparer.OrdinalIgnoreCase);
        private static readonly SolidColorBrush FallbackBrush = new SolidColorBrush(Color.FromArgb(255, 107, 114, 128));

        public object Convert(object value, Type targetType, object parameter, string language)
        {
            var hex = value as string;
            if (string.IsNullOrWhiteSpace(hex)) return FallbackBrush;
            return Cache.GetOrAdd(hex.Trim(), ParseHex);
        }

        private static SolidColorBrush ParseHex(string hex)
        {
            var raw = hex.TrimStart('#');
            if (raw.Length == 6 &&
                byte.TryParse(raw.Substring(0, 2), System.Globalization.NumberStyles.HexNumber, null, out var r) &&
                byte.TryParse(raw.Substring(2, 2), System.Globalization.NumberStyles.HexNumber, null, out var g) &&
                byte.TryParse(raw.Substring(4, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
            {
                return new SolidColorBrush(Color.FromArgb(255, r, g, b));
            }
            if (raw.Length == 8 &&
                byte.TryParse(raw.Substring(0, 2), System.Globalization.NumberStyles.HexNumber, null, out var a) &&
                byte.TryParse(raw.Substring(2, 2), System.Globalization.NumberStyles.HexNumber, null, out var r8) &&
                byte.TryParse(raw.Substring(4, 2), System.Globalization.NumberStyles.HexNumber, null, out var g8) &&
                byte.TryParse(raw.Substring(6, 2), System.Globalization.NumberStyles.HexNumber, null, out var b8))
            {
                return new SolidColorBrush(Color.FromArgb(a, r8, g8, b8));
            }
            return FallbackBrush;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class FilterChipBackgroundConverter : IValueConverter
    {
        private static readonly SolidColorBrush SelectedBrush = new SolidColorBrush(Color.FromArgb(255, 118, 92, 168));
        private static readonly SolidColorBrush UnselectedBrush = new SolidColorBrush(Color.FromArgb(255, 236, 238, 244));

        public object Convert(object value, Type targetType, object parameter, string language)
        {
            return value is bool selected && selected ? SelectedBrush : UnselectedBrush;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    public sealed class FilterChipForegroundConverter : IValueConverter
    {
        private static readonly SolidColorBrush SelectedBrush = new SolidColorBrush(Colors.White);
        private static readonly SolidColorBrush UnselectedBrush = new SolidColorBrush(Color.FromArgb(255, 74, 78, 105));

        public object Convert(object value, Type targetType, object parameter, string language)
        {
            return value is bool selected && selected ? SelectedBrush : UnselectedBrush;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }
}
