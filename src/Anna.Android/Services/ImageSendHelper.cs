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

            // 3. Decode subsampled bitmap with OOM fallback.
            var inSampleSize = CalculateInSampleSize(bounds.OutWidth, bounds.OutHeight, maxEdge);
            Bitmap? decoded = DecodeUriWithFallback(resolver, uri, inSampleSize);
            if (decoded == null) return null;

            return TransformAndCompress(decoded, exifOrientation, maxEdge, quality);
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

            // 3. Decode subsampled bitmap with OOM fallback.
            var inSampleSize = CalculateInSampleSize(bounds.OutWidth, bounds.OutHeight, maxEdge);
            Bitmap? decoded = DecodeFileWithFallback(filePath, inSampleSize);
            if (decoded == null) return null;

            return TransformAndCompress(decoded, exifOrientation, maxEdge, quality);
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

        private static Bitmap? DecodeUriWithFallback(ContentResolver resolver, global::Android.Net.Uri uri, int initialSampleSize)
        {
            var sample = Math.Max(1, initialSampleSize);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    var opts = new BitmapFactory.Options
                    {
                        InSampleSize = sample,
                        InPreferredConfig = attempt == 0 ? Bitmap.Config.Argb8888 : Bitmap.Config.Rgb565
                    };
                    using var stream = resolver.OpenInputStream(uri);
                    if (stream == null) return null;
                    var bmp = BitmapFactory.DecodeStream(stream, null, opts);
                    if (bmp != null) return bmp;
                }
                catch (Java.Lang.OutOfMemoryError)
                {
                    sample *= 2;
                }
            }
            return null;
        }

        private static Bitmap? DecodeFileWithFallback(string filePath, int initialSampleSize)
        {
            var sample = Math.Max(1, initialSampleSize);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    var opts = new BitmapFactory.Options
                    {
                        InSampleSize = sample,
                        InPreferredConfig = attempt == 0 ? Bitmap.Config.Argb8888 : Bitmap.Config.Rgb565
                    };
                    var bmp = BitmapFactory.DecodeFile(filePath, opts);
                    if (bmp != null) return bmp;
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
            Bitmap? rotated = null;
            Bitmap? finalBmp = null;
            try
            {
                var working = decoded;

                // Apply EXIF rotation / flip if needed.
                var rotMatrix = BuildExifMatrix(exifOrientation);
                if (rotMatrix != null)
                {
                    rotated = Bitmap.CreateBitmap(decoded, 0, 0, decoded.Width, decoded.Height, rotMatrix, true);
                    rotMatrix.Dispose();
                    if (rotated != null && !ReferenceEquals(rotated, decoded))
                    {
                        decoded.Recycle();
                        working = rotated;
                    }
                    else
                    {
                        rotated = null;
                    }
                }

                // Scale longest edge down to <= maxEdge (never upscale).
                var longest = Math.Max(working.Width, working.Height);
                if (longest > maxEdge && maxEdge > 0)
                {
                    var scale = (float)maxEdge / longest;
                    var targetW = Math.Max(1, (int)Math.Round(working.Width * scale));
                    var targetH = Math.Max(1, (int)Math.Round(working.Height * scale));
                    var scaled = Bitmap.CreateScaledBitmap(working, targetW, targetH, true);
                    if (scaled != null && !ReferenceEquals(scaled, working))
                    {
                        finalBmp = scaled;
                        if (!working.IsRecycled) working.Recycle();
                    }
                    else
                    {
                        finalBmp = working;
                    }
                }
                else
                {
                    finalBmp = working;
                }

                using var ms = new MemoryStream();
                var ok = finalBmp.Compress(Bitmap.CompressFormat.Jpeg!, quality, ms);
                return ok ? ms.ToArray() : null;
            }
            finally
            {
                if (finalBmp != null && !finalBmp.IsRecycled) finalBmp.Recycle();
                if (rotated != null && !rotated.IsRecycled) rotated.Recycle();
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

        private static Matrix? BuildExifMatrix(Orientation orientation)
        {
            var matrix = new Matrix();
            switch (orientation)
            {
                case Orientation.FlipHorizontal:
                    matrix.SetScale(-1f, 1f);
                    return matrix;
                case Orientation.Rotate180:
                    matrix.SetRotate(180f);
                    return matrix;
                case Orientation.FlipVertical:
                    matrix.SetRotate(180f);
                    matrix.PostScale(-1f, 1f);
                    return matrix;
                case Orientation.Transpose:
                    matrix.SetRotate(90f);
                    matrix.PostScale(-1f, 1f);
                    return matrix;
                case Orientation.Rotate90:
                    matrix.SetRotate(90f);
                    return matrix;
                case Orientation.Transverse:
                    matrix.SetRotate(-90f);
                    matrix.PostScale(-1f, 1f);
                    return matrix;
                case Orientation.Rotate270:
                    matrix.SetRotate(-90f);
                    return matrix;
                default:
                    matrix.Dispose();
                    return null;
            }
        }
    }
}
