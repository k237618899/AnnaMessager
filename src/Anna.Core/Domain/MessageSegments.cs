using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Anna.Core.Domain
{
    public enum SegmentType
    {
        Text = 0,
        Mention = 1,
        MentionAll = 2,
        Face = 3,
        Image = 4,
        Reply = 5,
        Audio = 6,
        Video = 7,
        File = 8,
        Forward = 9,
        Unsupported = 99
    }

    /// <summary>
    /// Base class for protocol-independent structured message segments.
    /// </summary>
    public abstract class UnifiedSegment
    {
        public abstract SegmentType Type { get; }
        public abstract string ToPreviewText();
    }

    public sealed class TextSegment : UnifiedSegment
    {
        public TextSegment() { }
        public TextSegment(string text) => Text = text ?? string.Empty;

        public override SegmentType Type => SegmentType.Text;
        public string Text { get; set; } = string.Empty;
        public override string ToPreviewText() => Text;
    }

    public sealed class MentionSegment : UnifiedSegment
    {
        public override SegmentType Type => SegmentType.Mention;
        public string UserId { get; set; } = string.Empty;
        public string DisplayName { get; set; }
        public override string ToPreviewText() => !string.IsNullOrEmpty(DisplayName) ? $"@{DisplayName}" : $"@{UserId}";
    }

    public sealed class MentionAllSegment : UnifiedSegment
    {
        public override SegmentType Type => SegmentType.MentionAll;
        public override string ToPreviewText() => "@All";
    }

    public sealed class FaceSegment : UnifiedSegment
    {
        public override SegmentType Type => SegmentType.Face;
        public string FaceId { get; set; } = string.Empty;
        public bool IsLarge { get; set; }
        public string DisplayName => QqFaceCatalog.GetDisplayText(FaceId);
        public string ImageUrl => QqFaceCatalog.GetFaceImageUrl(FaceId);
        public override string ToPreviewText() => $"[Face:{FaceId}]";
    }

    public sealed class ImageSegment : UnifiedSegment
    {
        public override SegmentType Type => SegmentType.Image;
        public string Url { get; set; }
        public string ResourceId { get; set; }
        public string FileName { get; set; }
        public string MimeType { get; set; }
        public string Summary { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool IsSticker { get; set; }

        /// <summary>
        /// Optional base64 payload for outgoing uploads (without data: prefix).
        /// </summary>
        public string Base64Data { get; set; }

        public override string ToPreviewText() => !string.IsNullOrEmpty(Summary) ? Summary : "[Image]";
    }

    public sealed class ReplySegment : UnifiedSegment
    {
        public override SegmentType Type => SegmentType.Reply;
        public string TargetMessageId { get; set; } = string.Empty;
        public string SenderId { get; set; }
        public string SenderName { get; set; }
        public string QuotedPreview { get; set; }

        public override string ToPreviewText()
        {
            if (!string.IsNullOrEmpty(QuotedPreview))
            {
                return !string.IsNullOrEmpty(SenderName)
                    ? $"[Reply {SenderName}: {QuotedPreview}]"
                    : $"[Reply: {QuotedPreview}]";
            }
            return "[Reply]";
        }
    }

    public sealed class AudioSegment : UnifiedSegment
    {
        public override SegmentType Type => SegmentType.Audio;
        public string Url { get; set; }
        public string ResourceId { get; set; }
        public string FileName { get; set; }
        public string MimeType { get; set; }
        public int DurationSeconds { get; set; }
        public string Base64Data { get; set; }
        public override string ToPreviewText() => DurationSeconds > 0 ? $"[Audio {DurationSeconds}s]" : "[Audio]";
    }

    public sealed class VideoSegment : UnifiedSegment
    {
        public override SegmentType Type => SegmentType.Video;
        public string Url { get; set; }
        public string ResourceId { get; set; }
        public string FileName { get; set; }
        public string MimeType { get; set; }
        public int DurationSeconds { get; set; }
        public override string ToPreviewText() => "[Video]";
    }

    public sealed class FileSegment : UnifiedSegment
    {
        public override SegmentType Type => SegmentType.File;
        public string FileId { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public long FileSizeBytes { get; set; }
        public string Url { get; set; }
        public string MimeType { get; set; }
        public override string ToPreviewText() => !string.IsNullOrEmpty(FileName) ? $"[File: {FileName}]" : "[File]";
    }

    public sealed class ForwardSegment : UnifiedSegment
    {
        public override SegmentType Type => SegmentType.Forward;
        public string ForwardId { get; set; } = string.Empty;
        public string Title { get; set; }
        public string Summary { get; set; }
        public IList<string> PreviewLines { get; set; } = new List<string>();
        public IList<UnifiedMessage> InlineMessages { get; set; }
        public override string ToPreviewText() => !string.IsNullOrEmpty(Title) ? $"[Forward: {Title}]" : "[Forward]";
    }

    public sealed class UnsupportedSegment : UnifiedSegment
    {
        public override SegmentType Type => SegmentType.Unsupported;
        public string RawType { get; set; } = "unknown";
        public string Description { get; set; }
        public override string ToPreviewText() => !string.IsNullOrEmpty(Description) ? Description : $"[{RawType}]";
    }

    public static class SegmentPreviewFormatter
    {
        public static string BuildPreviewText(IEnumerable<UnifiedSegment> segments)
        {
            if (segments == null) return string.Empty;
            var sb = new StringBuilder();
            foreach (var seg in segments)
            {
                if (seg == null) continue;
                sb.Append(seg.ToPreviewText());
            }
            return sb.ToString();
        }

        public static string ToSingleLinePreview(string text, int maxLength = 120)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var singleLine = text.Replace("\r\n", " ").Replace("\r", " ").Replace("\n", " ").Trim();
            return singleLine.Length > maxLength ? singleLine.Substring(0, maxLength) + "…" : singleLine;
        }

        public static string FormatNonImagePreview(UnifiedMessage msg)
        {
            if (msg == null) return string.Empty;
            if (msg.SendState == MessageSendState.Recalled) return "[Message recalled]";
            if (msg.Segments == null || msg.Segments.Count == 0) return msg.FallbackText ?? string.Empty;

            var hasImage = msg.Segments.Any(s => s is ImageSegment);
            if (!hasImage) return msg.GetPreviewText();

            var nonImageSegs = msg.Segments.Where(s => !(s is ImageSegment)).ToList();
            return nonImageSegs.Count > 0 ? BuildPreviewText(nonImageSegs) : string.Empty;
        }

        public static string FormatBubbleBodyText(UnifiedMessage msg)
        {
            if (msg == null) return string.Empty;
            if (msg.SendState == MessageSendState.Recalled) return "[Message recalled]";
            if (msg.Segments == null || msg.Segments.Count == 0) return msg.FallbackText ?? string.Empty;

            var bodySegs = msg.Segments
                .Where(s => !(s is ImageSegment) && !(s is FaceSegment) && !(s is ReplySegment) && !(s is ForwardSegment) && !(s is AudioSegment) && !(s is VideoSegment) && !(s is FileSegment))
                .ToList();
            if (bodySegs.Count == msg.Segments.Count) return msg.GetPreviewText();
            return bodySegs.Count > 0 ? BuildPreviewText(bodySegs).TrimStart() : string.Empty;
        }

        public static string FormatFriendlyPreview(UnifiedMessage msg)
        {
            if (msg == null) return string.Empty;
            if (msg.SendState == MessageSendState.Recalled) return "[Message recalled]";
            if (msg.Segments == null || msg.Segments.Count == 0) return msg.FallbackText ?? string.Empty;
            var sb = new StringBuilder();
            foreach (var seg in msg.Segments)
            {
                if (seg == null) continue;
                sb.Append(seg is FaceSegment f ? f.DisplayName : seg.ToPreviewText());
            }
            return sb.ToString();
        }
    }
}
