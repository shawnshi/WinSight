using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace WinSight.App.Services;

/// <summary>
/// Shared query-term highlighter that strips search operators, merges overlapping CJK/ASCII spans,
/// and resolves theme-appropriate highlight brushes against the owning UI element.
/// </summary>
internal static partial class TextHighlightHelper
{
    private static readonly AccessibilitySettings Accessibility = new();

    [GeneratedRegex(@"(?:^|\s)(?:type|code|folder1?|folder2|folder3|sheet|amount|date|project|version|model|cell|name|ext|项目|项目编号|项目编码|金额|日期|版本|型号|工作表|单元格|文件名|目录):(?:""[^""]*""?|[^\s]+)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OperatorStripRegex();

    [GeneratedRegex(@"(?:^|\s)code:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodePrefixRegex();

    public static IReadOnlyList<string> ExtractTerms(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery)) return [];
        var stripped = CodePrefixRegex().Replace(rawQuery, " ");
        stripped = OperatorStripRegex().Replace(stripped, " ").Trim();
        if (string.IsNullOrWhiteSpace(stripped)) return [];

        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in stripped.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var clean = part.Trim('"', '\'', '，', '。', ',', ';', '（', '）', '(', ')');
            if (clean.Length >= 1) terms.Add(clean);
            if (clean.Length >= 4 && IsAllCjk(clean))
            {
                for (int i = 0; i <= clean.Length - 2; i += 2)
                    terms.Add(clean.Substring(i, 2));
            }
        }
        return terms.OrderByDescending(t => t.Length).ToArray();
    }

    private static bool IsAllCjk(string s)
    {
        foreach (char c in s)
            if (c < 0x4E00 || c > 0x9FFF) return false;
        return true;
    }

    private static List<(int Start, int Length)> FindMergedRanges(string text, IReadOnlyList<string> terms, int maxRanges = 48)
    {
        if (string.IsNullOrEmpty(text) || terms.Count == 0) return [];
        var raw = new List<(int Start, int End)>();
        foreach (var term in terms)
        {
            int idx = 0;
            while (idx < text.Length)
            {
                int found = text.IndexOf(term, idx, StringComparison.OrdinalIgnoreCase);
                if (found < 0) break;
                raw.Add((found, found + term.Length));
                idx = found + Math.Max(1, term.Length);
                if (raw.Count >= maxRanges * 2) break;
            }
            if (raw.Count >= maxRanges * 2) break;
        }
        if (raw.Count == 0) return [];

        raw.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.End.CompareTo(a.End));
        var merged = new List<(int Start, int Length)>(Math.Min(raw.Count, maxRanges));
        int curStart = raw[0].Start;
        int curEnd = raw[0].End;
        for (int i = 1; i < raw.Count; i++)
        {
            var (s, e) = raw[i];
            if (s <= curEnd)
            {
                if (e > curEnd) curEnd = e;
            }
            else
            {
                merged.Add((curStart, curEnd - curStart));
                if (merged.Count >= maxRanges) return merged;
                curStart = s;
                curEnd = e;
            }
        }
        merged.Add((curStart, curEnd - curStart));
        return merged;
    }

    public static void ApplyTextHighlighters(TextBlock? block, string? rawQuery)
    {
        if (block is null) return;
        block.TextHighlighters.Clear();
        if (string.IsNullOrWhiteSpace(rawQuery) || string.IsNullOrEmpty(block.Text)) return;

        var terms = ExtractTerms(rawQuery);
        var ranges = FindMergedRanges(block.Text, terms, 64);
        if (ranges.Count == 0) return;

        var highlighter = new TextHighlighter
        {
            Background = ResolveThemeBrush(block, "WsMatchHighlightFillBrush", Color.FromArgb(82, 234, 179, 8))
        };
        if (Accessibility.HighContrast
            && TryGetResourceBrush(block, "SystemColorHighlightColorBrush", out var hcBg)
            && TryGetResourceBrush(block, "SystemColorHighlightTextColorBrush", out var hcFg))
        {
            highlighter.Background = hcBg;
            highlighter.Foreground = hcFg;
        }

        foreach (var (start, length) in ranges)
            highlighter.Ranges.Add(new TextRange { StartIndex = start, Length = length });

        if (highlighter.Ranges.Count > 0)
            block.TextHighlighters.Add(highlighter);
    }

    public static void ApplyInlineHighlights(TextBlock? block, string? text, string? rawQuery, bool emphasizeBaseWeight = false)
    {
        if (block is null) return;
        var content = text ?? string.Empty;
        block.Inlines.Clear();
        if (string.IsNullOrEmpty(content))
        {
            block.Text = string.Empty;
            return;
        }

        var terms = ExtractTerms(rawQuery);
        var ranges = FindMergedRanges(content, terms, 24);
        if (ranges.Count == 0)
        {
            block.Text = content;
            return;
        }

        var accentBrush = Accessibility.HighContrast
            && TryGetResourceBrush(block, "SystemColorHighlightColorBrush", out var hcAccent)
                ? hcAccent
                : ResolveThemeBrush(block, "AccentTextFillColorPrimaryBrush", Color.FromArgb(255, 0, 94, 184));
        int cursor = 0;
        foreach (var (start, length) in ranges)
        {
            if (start > cursor)
                block.Inlines.Add(new Run { Text = content[cursor..start] });

            var matchRun = new Run
            {
                Text = content.Substring(start, length),
                Foreground = accentBrush,
                FontWeight = emphasizeBaseWeight ? FontWeights.Bold : FontWeights.SemiBold
            };
            block.Inlines.Add(matchRun);
            cursor = start + length;
        }
        if (cursor < content.Length)
            block.Inlines.Add(new Run { Text = content[cursor..] });
    }

    internal static Brush ResolveThemeBrush(FrameworkElement anchor, string key, Color fallbackColor)
    {
        if (TryGetResourceBrush(anchor, key, out var brush)) return brush;
        return new SolidColorBrush(fallbackColor);
    }

    internal static bool TryGetResourceBrush(FrameworkElement? anchor, string key, out Brush brush)
    {
        for (DependencyObject? cur = anchor; cur is not null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is FrameworkElement fe && fe.Resources.TryGetValue(key, out var local) && local is Brush lb)
            {
                brush = lb;
                return true;
            }
        }
        if (Application.Current?.Resources.TryGetValue(key, out var appRes) == true && appRes is Brush ab)
        {
            brush = ab;
            return true;
        }
        brush = null!;
        return false;
    }
}
