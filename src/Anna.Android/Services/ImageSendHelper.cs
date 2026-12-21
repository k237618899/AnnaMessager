using System;
using System.IO;
using Android.Content;
using Android.Graphics;
using Android.Media;

namespace Anna.Android.Services
{
    /// <summary>
    /// Low-RAM image compression helper for flip phones (e.g. Sharp SH-02L, 1GB RAM):
    /// measures bounds first, subsamples with power-of-2 InSampleSize, applies EXIF
    /// rotation, scales longest edge down to 1280px (or 960px in low-bandwidth mode),
    /// and JPEG-compresses while recycling all intermediate bitmaps.
    /// </summary>
    public static class ImageSendHelper
    {
        public static byte[]? CompressImage(Context context, global::Android.Net.Uri uri, bool lowBandwidth)
        {
            var maxEdge = lowBandwidth ? 960 : 1280;
            var quality = lowBandwidth ? 70 : 80;

            var resolver = context.ContentResolver;
            if (resolver == null) return null;

            // 1. Read bounds only.
            var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
            using (var boundsStream = resolver.OpenInputStream(uri))
            {
                if (boundsStream == null) return null;
                BitmapFactory.DecodeStream(boundsStream, null, bounds);
            }

            if (bounds.OutWidth <= 0 || bounds.OutHeight <= 0) return null;

            // 2. Read EXIF orientation (stream ctor requires API 24+).
            var exifOrientation = Orientation.Normal;
            if (OperatingSystem.IsAndroidVersionAtLeast(24))
            {
                try
                {
                    using var exifStream = resolver.OpenInputStream(uri);
                    if (exifStream != null)
                    {
                        using var exif = new ExifInterface(exifStream);
                        exifOrientation = (Orientation)exif.GetAttributeInt(
                            ExifInterface.TagOrientation,
                            (int)Orientation.Normal);
                    }
                }
                catch
                {
                    exifOrientation = Orientation.Normal;
                }
            }

            // 3. Decode subsampled bitmap, transform, and compress with OOM fallback.
            var sample = CalculateInSampleSize(bounds.OutWidth, bounds.OutHeight, maxEdge);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                Bitmap? decoded = DecodeUriWithFallback(resolver, uri, ref sample, forceRgb565: attempt > 0);
                if (decoded == null) return null;
                try
                {
                    return TransformAndCompress(decoded, exifOrientation, maxEdge, quality);
                }
                catch (Java.Lang.OutOfMemoryError)
                {
                    sample *= 2;
                }
            }
            return null;
        }

        public static byte[]? CompressImage(string filePath, bool lowBandwidth)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return null;

            var maxEdge = lowBandwidth ? 960 : 1280;
            var quality = lowBandwidth ? 70 : 80;

            // 1. Read bounds only.
            var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
            BitmapFactory.DecodeFile(filePath, bounds);
            if (bounds.OutWidth <= 0 || bounds.OutHeight <= 0) return null;

            // 2. Read EXIF orientation.
            var exifOrientation = Orientation.Normal;
            try
            {
                using var exif = new ExifInterface(filePath);
                exifOrientation = (Orientation)exif.GetAttributeInt(
                    ExifInterface.TagOrientation,
                    (int)Orientation.Normal);
            }
            catch
            {
                exifOrientation = Orientation.Normal;
            }

            // 3. Decode subsampled bitmap, transform, and compress with OOM fallback.
            var sample = CalculateInSampleSize(bounds.OutWidth, bounds.OutHeight, maxEdge);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                Bitmap? decoded = DecodeFileWithFallback(filePath, ref sample, forceRgb565: attempt > 0);
                if (decoded == null) return null;
                try
                {
                    return TransformAndCompress(decoded, exifOrientation, maxEdge, quality);
                }
                catch (Java.Lang.OutOfMemoryError)
                {
                    sample *= 2;
                }
            }
            return null;
        }

        public static Bitmap? DecodePreviewBitmap(byte[]? jpegBytes, int maxDimensionPx = 480)
        {
            if (jpegBytes == null || jpegBytes.Length == 0) return null;

            var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
            BitmapFactory.DecodeByteArray(jpegBytes, 0, jpegBytes.Length, bounds);
            if (bounds.OutWidth <= 0 || bounds.OutHeight <= 0) return null;

            var sample = CalculateInSampleSize(bounds.OutWidth, bounds.OutHeight, maxDimensionPx);
            var opts = new BitmapFactory.Options
            {
                InSampleSize = sample,
                InPreferredConfig = Bitmap.Config.Rgb565
            };
            return BitmapFactory.DecodeByteArray(jpegBytes, 0, jpegBytes.Length, opts);
        }

        private static Bitmap? DecodeUriWithFallback(ContentResolver resolver, global::Android.Net.Uri uri, ref int sample, bool forceRgb565)
        {
            sample = Math.Max(1, sample);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    var opts = new BitmapFactory.Options
                    {
                        InSampleSize = sample,
                        InPreferredConfig = (forceRgb565 || attempt > 0) ? Bitmap.Config.Rgb565 : Bitmap.Config.Argb8888
                    };
                    using var stream = resolver.OpenInputStream(uri);
                    if (stream == null) return null;
                    return BitmapFactory.DecodeStream(stream, null, opts);
                }
                catch (Java.Lang.OutOfMemoryError)
                {
                    sample *= 2;
                }
            }
            return null;
        }

        private static Bitmap? DecodeFileWithFallback(string filePath, ref int sample, bool forceRgb565)
        {
            sample = Math.Max(1, sample);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    var opts = new BitmapFactory.Options
                    {
                        InSampleSize = sample,
                        InPreferredConfig = (forceRgb565 || attempt > 0) ? Bitmap.Config.Rgb565 : Bitmap.Config.Argb8888
                    };
                    return BitmapFactory.DecodeFile(filePath, opts);
                }
                catch (Java.Lang.OutOfMemoryError)
                {
                    sample *= 2;
                }
            }
            return null;
        }

        private static byte[]? TransformAndCompress(Bitmap decoded, Orientation exifOrientation, int maxEdge, int quality)
        {
            Bitmap? transformed = null;
            Bitmap? finalBmp = null;
            try
            {
                using var matrix = BuildExifAndScaleMatrix(exifOrientation, decoded.Width, decoded.Height, maxEdge);
                if (matrix != null)
                {
                    transformed = Bitmap.CreateBitmap(decoded, 0, 0, decoded.Width, decoded.Height, matrix, true);
                    if (transformed != null && !ReferenceEquals(transformed, decoded))
                    {
                        decoded.Recycle();
                        finalBmp = transformed;
                    }
                    else
                    {
                        transformed = null;
                        finalBmp = decoded;
                    }
                }
                else
                {
                    finalBmp = decoded;
                }

                using var ms = new MemoryStream();
                var ok = finalBmp.Compress(Bitmap.CompressFormat.Jpeg!, quality, ms);
                return ok ? ms.ToArray() : null;
            }
            finally
            {
                if (finalBmp != null && !finalBmp.IsRecycled) finalBmp.Recycle();
                if (transformed != null && !transformed.IsRecycled) transformed.Recycle();
                if (!decoded.IsRecycled) decoded.Recycle();
            }
        }

        private static int CalculateInSampleSize(int width, int height, int targetMaxEdge)
        {
            var inSampleSize = 1;
            if (targetMaxEdge <= 0) return inSampleSize;

            var longest = Math.Max(width, height);
            var halfLongest = longest / 2;
            while ((halfLongest / inSampleSize) >= targetMaxEdge)
            {
                inSampleSize *= 2;
            }
            return inSampleSize;
        }

        private static Matrix? BuildExifAndScaleMatrix(Orientation orientation, int srcWidth, int srcHeight, int maxEdge)
        {
            bool hasExif = false;
            var matrix = new Matrix();
            bool swapsDimensions = false;

            switch (orientation)
            {
                case Orientation.FlipHorizontal:
                    matrix.SetScale(-1f, 1f);
                    hasExif = true;
                    break;
                case Orientation.Rotate180:
                    matrix.SetRotate(180f);
                    hasExif = true;
                    break;
                case Orientation.FlipVertical:
                    matrix.SetRotate(180f);
                    matrix.PostScale(-1f, 1f);
                    hasExif = true;
                    break;
                case Orientation.Transpose:
                    matrix.SetRotate(90f);
                    matrix.PostScale(-1f, 1f);
                    hasExif = true;
                    swapsDimensions = true;
                    break;
                case Orientation.Rotate90:
                    matrix.SetRotate(90f);
                    hasExif = true;
                    swapsDimensions = true;
                    break;
                case Orientation.Transverse:
                    matrix.SetRotate(-90f);
                    matrix.PostScale(-1f, 1f);
                    hasExif = true;
                    swapsDimensions = true;
                    break;
                case Orientation.Rotate270:
                    matrix.SetRotate(-90f);
                    hasExif = true;
                    swapsDimensions = true;
                    break;
            }

            var orientedW = swapsDimensions ? srcHeight : srcWidth;
            var orientedH = swapsDimensions ? srcWidth : srcHeight;
            var longest = Math.Max(orientedW, orientedH);
            bool needsScale = longest > maxEdge && maxEdge > 0;

            if (needsScale)
            {
                var scale = (float)maxEdge / longest;
                if (hasExif)
                {
                    matrix.PostScale(scale, scale);
                }
                else
                {
                    matrix.SetScale(scale, scale);
                }
                return matrix;
            }

            if (hasExif)
            {
                return matrix;
            }

            matrix.Dispose();
            return null;
        }
    }
}
