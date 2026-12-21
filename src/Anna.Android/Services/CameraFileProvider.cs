using System;
using System.IO;
using Android.Content;
using Android.Database;
using Android.OS;
using Android.Provider;
using Android.Runtime;
using Java.IO;

namespace Anna.Android.Services
{
    /// <summary>
    /// Minimal zero-dependency ContentProvider that exposes only temporary camera capture
    /// files under CacheDir/camera/ so ACTION_IMAGE_CAPTURE works on Android 7.0+ without
    /// AndroidX FileProvider or FileUriExposedException.
    /// </summary>
    [Register("com/annanext/flip/CameraFileProvider")]
    public sealed class CameraFileProvider : ContentProvider
    {
        public const string Authority = "com.annanext.flip.fileprovider";
        private const string CameraSubdir = "camera";

        public CameraFileProvider()
        {
        }

        public static Java.IO.File GetCameraDirectory(Context context)
        {
            var cacheDir = context.CacheDir ?? throw new InvalidOperationException("CacheDir is unavailable.");
            var dir = new Java.IO.File(cacheDir, CameraSubdir);
            if (!dir.Exists())
            {
                dir.Mkdirs();
            }
            return dir;
        }

        public static Java.IO.File CreateTempPhotoFile(Context context)
        {
            var dir = GetCameraDirectory(context);
            return new Java.IO.File(dir, $"cam_{Guid.NewGuid():N}.jpg");
        }

        public static global::Android.Net.Uri GetUriForFile(Context context, Java.IO.File file)
        {
            var dir = GetCameraDirectory(context);
            var canonicalBase = EnsureTrailingSeparator(dir.CanonicalPath);
            var canonicalFile = file.CanonicalPath;

            if (!canonicalFile.StartsWith(canonicalBase, StringComparison.Ordinal))
            {
                throw new Java.Lang.SecurityException("File is outside the allowed camera cache directory.");
            }

            var relative = canonicalFile.Substring(canonicalBase.Length)
                .Replace(System.IO.Path.DirectorySeparatorChar, '/');

            return new global::Android.Net.Uri.Builder()
                .Scheme("content")!
                .Authority(Authority)!
                .AppendPath(CameraSubdir)!
                .AppendEncodedPath(global::Android.Net.Uri.Encode(relative, "/"))!
                .Build()!;
        }

        public override bool OnCreate() => true;

        public override ParcelFileDescriptor? OpenFile(global::Android.Net.Uri uri, string mode)
        {
            var file = ResolveAllowedFile(uri);
            if (file == null)
            {
                throw new Java.IO.FileNotFoundException($"Invalid or disallowed URI: {uri}");
            }

            var pfdMode = ParseMode(mode);
            if (pfdMode != ParcelFileMode.ReadOnly)
            {
                var parent = file.ParentFile;
                if (parent != null && !parent.Exists())
                {
                    parent.Mkdirs();
                }
            }

            return ParcelFileDescriptor.Open(file, pfdMode);
        }

        public override string? GetType(global::Android.Net.Uri uri)
        {
            var file = ResolveAllowedFile(uri);
            if (file == null) return null;

            var name = file.Name?.ToLowerInvariant() ?? string.Empty;
            if (name.EndsWith(".jpg", StringComparison.Ordinal) || name.EndsWith(".jpeg", StringComparison.Ordinal))
            {
                return "image/jpeg";
            }
            if (name.EndsWith(".png", StringComparison.Ordinal))
            {
                return "image/png";
            }
            return "application/octet-stream";
        }

        public override ICursor? Query(
            global::Android.Net.Uri uri,
            string[]? projection,
            string? selection,
            string[]? selectionArgs,
            string? sortOrder)
        {
            var file = ResolveAllowedFile(uri);
            if (file == null) return null;

            var cols = projection ?? new[] { IOpenableColumns.DisplayName, IOpenableColumns.Size };
            var activeCols = new string[cols.Length];
            var values = new Java.Lang.Object[cols.Length];
            int count = 0;

            for (int i = 0; i < cols.Length; i++)
            {
                var col = cols[i];
                if (col == IOpenableColumns.DisplayName)
                {
                    activeCols[count] = IOpenableColumns.DisplayName;
                    values[count] = new Java.Lang.String(file.Name);
                    count++;
                }
                else if (col == IOpenableColumns.Size)
                {
                    activeCols[count] = IOpenableColumns.Size;
                    values[count] = Java.Lang.Long.ValueOf(file.Length());
                    count++;
                }
            }

            var trimmedCols = new string[count];
            var trimmedVals = new Java.Lang.Object[count];
            Array.Copy(activeCols, trimmedCols, count);
            Array.Copy(values, trimmedVals, count);

            var cursor = new MatrixCursor(trimmedCols, 1);
            cursor.AddRow(trimmedVals);
            return cursor;
        }

        public override global::Android.Net.Uri? Insert(global::Android.Net.Uri uri, ContentValues? values) => null;

        public override int Delete(global::Android.Net.Uri uri, string? selection, string[]? selectionArgs) => 0;

        public override int Update(global::Android.Net.Uri uri, ContentValues? values, string? selection, string[]? selectionArgs) => 0;

        private Java.IO.File? ResolveAllowedFile(global::Android.Net.Uri? uri)
        {
            var ctx = Context;
            if (ctx == null || uri == null) return null;
            if (!string.Equals(uri.Scheme, "content", StringComparison.OrdinalIgnoreCase)) return null;
            if (!string.Equals(uri.Authority, Authority, StringComparison.Ordinal)) return null;

            var segments = uri.PathSegments;
            if (segments == null || segments.Count < 2) return null;
            if (!string.Equals(segments[0], CameraSubdir, StringComparison.Ordinal)) return null;

            // Reject empty segments or explicit traversal segments before canonicalization.
            var relParts = new string[segments.Count - 1];
            for (int i = 1; i < segments.Count; i++)
            {
                var seg = segments[i];
                if (string.IsNullOrEmpty(seg) || seg == "." || seg == ".." || seg.Contains('\0') || seg.Contains('\\'))
                {
                    return null;
                }
                relParts[i - 1] = seg;
            }

            var baseDir = GetCameraDirectory(ctx);
            string canonicalBase;
            string canonicalCandidate;
            try
            {
                canonicalBase = EnsureTrailingSeparator(baseDir.CanonicalPath);
                var candidate = new Java.IO.File(baseDir, string.Join(System.IO.Path.DirectorySeparatorChar.ToString(), relParts));
                canonicalCandidate = candidate.CanonicalPath;
            }
            catch (Java.IO.IOException)
            {
                return null;
            }

            if (!canonicalCandidate.StartsWith(canonicalBase, StringComparison.Ordinal))
            {
                return null;
            }

            return new Java.IO.File(canonicalCandidate);
        }

        private static string EnsureTrailingSeparator(string path)
        {
            var sep = System.IO.Path.DirectorySeparatorChar.ToString();
            return path.EndsWith(sep, StringComparison.Ordinal) ? path : path + sep;
        }

        private static ParcelFileMode ParseMode(string? mode)
        {
            switch (mode)
            {
                case "r":
                    return ParcelFileMode.ReadOnly;
                case "w":
                    return ParcelFileMode.WriteOnly | ParcelFileMode.Create;
                case "wt":
                    return ParcelFileMode.WriteOnly | ParcelFileMode.Create | ParcelFileMode.Truncate;
                case "wa":
                    return ParcelFileMode.WriteOnly | ParcelFileMode.Create | ParcelFileMode.Append;
                case "rw":
                    return ParcelFileMode.ReadWrite | ParcelFileMode.Create;
                case "rwt":
                    return ParcelFileMode.ReadWrite | ParcelFileMode.Create | ParcelFileMode.Truncate;
                default:
                    throw new Java.Lang.IllegalArgumentException($"Invalid mode: {mode}");
            }
        }
    }
}
