using System;
using System.Threading;
using System.Threading.Tasks;
using Android.Graphics;
using Android.Util;
using Android.Widget;
using Anna.Core.Abstractions;

namespace Anna.Android.Services
{
    /// <summary>
    /// Low-memory image loader for weak Android 8 devices: 4MB LruCache, RGB_565 bitmaps, and aggressive InSampleSize downsampling.
    /// </summary>
    public sealed class LowMemImageLoader
    {
        private readonly IHttpTransport _http;
        private readonly IUiDispatcher _dispatcher;
        private readonly BitmapLruCache _cache;
        private readonly SemaphoreSlim _downloadSlots = new SemaphoreSlim(2, 2);

        public LowMemImageLoader(IHttpTransport http, IUiDispatcher dispatcher)
        {
            _http = http;
            _dispatcher = dispatcher;
            // Cap bitmap cache at 4 MB to avoid OOM on 512MB/1GB RAM flip phones.
            _cache = new BitmapLruCache(4 * 1024 * 1024);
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
            await _downloadSlots.WaitAsync().ConfigureAwait(false);
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var headers = new System.Collections.Generic.Dictionary<string, string>
                {
                    ["User-Agent"] = "Mozilla/5.0 (Linux; Android 8.1.0) AppleWebKit/537.36"
                };
                var bytes = await _http.GetBytesAsync(new Uri(url), headers, cts.Token).ConfigureAwait(false);
                if (bytes == null || bytes.Length == 0)
                {
                    _dispatcher.Post(() => onFailed?.Invoke());
                    return;
                }

                var bmp = DecodeSampledBitmap(bytes, maxWidthPx);
                if (bmp == null)
                {
                    global::Android.Util.Log.Warn("AnnaImage", $"DecodeSampledBitmap returned null for {url} ({bytes.Length} bytes)");
                    _dispatcher.Post(() => onFailed?.Invoke());
                    return;
                }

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
                global::Android.Util.Log.Warn("AnnaImage", $"Load failed for {url}: {ex.Message}");
                _dispatcher.Post(() => onFailed?.Invoke());
            }
            finally
            {
                _downloadSlots.Release();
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
