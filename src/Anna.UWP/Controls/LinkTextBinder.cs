using System;
using Windows.System;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Documents;
using Windows.UI.Xaml.Media;
using Anna.Core.Domain;

namespace Anna.UWP.Controls
{
    public static class LinkTextBinder
    {
        private static readonly SolidColorBrush SelfLinkBrush = new SolidColorBrush(Color.FromArgb(255, 220, 235, 255));
        private static readonly SolidColorBrush OtherLinkBrush = new SolidColorBrush(Color.FromArgb(255, 21, 101, 192));

        public static readonly DependencyProperty FormattedTextProperty =
            DependencyProperty.RegisterAttached(
                "FormattedText",
                typeof(string),
                typeof(LinkTextBinder),
                new PropertyMetadata(string.Empty, OnFormattedTextChanged));

        private static readonly DependencyProperty IsHookedProperty =
            DependencyProperty.RegisterAttached(
                "IsHooked",
                typeof(bool),
                typeof(LinkTextBinder),
                new PropertyMetadata(false));

        private static readonly DependencyProperty RenderedStateKeyProperty =
            DependencyProperty.RegisterAttached(
                "RenderedStateKey",
                typeof(string),
                typeof(LinkTextBinder),
                new PropertyMetadata(null));

        public static string GetFormattedText(DependencyObject obj) => (string)obj.GetValue(FormattedTextProperty);
        public static void SetFormattedText(DependencyObject obj, string value) => obj.SetValue(FormattedTextProperty, value);

        private static void OnFormattedTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var rtb = d as RichTextBlock;
            if (rtb == null) return;

            if (!(bool)rtb.GetValue(IsHookedProperty))
            {
                rtb.SetValue(IsHookedProperty, true);
                rtb.DataContextChanged += (_, __) => Render(rtb);
            }

            Render(rtb);
        }

        private static void Render(RichTextBlock rtb)
        {
            var text = GetFormattedText(rtb) ?? string.Empty;
            var isFromSelf = rtb.DataContext is UnifiedMessage msg && msg.IsFromSelf;
            var stateKey = $"{(isFromSelf ? '1' : '0')}|{text}";
            if (string.Equals(rtb.GetValue(RenderedStateKeyProperty) as string, stateKey, StringComparison.Ordinal))
            {
                return;
            }
            rtb.SetValue(RenderedStateKeyProperty, stateKey);

            rtb.Blocks.Clear();
            var paragraph = new Paragraph();

            var parts = LinkTextParser.Parse(text);
            var linkBrush = isFromSelf ? SelfLinkBrush : OtherLinkBrush;

            foreach (var part in parts)
            {
                if (part.IsLink && part.Uri != null)
                {
                    var targetUri = part.Uri;
                    var link = new Hyperlink
                    {
                        Foreground = linkBrush
                    };
                    link.Inlines.Add(new Run { Text = part.Text });
                    link.Click += async (_, __) =>
                    {
                        try
                        {
                            await Launcher.LaunchUriAsync(targetUri);
                        }
                        catch
                        {
                        }
                    };
                    paragraph.Inlines.Add(link);
                }
                else
                {
                    paragraph.Inlines.Add(new Run { Text = part.Text });
                }
            }

            rtb.Blocks.Add(paragraph);
        }
    }
}
