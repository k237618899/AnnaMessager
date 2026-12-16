using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Anna.Core.Domain
{
    public sealed class LinkTextPart
    {
        public string Text { get; set; } = string.Empty;
        public bool IsLink { get; set; }
        public Uri Uri { get; set; }
    }

    public static class LinkTextParser
    {
        private static readonly Regex UrlRegex = new Regex(
            @"https?://[A-Za-z0-9\-._~:/?#\[\]@!$&'()*+,;=%]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private const string TrailingTrimChars = ".,;:!?'\")]}>";

        public static IReadOnlyList<LinkTextPart> Parse(string text)
        {
            var result = new List<LinkTextPart>();
            if (string.IsNullOrEmpty(text))
            {
                return result;
            }

            if (text.IndexOf("http", StringComparison.OrdinalIgnoreCase) < 0)
            {
                result.Add(new LinkTextPart { Text = text, IsLink = false });
                return result;
            }

            var matches = UrlRegex.Matches(text);
            if (matches.Count == 0)
            {
                result.Add(new LinkTextPart { Text = text, IsLink = false });
                return result;
            }

            var cursor = 0;
            foreach (Match match in matches)
            {
                if (match.Index > cursor)
                {
                    result.Add(new LinkTextPart
                    {
                        Text = text.Substring(cursor, match.Index - cursor),
                        IsLink = false
                    });
                }

                var rawUrl = match.Value;
                var cleanUrl = TrimTrailingPunctuation(rawUrl);

                if (Uri.TryCreate(cleanUrl, UriKind.Absolute, out var uri) &&
                    (string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add(new LinkTextPart
                    {
                        Text = cleanUrl,
                        IsLink = true,
                        Uri = uri
                    });
                }
                else
                {
                    result.Add(new LinkTextPart
                    {
                        Text = cleanUrl,
                        IsLink = false
                    });
                }

                if (cleanUrl.Length < rawUrl.Length)
                {
                    result.Add(new LinkTextPart
                    {
                        Text = rawUrl.Substring(cleanUrl.Length),
                        IsLink = false
                    });
                }

                cursor = match.Index + match.Length;
            }

            if (cursor < text.Length)
            {
                result.Add(new LinkTextPart
                {
                    Text = text.Substring(cursor),
                    IsLink = false
                });
            }

            return result;
        }

        private static string TrimTrailingPunctuation(string url)
        {
            if (string.IsNullOrEmpty(url)) return url;
            var end = url.Length;
            while (end > 0)
            {
                var ch = url[end - 1];
                if (TrailingTrimChars.IndexOf(ch) < 0)
                {
                    break;
                }

                if (ch == ')')
                {
                    var openCount = 0;
                    var closeCount = 0;
                    for (int i = 0; i < end; i++)
                    {
                        if (url[i] == '(') openCount++;
                        else if (url[i] == ')') closeCount++;
                    }
                    if (closeCount <= openCount)
                    {
                        break;
                    }
                }

                end--;
            }

            return end == url.Length ? url : url.Substring(0, end);
        }
    }
}
