using System;
using System.Collections.Generic;
using Anna.Core.Backends.OneBot11;
using Anna.Core.Domain;
using AnnaHub.Contracts;
using Newtonsoft.Json.Linq;

namespace Anna.Core.Backends.AnnaHub
{
    /// <summary>
    /// Maps between AnnaHub wire <see cref="HubSegmentDto"/> and <see cref="UnifiedSegment"/>.
    /// </summary>
    public static class AnnaHubSegmentMapper
    {
        public static IList<UnifiedSegment> ToUnifiedSegments(
            IEnumerable<HubSegmentDto> segments,
            Func<string, string> resolveMediaUrl = null)
        {
            var result = new List<UnifiedSegment>();
            if (segments == null) return result;

            foreach (var dto in segments)
            {
                if (dto == null) continue;
                var seg = ToUnifiedSegment(dto, resolveMediaUrl);
                if (seg != null)
                {
                    result.Add(seg);
                }
            }

            return result;
        }

        public static UnifiedSegment ToUnifiedSegment(
            HubSegmentDto dto,
            Func<string, string> resolveMediaUrl = null)
        {
            if (dto == null) return null;

            var type = (dto.Type ?? string.Empty).ToLowerInvariant();
            switch (type)
            {
                case "text":
                    return new TextSegment(dto.Text ?? string.Empty);

                case "at":
                case "mention":
                    if (string.Equals(dto.TargetId, "all", StringComparison.OrdinalIgnoreCase))
                    {
                        return new MentionAllSegment();
                    }
                    return new MentionSegment
                    {
                        UserId = dto.TargetId ?? string.Empty,
                        DisplayName = dto.TargetName
                    };

                case "face":
                    return new FaceSegment
                    {
                        FaceId = dto.TargetId ?? dto.Text ?? string.Empty
                    };

                case "image":
                    return new ImageSegment
                    {
                        Url = ResolveUrl(dto.Url, resolveMediaUrl),
                        ResourceId = dto.FileId,
                        FileName = dto.FileName,
                        MimeType = dto.MimeType,
                        Summary = dto.Text
                    };

                case "audio":
                    return new AudioSegment
                    {
                        Url = ResolveUrl(dto.Url, resolveMediaUrl),
                        ResourceId = dto.FileId,
                        FileName = dto.FileName,
                        MimeType = dto.MimeType
                    };

                case "video":
                    return new VideoSegment
                    {
                        Url = ResolveUrl(dto.Url, resolveMediaUrl),
                        ResourceId = dto.FileId,
                        FileName = dto.FileName,
                        MimeType = dto.MimeType
                    };

                case "file":
                    return new FileSegment
                    {
                        FileId = dto.FileId ?? string.Empty,
                        FileName = dto.FileName ?? string.Empty,
                        FileSizeBytes = dto.FileSize ?? 0,
                        Url = ResolveUrl(dto.Url, resolveMediaUrl),
                        MimeType = dto.MimeType
                    };

                case "reply":
                    return new ReplySegment
                    {
                        TargetMessageId = dto.TargetId ?? string.Empty,
                        SenderName = dto.TargetName,
                        QuotedPreview = dto.Text
                    };

                case "forward":
                    var fwd = new ForwardSegment
                    {
                        ForwardId = dto.TargetId ?? dto.FileId ?? string.Empty,
                        Title = dto.TargetName ?? dto.Text
                    };
                    JArray inlineNodes = dto.Raw as JArray;
                    if (inlineNodes == null && dto.Raw is JObject rawObj)
                    {
                        inlineNodes = rawObj["messages"] as JArray
                            ?? rawObj["message"] as JArray
                            ?? rawObj["content"] as JArray;
                    }
                    if (inlineNodes != null && inlineNodes.Count > 0)
                    {
                        var inlineList = OneBot11SegmentCodec.ParseForwardNodes(inlineNodes);
                        if (inlineList.Count > 0)
                        {
                            fwd.InlineMessages = inlineList;
                            if (string.IsNullOrEmpty(fwd.ForwardId))
                            {
                                fwd.ForwardId = $"inline_{Guid.NewGuid():N}";
                            }
                            fwd.Title = $"聊天記錄 ({inlineList.Count} 條)";
                            for (int i = 0; i < Math.Min(3, inlineList.Count); i++)
                            {
                                var previewLine = SegmentPreviewFormatter.ToSingleLinePreview(
                                    SegmentPreviewFormatter.FormatFriendlyPreview(inlineList[i]), 42);
                                fwd.PreviewLines.Add($"{inlineList[i].SenderName}: {previewLine}");
                            }
                        }
                    }
                    return fwd;

                default:
                    return new UnsupportedSegment
                    {
                        RawType = dto.Type ?? "unknown",
                        Description = dto.Text
                    };
            }
        }

        public static List<HubSegmentDto> ToHubSegments(IEnumerable<UnifiedSegment> segments)
        {
            var result = new List<HubSegmentDto>();
            if (segments == null) return result;

            foreach (var seg in segments)
            {
                if (seg == null) continue;
                var dto = ToHubSegment(seg);
                if (dto != null)
                {
                    result.Add(dto);
                }
            }

            return result;
        }

        public static HubSegmentDto ToHubSegment(UnifiedSegment seg)
        {
            if (seg == null) return null;

            switch (seg)
            {
                case TextSegment text:
                    return new HubSegmentDto { Type = "text", Text = text.Text };

                case MentionSegment mention:
                    return new HubSegmentDto
                    {
                        Type = "at",
                        TargetId = mention.UserId,
                        TargetName = mention.DisplayName
                    };

                case MentionAllSegment _:
                    return new HubSegmentDto
                    {
                        Type = "at",
                        TargetId = "all",
                        TargetName = "All"
                    };

                case FaceSegment face:
                    return new HubSegmentDto
                    {
                        Type = "face",
                        TargetId = face.FaceId
                    };

                case ImageSegment image:
                    return new HubSegmentDto
                    {
                        Type = "image",
                        Url = image.Url,
                        FileId = image.ResourceId,
                        FileName = image.FileName,
                        MimeType = image.MimeType,
                        Text = image.Summary
                    };

                case AudioSegment audio:
                    return new HubSegmentDto
                    {
                        Type = "audio",
                        Url = audio.Url,
                        FileId = audio.ResourceId,
                        FileName = audio.FileName,
                        MimeType = audio.MimeType
                    };

                case VideoSegment video:
                    return new HubSegmentDto
                    {
                        Type = "video",
                        Url = video.Url,
                        FileId = video.ResourceId,
                        FileName = video.FileName,
                        MimeType = video.MimeType
                    };

                case FileSegment file:
                    return new HubSegmentDto
                    {
                        Type = "file",
                        FileId = file.FileId,
                        FileName = file.FileName,
                        MimeType = file.MimeType,
                        FileSize = file.FileSizeBytes,
                        Url = file.Url
                    };

                case ReplySegment reply:
                    return new HubSegmentDto
                    {
                        Type = "reply",
                        TargetId = reply.TargetMessageId,
                        TargetName = reply.SenderName,
                        Text = reply.QuotedPreview
                    };

                case ForwardSegment forward:
                    return new HubSegmentDto
                    {
                        Type = "forward",
                        TargetId = forward.ForwardId,
                        TargetName = forward.Title
                    };

                default:
                    return new HubSegmentDto
                    {
                        Type = "text",
                        Text = seg.ToPreviewText()
                    };
            }
        }

        private static string ResolveUrl(string url, Func<string, string> resolveMediaUrl)
        {
            if (string.IsNullOrEmpty(url) || resolveMediaUrl == null)
            {
                return url;
            }
            return resolveMediaUrl(url);
        }
    }
}
