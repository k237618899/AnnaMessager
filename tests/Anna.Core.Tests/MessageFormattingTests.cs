using System.Collections.Generic;
using Anna.Core.Domain;
using Xunit;

namespace Anna.Core.Tests
{
    public sealed class MessageFormattingTests
    {
        [Fact]
        public void FormatNonImagePreview_Excludes_Image_Placeholder_When_Text_Present()
        {
            var mixedMsg = new UnifiedMessage
            {
                Segments = new List<UnifiedSegment>
                {
                    new TextSegment("Look at this "),
                    new ImageSegment { Url = "https://img.test/a.png" },
                    new FaceSegment { FaceId = "14" }
                }
            };

            Assert.Equal("Look at this [Face:14]", SegmentPreviewFormatter.FormatNonImagePreview(mixedMsg));

            var imageOnlyMsg = new UnifiedMessage
            {
                Segments = new List<UnifiedSegment>
                {
                    new ImageSegment { Url = "https://img.test/only.png" }
                }
            };

            Assert.Equal(string.Empty, SegmentPreviewFormatter.FormatNonImagePreview(imageOnlyMsg));

            var recalledMsg = new UnifiedMessage
            {
                SendState = MessageSendState.Recalled,
                Segments = new List<UnifiedSegment>
                {
                    new TextSegment("hidden")
                }
            };

            Assert.Equal("[Message recalled]", SegmentPreviewFormatter.FormatNonImagePreview(recalledMsg));

            var replyMsg = new UnifiedMessage
            {
                Segments = new List<UnifiedSegment>
                {
                    new ReplySegment { TargetMessageId = "10", SenderName = "Alice", QuotedPreview = "Original" },
                    new TextSegment(" Reply text"),
                    new ImageSegment { Url = "https://img.test/x.png" }
                }
            };

            Assert.Equal("Reply text", SegmentPreviewFormatter.FormatBubbleBodyText(replyMsg));
            Assert.Equal("[Reply Alice: Original] Reply text", SegmentPreviewFormatter.FormatNonImagePreview(replyMsg));
        }

        [Fact]
        public void LinkTextParser_Extracts_Urls_And_Preserves_Punctuation()
        {
            var parts = LinkTextParser.Parse("See https://github.com/k237618899/AnnaMessager，和 https://en.wikipedia.org/wiki/QQ_(software)!");
            Assert.Equal(5, parts.Count);
            Assert.Equal("See ", parts[0].Text);
            Assert.False(parts[0].IsLink);

            Assert.Equal("https://github.com/k237618899/AnnaMessager", parts[1].Text);
            Assert.True(parts[1].IsLink);
            Assert.Equal("https://github.com/k237618899/AnnaMessager", parts[1].Uri!.AbsoluteUri);

            Assert.Equal("，和 ", parts[2].Text);
            Assert.False(parts[2].IsLink);

            Assert.Equal("https://en.wikipedia.org/wiki/QQ_(software)", parts[3].Text);
            Assert.True(parts[3].IsLink);

            Assert.Equal("!", parts[4].Text);
            Assert.False(parts[4].IsLink);
        }
    }
}
