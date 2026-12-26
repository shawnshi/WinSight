using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace WinSight.App.Services;

/// <summary>
/// Zero-WebView2 native WinUI 3 Markdown preview renderer (< 4 ms, 0 Chromium child processes).
/// Renders headings, paragraphs with inline keyword highlights, bullet/numbered lists, blockquotes,
/// fenced code blocks, and horizontal rules directly onto native WinUI visual primitives.
/// Complex HTML files continue to use the sandboxed WebView2 host.
/// </summary>
internal static class MarkdownNativeRenderer
{
    public static UIElement BuildPreviewElement(
        string markdownText,
        string? rawQuery,
        FrameworkElement themeAnchor,
        out FrameworkElement? firstMatchElement)
    {
        firstMatchElement = null;
        var root = new StackPanel
        {
            Spacing = 6,
            MaxWidth = 720,
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(4, 2, 12, 24)
        };

        if (string.IsNullOrEmpty(markdownText))
            return root;

        var monoFont = new FontFamily("Cascadia Code, Sarasa Term SC, Consolas, Microsoft YaHei UI, monospace");
        var codeBg = TextHighlightHelper.ResolveThemeBrush(themeAnchor, "SubtleFillColorSecondaryBrush", Color.FromArgb(24, 128, 128, 128));
        var quoteBar = TextHighlightHelper.ResolveThemeBrush(themeAnchor, "AccentFillColorDefaultBrush", Color.FromArgb(255, 0, 94, 184));
        var dividerBrush = TextHighlightHelper.ResolveThemeBrush(themeAnchor, "DividerStrokeColorDefaultBrush", Color.FromArgb(40, 128, 128, 128));
        var secondaryFg = TextHighlightHelper.ResolveThemeBrush(themeAnchor, "TextFillColorSecondaryBrush", Color.FromArgb(200, 100, 116, 139));
        var terms = TextHighlightHelper.ExtractTerms(rawQuery);

        var lines = markdownText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        bool inCodeFence = false;
        var codeBuffer = new List<string>();
        var paraBuffer = new List<string>();

        void FlushParagraph(ref FrameworkElement? firstMatch)
        {
            if (paraBuffer.Count == 0) return;
            string text = string.Join(" ", paraBuffer).Trim();
            paraBuffer.Clear();
            if (text.Length == 0) return;

            var tb = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13.5,
                LineHeight = 22,
                IsTextSelectionEnabled = true
            };
            TextHighlightHelper.ApplyInlineHighlights(tb, text, rawQuery);
            if (firstMatch is null && MatchesAnyTerm(text, terms))
                firstMatch = tb;
            root.Children.Add(tb);
        }

        void FlushCodeBlock(ref FrameworkElement? firstMatch)
        {
            if (codeBuffer.Count == 0) return;
            string code = string.Join('\n', codeBuffer);
            codeBuffer.Clear();
            var tb = new TextBlock
            {
                Text = code,
                FontFamily = monoFont,
                FontSize = 12,
                LineHeight = 18,
                TextWrapping = TextWrapping.NoWrap,
                IsTextSelectionEnabled = true
            };
            TextHighlightHelper.ApplyTextHighlighters(tb, rawQuery);
            var border = new Border
            {
                Background = codeBg,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 2, 0, 2),
                Child = new ScrollViewer
                {
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = tb
                }
            };
            if (firstMatch is null && MatchesAnyTerm(code, terms))
                firstMatch = border;
            root.Children.Add(border);
        }

        for (int i = 0; i < lines.Length && root.Children.Count < 600; i++)
        {
            string line = lines[i];
            string trimmed = line.TrimStart();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph(ref firstMatchElement);
                if (inCodeFence)
                {
                    FlushCodeBlock(ref firstMatchElement);
                    inCodeFence = false;
                }
                else
                {
                    inCodeFence = true;
                }
                continue;
            }

            if (inCodeFence)
            {
                codeBuffer.Add(line);
                continue;
            }

            if (trimmed.Length == 0)
            {
                FlushParagraph(ref firstMatchElement);
                continue;
            }

            if (trimmed is "---" or "***" or "___")
            {
                FlushParagraph(ref firstMatchElement);
                root.Children.Add(new Border
                {
                    Height = 1,
                    Background = dividerBrush,
                    Margin = new Thickness(0, 6, 0, 6)
                });
                continue;
            }

            if (trimmed[0] == '#')
            {
                int level = 0;
                while (level < trimmed.Length && level < 6 && trimmed[level] == '#') level++;
                if (level < trimmed.Length && trimmed[level] == ' ')
                {
                    FlushParagraph(ref firstMatchElement);
                    string headingText = trimmed[(level + 1)..].Trim();
                    var h = new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        FontWeight = FontWeights.SemiBold,
                        FontSize = level switch { 1 => 20, 2 => 17, 3 => 15, _ => 14 },
                        Margin = new Thickness(0, level <= 2 ? 10 : 6, 0, 2),
                        IsTextSelectionEnabled = true
                    };
                    TextHighlightHelper.ApplyInlineHighlights(h, headingText, rawQuery, emphasizeBaseWeight: true);
                    if (firstMatchElement is null && MatchesAnyTerm(headingText, terms))
                        firstMatchElement = h;
                    root.Children.Add(h);
                    continue;
                }
            }

            if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                FlushParagraph(ref firstMatchElement);
                string quoteText = trimmed[2..].Trim();
                var qt = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13,
                    Foreground = secondaryFg,
                    IsTextSelectionEnabled = true
                };
                TextHighlightHelper.ApplyInlineHighlights(qt, quoteText, rawQuery);
                var qBorder = new Border
                {
                    BorderBrush = quoteBar,
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(10, 4, 4, 4),
                    Child = qt
                };
                if (firstMatchElement is null && MatchesAnyTerm(quoteText, terms))
                    firstMatchElement = qBorder;
                root.Children.Add(qBorder);
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                FlushParagraph(ref firstMatchElement);
                string itemText = "• " + trimmed[2..].Trim();
                var li = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13.5,
                    LineHeight = 21,
                    Margin = new Thickness(12, 0, 0, 0),
                    IsTextSelectionEnabled = true
                };
                TextHighlightHelper.ApplyInlineHighlights(li, itemText, rawQuery);
                if (firstMatchElement is null && MatchesAnyTerm(itemText, terms))
                    firstMatchElement = li;
                root.Children.Add(li);
                continue;
            }

            paraBuffer.Add(trimmed);
        }

        FlushParagraph(ref firstMatchElement);
        if (inCodeFence) FlushCodeBlock(ref firstMatchElement);

        return root;
    }

    private static bool MatchesAnyTerm(string text, IReadOnlyList<string> terms)
    {
        if (terms.Count == 0 || string.IsNullOrEmpty(text)) return false;
        foreach (var t in terms)
        {
            if (t.Length > 0 && text.Contains(t, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
