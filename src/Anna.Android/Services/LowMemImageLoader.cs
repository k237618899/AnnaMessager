using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Graphics;
using Android.Util;
using Android.Widget;
using Anna.Core.Abstractions;

namespace Anna.Android.Services
{
    /// <summary>
    /// Low-memory image loader for weak Android 8 devices: 4MB RAM LruCache, 32MB disk LRU cache, RGB_565 bitmaps, and InSampleSize downsampling.
    /// </summary>
    public sealed class LowMemImageLoader
    {
        private const long MaxDiskCacheBytes = 32L * 1024L * 1024L;
        private readonly IHttpTransport _http;
        private readonly IUiDispatcher _dispatcher;
        private readonly BitmapLruCache _cache;
        private readonly string? _diskCacheDir;
        private readonly SemaphoreSlim _downloadSlots = new SemaphoreSlim(4, 4);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _failedUntil =
            new System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        private int _evictRunning;

        public LowMemImageLoader(IHttpTransport http, IUiDispatcher dispatcher)
        {
            _http = http;
            _dispatcher = dispatcher;
            // Cap bitmap cache at 4 MB to avoid OOM on 512MB/1GB RAM flip phones.
            _cache = new BitmapLruCache(4 * 1024 * 1024);
            try
            {
                var root = Application.Context?.CacheDir?.AbsolutePath;
                if (!string.IsNullOrEmpty(root))
                {
                    _diskCacheDir = System.IO.Path.Combine(root, "img_cache");
                    Directory.CreateDirectory(_diskCacheDir);
                }
            }
            catch
            {
                _diskCacheDir = null;
            }
        }

        public void LoadInto(ImageView target, string? url, int maxWidthPx = 320, Action? onFailed = null, Action? onSuccess = null)
        {
            if (string.IsNullOrEmpty(url))
            {
                RunOnUi(() =>
                {
                    target.Tag = null;
                    target.SetImageDrawable(null);
                    target.Visibility = global::Android.Views.ViewStates.Gone;
                });
                onFailed?.Invoke();
                return;
            }

            RunOnUi(() =>
            {
                target.Tag = url;
                var cached = _cache.Get(url!) as Bitmap;
                if (cached != null && !cached.IsRecycled)
                {
                    target.SetImageBitmap(cached);
                    target.Visibility = global::Android.Views.ViewStates.Visible;
                    onSuccess?.Invoke();
                    return;
                }

                target.SetImageDrawable(null);
                _ = FetchAndBindAsync(target, url!, maxWidthPx, onFailed, onSuccess);
            });
        }

        public void LoadBase64Into(ImageView target, string? base64, int maxWidthPx = 240)
        {
            if (string.IsNullOrEmpty(base64)) return;
            var cacheKey = "b64:" + base64.GetHashCode();
            RunOnUi(() =>
            {
                target.Tag = cacheKey;
                var cached = _cache.Get(cacheKey) as Bitmap;
                if (cached != null && !cached.IsRecycled)
                {
                    target.SetImageBitmap(cached);
                    target.Visibility = global::Android.Views.ViewStates.Visible;
                    return;
                }
                _ = Task.Run(() =>
                {
                    try
                    {
                        var comma = base64.IndexOf(',');
                        var raw = comma >= 0 ? base64.Substring(comma + 1) : base64;
                        var bytes = Convert.FromBase64String(raw);
                        var bmp = DecodeSampledBitmap(bytes, maxWidthPx);
                        if (bmp == null) return;
                        _cache.Put(cacheKey, bmp);
                        _dispatcher.Post(() =>
                        {
                            if (string.Equals(target.Tag?.ToString(), cacheKey, StringComparison.Ordinal))
                            {
                                target.SetImageBitmap(bmp);
                                target.Visibility = global::Android.Views.ViewStates.Visible;
                            }
                        });
                    }
                    catch
                    {
                    }
                });
            });
        }

        private void RunOnUi(Action action)
        {
            if (global::Android.OS.Looper.MainLooper == global::Android.OS.Looper.MyLooper())
            {
                action();
            }
            else
            {
                _dispatcher.Post(action);
            }
        }

        private async Task FetchAndBindAsync(ImageView target, string url, int maxWidthPx, Action? onFailed, Action? onSuccess)
        {
            // Fast path: check disk cache before acquiring network slot.
            var cachedBytes = TryReadDiskCache(url);
            if (cachedBytes != null && cachedBytes.Length > 0)
            {
                var diskBmp = DecodeSampledBitmap(cachedBytes, maxWidthPx);
                if (diskBmp != null)
                {
                    _cache.Put(url, diskBmp);
                    _dispatcher.Post(() =>
                    {
                        if (string.Equals(target.Tag?.ToString(), url, StringComparison.Ordinal))
                        {
                            target.SetImageBitmap(diskBmp);
                            target.Visibility = global::Android.Views.ViewStates.Visible;
                            onSuccess?.Invoke();
                        }
                    });
                    return;
                }
            }

            if (_failedUntil.TryGetValue(url, out var until))
            {
                if (until > DateTimeOffset.UtcNow)
                {
                    _dispatcher.Post(() => onFailed?.Invoke());
                    return;
                }
                _failedUntil.TryRemove(url, out _);
            }

            await _downloadSlots.WaitAsync().ConfigureAwait(false);
            try
            {
                var headers = new System.Collections.Generic.Dictionary<string, string>
                {
                    ["User-Agent"] = "Mozilla/5.0 (Linux; Android 8.1.0) AppleWebKit/537.36"
                };
                byte[]? bytes = null;
                Exception? lastEx = null;
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                        bytes = await _http.GetBytesAsync(new Uri(url), headers, cts.Token).ConfigureAwait(false);
                        if (bytes != null && bytes.Length > 0)
                        {
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        lastEx = ex;
                    }

                    if (attempt == 0)
                    {
                        await Task.Delay(800).ConfigureAwait(false);
                    }
                }

                if (bytes == null || bytes.Length == 0)
                {
                    _failedUntil[url] = DateTimeOffset.UtcNow.AddSeconds(60);
                    if (lastEx != null)
                    {
                        global::Android.Util.Log.Warn("AnnaImage", $"Load failed for {url}: {lastEx.Message}");
                    }
                    _dispatcher.Post(() => onFailed?.Invoke());
                    return;
                }

                var bmp = DecodeSampledBitmap(bytes, maxWidthPx);
                if (bmp == null)
                {
                    _failedUntil[url] = DateTimeOffset.UtcNow.AddSeconds(60);
                    global::Android.Util.Log.Warn("AnnaImage", $"DecodeSampledBitmap returned null for {url} ({bytes.Length} bytes)");
                    _dispatcher.Post(() => onFailed?.Invoke());
                    return;
                }

                _failedUntil.TryRemove(url, out _);
                TryWriteDiskCache(url, bytes);
                _cache.Put(url, bmp);
                _dispatcher.Post(() =>
                {
                    if (string.Equals(target.Tag?.ToString(), url, StringComparison.Ordinal))
                    {
                        target.SetImageBitmap(bmp);
                        target.Visibility = global::Android.Views.ViewStates.Visible;
                        onSuccess?.Invoke();
                    }
                });
            }
            catch (Exception ex)
            {
                _failedUntil[url] = DateTimeOffset.UtcNow.AddSeconds(60);
                global::Android.Util.Log.Warn("AnnaImage", $"Load failed for {url}: {ex.Message}");
                _dispatcher.Post(() => onFailed?.Invoke());
            }
            finally
            {
                _downloadSlots.Release();
            }
        }

        private string? GetDiskCachePath(string url)
        {
            if (string.IsNullOrEmpty(_diskCacheDir)) return null;
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(url));
            var sb = new StringBuilder(hash.Length * 2);
            for (var i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
            return System.IO.Path.Combine(_diskCacheDir, sb.ToString() + ".img");
        }

        private byte[]? TryReadDiskCache(string url)
        {
            try
            {
                var path = GetDiskCachePath(url);
                if (path == null || !File.Exists(path)) return null;
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                return File.ReadAllBytes(path);
            }
            catch
            {
                return null;
            }
        }

        private void TryWriteDiskCache(string url, byte[] bytes)
        {
            try
            {
                var path = GetDiskCachePath(url);
                if (path == null) return;
                File.WriteAllBytes(path, bytes);
                if (Interlocked.CompareExchange(ref _evictRunning, 1, 0) == 0)
                {
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            var files = new DirectoryInfo(_diskCacheDir!)
                                .GetFiles("*.img")
                                .OrderBy(f => f.LastWriteTimeUtc)
                                .ToList();
                            long total = files.Sum(f => f.Length);
                            foreach (var f in files)
                            {
                                if (total <= MaxDiskCacheBytes) break;
                                total -= f.Length;
                                try { f.Delete(); } catch { }
                            }
                        }
                        catch { }
                        finally
                        {
                            Interlocked.Exchange(ref _evictRunning, 0);
                        }
                    });
                }
            }
            catch
            {
            }
        }

        private static Bitmap? DecodeSampledBitmap(byte[] bytes, int reqWidth)
        {
            var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
            BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, bounds);

            var inSampleSize = 1;
            if (bounds.OutWidth > reqWidth && reqWidth > 0)
            {
                var halfWidth = bounds.OutWidth / 2;
                while ((halfWidth / inSampleSize) >= reqWidth)
                {
                    inSampleSize *= 2;
                }
            }

            var opts = new BitmapFactory.Options
            {
                InSampleSize = inSampleSize,
                InPreferredConfig = Bitmap.Config.Rgb565
            };
            var bmp = BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, opts);
            if (bmp != null) return bmp;

            // Fallback to default ARGB_8888 if RGB_565 fails on certain formats.
            var fallbackOpts = new BitmapFactory.Options { InSampleSize = inSampleSize };
            return BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, fallbackOpts);
        }

        private sealed class BitmapLruCache : LruCache
        {
            public BitmapLruCache(int maxSizeBytes) : base(maxSizeBytes) { }

            protected override int SizeOf(Java.Lang.Object? key, Java.Lang.Object? value)
            {
                if (value is Bitmap bmp && !bmp.IsRecycled)
                {
                    return bmp.ByteCount;
                }
                return 0;
            }
        }
    }
}
