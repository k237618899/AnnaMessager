using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Anna.Core.Backends.Common;
using Anna.Core.Domain;
using Newtonsoft.Json.Linq;

namespace Anna.Core.Backends.OneBot11
{
    /// <summary>
    /// Bidirectional codec between OneBot v11 segment arrays / CQ codes and UnifiedSegment.
    /// </summary>
    public static class OneBot11SegmentCodec
    {
        private static readonly Regex CqPattern = new Regex(@"\[CQ:([a-zA-Z0-9_-]+)((?:,[^\]=]+=[^\]]*)*)\]", RegexOptions.Compiled);

        public static IList<UnifiedSegment> Parse(JToken messageToken, string rawMessage = null)
        {
            if (messageToken is JArray arr)
            {
                return ParseArray(arr);
            }

            if (messageToken is JObject singleObj)
            {
                return ParseArray(new JArray(singleObj));
            }

            var raw = messageToken?.Type == JTokenType.String
                ? messageToken.ToString()
                : rawMessage ?? messageToken?.ToString() ?? string.Empty;

            return ParseCqString(raw);
        }

        private static IList<UnifiedSegment> ParseArray(JArray array)
        {
            var result = new List<UnifiedSegment>(array.Count);
            foreach (var token in array)
            {
                if (!(token is JObject obj)) continue;
                var type = obj["type"]?.ToString() ?? string.Empty;
                var data = obj["data"] as JObject;
                result.Add(ParseSingleObject(type, data));
            }
            return result;
        }

        private static IList<UnifiedSegment> ParseCqString(string raw)
        {
            var result = new List<UnifiedSegment>();
            if (string.IsNullOrEmpty(raw)) return result;

            var lastIndex = 0;
            foreach (Match match in CqPattern.Matches(raw))
            {
                if (match.Index > lastIndex)
                {
                    var text = UnescapeCqText(raw.Substring(lastIndex, match.Index - lastIndex));
                    if (!string.IsNullOrEmpty(text))
                    {
                        result.Add(new TextSegment(text));
                    }
                }

                var cqType = match.Groups[1].Value;
                var paramBlock = match.Groups[2].Value;
                var data = new JObject();
                if (!string.IsNullOrEmpty(paramBlock))
                {
                    var parts = paramBlock.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (var part in parts)
                    {
                        var eqIdx = part.IndexOf('=');
                        if (eqIdx <= 0) continue;
                        var key = part.Substring(0, eqIdx).Trim();
                        var val = UnescapeCqParam(part.Substring(eqIdx + 1));
                        data[key] = val;
                    }
                }

                result.Add(ParseSingleObject(cqType, data));
                lastIndex = match.Index + match.Length;
            }

            if (lastIndex < raw.Length)
            {
                var trailing = UnescapeCqText(raw.Substring(lastIndex));
                if (!string.IsNullOrEmpty(trailing))
                {
                    result.Add(new TextSegment(trailing));
                }
            }

            return result;
        }

        private static UnifiedSegment ParseSingleObject(string type, JObject data)
        {
            switch (type)
            {
                case "text":
                    return new TextSegment(data?["text"]?.ToString() ?? string.Empty);

                case "at":
                    var qq = data?["qq"]?.ToString() ?? string.Empty;
                    if (string.Equals(qq, "all", StringComparison.OrdinalIgnoreCase))
                    {
                        return new MentionAllSegment();
                    }
                    return new MentionSegment
                    {
                        UserId = qq,
                        DisplayName = data?["name"]?.ToString()
                    };

                case "face":
                    return new FaceSegment
                    {
                        FaceId = data?["id"]?.ToString() ?? string.Empty
                    };

                case "image":
                    return new ImageSegment
                    {
                        Url = data?["url"]?.ToString(),
                        FileName = data?["file"]?.ToString(),
                        Summary = data?["summary"]?.ToString(),
                        Width = ParseOptionalInt(data?["width"]),
                        Height = ParseOptionalInt(data?["height"]),
                        IsSticker = string.Equals(data?["sub_type"]?.ToString(), "1", StringComparison.Ordinal)
                    };

                case "mface":
                    var mfaceSummary = data?["summary"]?.ToString();
                    return new ImageSegment
                    {
                        Url = data?["url"]?.ToString(),
                        Summary = string.IsNullOrEmpty(mfaceSummary) ? "[Sticker]" : mfaceSummary,
                        Width = ParseOptionalInt(data?["width"]),
                        Height = ParseOptionalInt(data?["height"]),
                        IsSticker = true
                    };

                case "reply":
                    return new ReplySegment
                    {
                        TargetMessageId = data?["id"]?.ToString() ?? string.Empty,
                        QuotedPreview = data?["text"]?.ToString()
                    };

                case "record":
                    var recordFile = data?["file"]?.ToString();
                    var recordUrl = data?["url"]?.ToString();
                    if (string.IsNullOrEmpty(recordUrl) && !string.IsNullOrEmpty(recordFile) && recordFile.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    {
                        recordUrl = recordFile;
                    }
                    return new AudioSegment
                    {
                        Url = recordUrl,
                        ResourceId = recordFile
                    };

                case "video":
                    var videoFile = data?["file"]?.ToString();
                    var videoUrl = data?["url"]?.ToString();
                    if (string.IsNullOrEmpty(videoUrl) && !string.IsNullOrEmpty(videoFile) && videoFile.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    {
                        videoUrl = videoFile;
                    }
                    return new VideoSegment
                    {
                        Url = videoUrl,
                        ResourceId = videoFile
                    };

                case "file":
                    return new FileSegment
                    {
                        FileId = data?["file_id"]?.ToString() ?? data?["file"]?.ToString() ?? string.Empty,
                        FileName = data?["name"]?.ToString() ?? data?["file"]?.ToString() ?? string.Empty,
                        FileSizeBytes = data?["file_size"]?.Value<long?>() ?? 0,
                        Url = data?["url"]?.ToString()
                    };

                case "forward":
                    var fwd = new ForwardSegment
                    {
                        ForwardId = data?["id"]?.ToString() ?? string.Empty
                    };
                    if (data?["content"] is JArray inlineNodes && inlineNodes.Count > 0)
                    {
                        var inlineList = ParseForwardNodes(inlineNodes);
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
                                var p = SegmentPreviewFormatter.ToSingleLinePreview(inlineList[i].GetPreviewText(), 42);
                                fwd.PreviewLines.Add($"{inlineList[i].SenderName}: {p}");
                            }
                        }
                    }
                    return fwd;

                case "json":
                    return new UnsupportedSegment
                    {
                        RawType = "json",
                        Description = FormatJsonCardDescription(data?["data"]?.ToString())
                    };

                case "markdown":
                    return new UnsupportedSegment
                    {
                        RawType = "markdown",
                        Description = data?["content"]?.ToString() ?? "[Markdown]"
                    };

                case "poke":
                    return new UnsupportedSegment
                    {
                        RawType = "poke",
                        Description = "[戳一戳]"
                    };

                default:
                    return new UnsupportedSegment
                    {
                        RawType = string.IsNullOrEmpty(type) ? "unknown" : type,
                        Description = data?["summary"]?.ToString() ?? data?["text"]?.ToString()
                    };
            }
        }

        public static IList<UnifiedMessage> ParseForwardNodes(JArray nodes)
        {
            var result = new List<UnifiedMessage>();
            if (nodes == null) return result;

            foreach (var token in nodes)
            {
                if (!(token is JObject node)) continue;
                var senderObj = node["sender"] as JObject ?? node["data"]?["sender"] as JObject;
                var nodeData = node["data"] as JObject ?? node;
                var senderId = senderObj?["user_id"]?.ToString() ?? nodeData["user_id"]?.ToString() ?? nodeData["uin"]?.ToString() ?? string.Empty;
                var senderName = senderObj?["card"]?.ToString();
                if (string.IsNullOrEmpty(senderName))
                {
                    senderName = senderObj?["nickname"]?.ToString() ?? nodeData["nickname"]?.ToString() ?? nodeData["name"]?.ToString() ?? senderId;
                }

                var segsToken = nodeData["message"] ?? nodeData["content"] ?? node["message"] ?? node["content"];
                var rawFallback = nodeData["raw_message"]?.ToString() ?? node["raw_message"]?.ToString() ?? string.Empty;
                var segments = Parse(segsToken, rawFallback);
                var ts = nodeData["time"]?.Value<long?>() ?? node["time"]?.Value<long?>() ?? 0;

                result.Add(new UnifiedMessage
                {
                    MessageId = nodeData["message_id"]?.ToString() ?? node["message_id"]?.ToString() ?? Guid.NewGuid().ToString("N"),
                    SenderId = senderId,
                    SenderName = senderName ?? string.Empty,
                    SenderAvatarUrl = !string.IsNullOrEmpty(senderId) ? $"https://q1.qlogo.cn/g?b=qq&nk={senderId}&s=100" : string.Empty,
                    Timestamp = TimeUtilities.FromUnixSeconds(ts),
                    Segments = segments,
                    FallbackText = rawFallback
                });
            }

            return result;
        }

        private static string FormatJsonCardDescription(string rawJson)
        {
            if (string.IsNullOrWhiteSpace(rawJson)) return "[卡片訊息]";
            try
            {
                var obj = JObject.Parse(rawJson);
                var prompt = obj["prompt"]?.ToString();
                var detail = obj["meta"]?["detail_1"] as JObject ?? obj["meta"]?["news"] as JObject;
                var title = detail?["title"]?.ToString();
                var desc = detail?["desc"]?.ToString();
                var url = detail?["qqdocurl"]?.ToString() ?? detail?["jumpUrl"]?.ToString();

                var parts = new List<string>();
                var trimmedPrompt = prompt?.Trim();
                var trimmedTitle = title?.Trim();
                var trimmedDesc = desc?.Trim();
                if (!string.IsNullOrWhiteSpace(trimmedPrompt)) parts.Add(trimmedPrompt);
                else if (!string.IsNullOrWhiteSpace(trimmedTitle)) parts.Add($"[卡片] {trimmedTitle}");

                if (!string.IsNullOrWhiteSpace(trimmedDesc))
                {
                    var alreadyInPrompt = !string.IsNullOrWhiteSpace(trimmedPrompt) &&
                        trimmedPrompt.IndexOf(trimmedDesc, StringComparison.OrdinalIgnoreCase) >= 0;
                    var promptInDesc = !string.IsNullOrWhiteSpace(trimmedPrompt) &&
                        trimmedDesc.IndexOf(trimmedPrompt, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (promptInDesc && parts.Count > 0)
                    {
                        parts[0] = trimmedDesc;
                    }
                    else if (!alreadyInPrompt)
                    {
                        parts.Add(trimmedDesc);
                    }
                }
                if (!string.IsNullOrWhiteSpace(url)) parts.Add(url.Trim());

                return parts.Count > 0 ? string.Join("\n", parts) : "[卡片訊息]";
            }
            catch
            {
                return "[卡片訊息]";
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
                        array.Add(new JObject
                        {
                            ["type"] = "at",
                            ["data"] = new JObject { ["qq"] = m.UserId }
                        });
                        break;

                    case MentionAllSegment _:
                        array.Add(new JObject
                        {
                            ["type"] = "at",
                            ["data"] = new JObject { ["qq"] = "all" }
                        });
                        break;

                    case FaceSegment f:
                        array.Add(new JObject
                        {
                            ["type"] = "face",
                            ["data"] = new JObject { ["id"] = f.FaceId }
                        });
                        break;

                    case ImageSegment img:
                        var fileVal = !string.IsNullOrEmpty(img.Base64Data)
                            ? $"base64://{img.Base64Data}"
                            : img.Url ?? img.FileName ?? string.Empty;
                        var imgData = new JObject { ["file"] = fileVal };
                        if (img.IsSticker)
                        {
                            imgData["sub_type"] = "1";
                        }
                        array.Add(new JObject
                        {
                            ["type"] = "image",
                            ["data"] = imgData
                        });
                        break;

                    case ReplySegment r:
                        array.Add(new JObject
                        {
                            ["type"] = "reply",
                            ["data"] = new JObject { ["id"] = r.TargetMessageId }
                        });
                        break;

                    case AudioSegment aud:
                        var audioVal = !string.IsNullOrEmpty(aud.Base64Data)
                            ? $"base64://{aud.Base64Data}"
                            : aud.Url ?? aud.ResourceId ?? string.Empty;
                        array.Add(new JObject
                        {
                            ["type"] = "record",
                            ["data"] = new JObject { ["file"] = audioVal }
                        });
                        break;
                }
            }

            return array;
        }

        private static string UnescapeCqText(string input)
        {
            return input
                .Replace("&#91;", "[")
                .Replace("&#93;", "]")
                .Replace("&amp;", "&");
        }

        private static string UnescapeCqParam(string input)
        {
            return UnescapeCqText(input).Replace("&#44;", ",");
        }

        private static int ParseOptionalInt(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return 0;
            return int.TryParse(token.ToString(), out var val) && val > 0 ? val : 0;
        }
    }
}
