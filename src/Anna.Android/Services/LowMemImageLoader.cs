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

        public void LoadInto(ImageView target, string? url, int maxWidthPx = 320)
        {
            if (string.IsNullOrEmpty(url))
            {
                target.SetImageDrawable(null);
                target.Visibility = global::Android.Views.ViewStates.Gone;
                return;
            }

            target.Tag = url;
            var cached = _cache.Get(url) as Bitmap;
            if (cached != null && !cached.IsRecycled)
            {
                target.SetImageBitmap(cached);
                target.Visibility = global::Android.Views.ViewStates.Visible;
                return;
            }

            target.SetImageDrawable(null);
            _ = FetchAndBindAsync(target, url!, maxWidthPx);
        }

        private async Task FetchAndBindAsync(ImageView target, string url, int maxWidthPx)
        {
            await _downloadSlots.WaitAsync().ConfigureAwait(false);
            try
            {
                var bytes = await _http.GetBytesAsync(new Uri(url), null, CancellationToken.None).ConfigureAwait(false);
                if (bytes == null || bytes.Length == 0) return;

                var bmp = DecodeSampledBitmap(bytes, maxWidthPx);
                if (bmp == null) return;

                _cache.Put(url, bmp);
                _dispatcher.Post(() =>
                {
                    if (string.Equals(target.Tag?.ToString(), url, StringComparison.Ordinal))
                    {
                        target.SetImageBitmap(bmp);
                        target.Visibility = global::Android.Views.ViewStates.Visible;
                    }
                });
            }
            catch
            {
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
            return BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, opts);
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
