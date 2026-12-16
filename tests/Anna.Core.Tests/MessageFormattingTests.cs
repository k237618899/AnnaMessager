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
    }
}
