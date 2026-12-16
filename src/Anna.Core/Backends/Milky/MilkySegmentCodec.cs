using System;
using System.Collections.Generic;
using Anna.Core.Domain;
using Newtonsoft.Json.Linq;

namespace Anna.Core.Backends.Milky
{
    /// <summary>
    /// Bidirectional codec between Milky IncomingSegment/OutgoingSegment JSON and UnifiedSegment.
    /// </summary>
    public static class MilkySegmentCodec
    {
        public static IList<UnifiedSegment> ParseIncoming(JArray array)
        {
            var result = new List<UnifiedSegment>();
            if (array == null) return result;

            foreach (var token in array)
            {
                if (!(token is JObject obj)) continue;
                var type = obj["type"]?.ToString() ?? string.Empty;
                var data = obj["data"] as JObject;
                result.Add(ParseSingle(type, data));
            }

            return result;
        }

        private static UnifiedSegment ParseSingle(string type, JObject data)
        {
            switch (type)
            {
                case "text":
                    return new TextSegment(data?["text"]?.ToString() ?? string.Empty);

                case "mention":
                    return new MentionSegment
                    {
                        UserId = data?["user_id"]?.ToString() ?? string.Empty,
                        DisplayName = data?["name"]?.ToString()
                    };

                case "mention_all":
                    return new MentionAllSegment();

                case "face":
                    return new FaceSegment
                    {
                        FaceId = data?["face_id"]?.ToString() ?? string.Empty,
                        IsLarge = data?["is_large"]?.Value<bool?>() ?? false
                    };

                case "reply":
                    var quotedSegs = data?["segments"] as JArray;
                    var quotedPreview = quotedSegs != null
                        ? SegmentPreviewFormatter.BuildPreviewText(ParseIncoming(quotedSegs))
                        : null;
                    return new ReplySegment
                    {
                        TargetMessageId = data?["message_seq"]?.ToString() ?? string.Empty,
                        SenderId = data?["sender_id"]?.ToString(),
                        QuotedPreview = quotedPreview
                    };

                case "image":
                    return new ImageSegment
                    {
                        Url = data?["temp_url"]?.ToString(),
                        ResourceId = data?["resource_id"]?.ToString(),
                        Width = data?["width"]?.Value<int?>() ?? 0,
                        Height = data?["height"]?.Value<int?>() ?? 0,
                        Summary = data?["summary"]?.ToString(),
                        IsSticker = string.Equals(data?["sub_type"]?.ToString(), "sticker", StringComparison.OrdinalIgnoreCase)
                    };

                case "record":
                    return new AudioSegment
                    {
                        Url = data?["temp_url"]?.ToString(),
                        ResourceId = data?["resource_id"]?.ToString(),
                        DurationSeconds = data?["duration"]?.Value<int?>() ?? 0
                    };

                case "video":
                    return new VideoSegment
                    {
                        Url = data?["temp_url"]?.ToString(),
                        ResourceId = data?["resource_id"]?.ToString(),
                        DurationSeconds = data?["duration"]?.Value<int?>() ?? 0
                    };

                case "file":
                    return new FileSegment
                    {
                        FileId = data?["file_id"]?.ToString() ?? string.Empty,
                        FileName = data?["file_name"]?.ToString() ?? string.Empty,
                        FileSizeBytes = data?["file_size"]?.Value<long?>() ?? 0
                    };

                case "forward":
                    var forward = new ForwardSegment
                    {
                        ForwardId = data?["forward_id"]?.ToString() ?? string.Empty,
                        Title = data?["title"]?.ToString(),
                        Summary = data?["summary"]?.ToString()
                    };
                    if (data?["preview"] is JArray previews)
                    {
                        foreach (var p in previews)
                        {
                            forward.PreviewLines.Add(p.ToString());
                        }
                    }
                    return forward;

                case "light_app":
                    return new UnsupportedSegment
                    {
                        RawType = "light_app",
                        Description = data?["app_name"]?.ToString() ?? "[小程序卡片]"
                    };

                default:
                    return new UnsupportedSegment
                    {
                        RawType = string.IsNullOrEmpty(type) ? "unknown" : type,
                        Description = data?["text"]?.ToString() ?? data?["summary"]?.ToString()
                    };
            }
        }

        public static JArray SerializeOutgoing(IList<UnifiedSegment> segments)
        {
            var array = new JArray();
            if (segments == null) return array;

            foreach (var seg in segments)
            {
                switch (seg)
                {
                    case TextSegment t:
                        array.Add(new JObject
                        {
                            ["type"] = "text",
                            ["data"] = new JObject { ["text"] = t.Text }
                        });
                        break;

                    case MentionSegment m:
                        if (long.TryParse(m.UserId, out var uid))
                        {
                            array.Add(new JObject
                            {
                                ["type"] = "mention",
                                ["data"] = new JObject { ["user_id"] = uid }
                            });
                        }
                        break;

                    case MentionAllSegment _:
                        array.Add(new JObject
                        {
                            ["type"] = "mention_all",
                            ["data"] = new JObject()
                        });
                        break;

                    case FaceSegment f:
                        array.Add(new JObject
                        {
                            ["type"] = "face",
                            ["data"] = new JObject
                            {
                                ["face_id"] = f.FaceId,
                                ["is_large"] = f.IsLarge
                            }
                        });
                        break;

                    case ReplySegment r:
                        if (long.TryParse(r.TargetMessageId, out var replySeq))
                        {
                            array.Add(new JObject
                            {
                                ["type"] = "reply",
                                ["data"] = new JObject { ["message_seq"] = replySeq }
                            });
                        }
                        break;

                    case ImageSegment img:
                        var uri = !string.IsNullOrEmpty(img.Base64Data)
                            ? $"base64://{img.Base64Data}"
                            : img.Url ?? string.Empty;
                        var imgData = new JObject
                        {
                            ["uri"] = uri,
                            ["sub_type"] = img.IsSticker ? "sticker" : "normal"
                        };
                        if (!string.IsNullOrEmpty(img.Summary))
                        {
                            imgData["summary"] = img.Summary;
                        }
                        array.Add(new JObject
                        {
                            ["type"] = "image",
                            ["data"] = imgData
                        });
                        break;

                    case AudioSegment aud:
                        var audUri = !string.IsNullOrEmpty(aud.Base64Data)
                            ? $"base64://{aud.Base64Data}"
                            : aud.Url ?? aud.ResourceId ?? string.Empty;
                        array.Add(new JObject
                        {
                            ["type"] = "record",
                            ["data"] = new JObject { ["uri"] = audUri }
                        });
                        break;
                }
            }

            return array;
        }
    }
}
