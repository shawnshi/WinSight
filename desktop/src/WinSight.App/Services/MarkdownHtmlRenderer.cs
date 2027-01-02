using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace WinSight.App.Services;

/// <summary>
/// Pure-C# Markdown-to-HTML renderer and local HTML sanitizer for offline, script-free WinSight previews.
/// Intentionally depends only on the .NET BCL so UI harnesses and CLI test suites can compile it directly.
/// </summary>
public static partial class MarkdownHtmlRenderer
{
    private static volatile bool codePagesRegistered;
    private static readonly char[] QuerySeparators = [' ', '\t', '\r', '\n', ',', '，', '。', '；', ';', ':', '：', '(', ')', '（', '）', '[', ']', '【', '】', '"', '\'', '“', '”'];

    public static string DecodeFileBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return string.Empty;

        if (bytes.Length >= 2)
        {
            if (bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Encoding.Unicode.GetString(bytes[2..(bytes.Length & ~1)]);
            if (bytes[0] == 0xFE && bytes[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(bytes[2..(bytes.Length & ~1)]);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            bytes = bytes[3..];

        var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        try
        {
            return utf8Strict.GetString(bytes);
        }
        catch (DecoderFallbackException) { }

        if (LooksLikeGb18030(bytes))
        {
            if (!codePagesRegistered)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                codePagesRegistered = true;
            }
            try
            {
                var gbStrict = Encoding.GetEncoding(54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                return gbStrict.GetString(bytes);
            }
            catch (ArgumentException) { }
        }

        return Encoding.Latin1.GetString(bytes);
    }

    private static bool LooksLikeGb18030(ReadOnlySpan<byte> bytes)
    {
        int highPairs = 0, asciiTrailPairs = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            if (b < 0x80) continue;
            if (b < 0x81 || b > 0xFE || i + 1 >= bytes.Length) return false;
            byte trail = bytes[i + 1];
            if (trail >= 0x40 && trail <= 0x7E)
            {
                if (b <= 0xA0) return false;
                asciiTrailPairs++;
                i++;
            }
            else if (trail >= 0x80 && trail <= 0xFE && trail != 0x7F)
            {
                highPairs++;
                i++;
            }
            else if (trail >= 0x30 && trail <= 0x39 && i + 3 < bytes.Length
                && bytes[i + 2] >= 0x81 && bytes[i + 2] <= 0xFE
                && bytes[i + 3] >= 0x30 && bytes[i + 3] <= 0x39)
            {
                highPairs++;
                i += 3;
            }
            else
            {
                return false;
            }
        }
        return highPairs > 0 && highPairs >= asciiTrailPairs;
    }

    public static string RenderMarkdownToHtmlDocument(string markdown, bool darkTheme, string? highlightQuery = null, string? infoBanner = null)
    {
        string normalized = (markdown ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var body = new StringBuilder(Math.Max(512, normalized.Length * 2));
        var terms = ExtractHighlightTerms(highlightQuery);

        int idx = 0;
        if (lines.Length >= 3 && lines[0].Trim() == "---")
        {
            int endFm = -1;
            for (int k = 1; k < Math.Min(lines.Length, 40); k++)
            {
                string t = lines[k].Trim();
                if (t is "---" or "...") { endFm = k; break; }
            }
            if (endFm > 0)
            {
                body.Append("<div class=\"frontmatter\">");
                for (int k = 1; k < endFm; k++)
                {
                    string fmLine = lines[k].Trim();
                    if (fmLine.Length == 0) continue;
                    body.Append("<div>").Append(WebUtility.HtmlEncode(fmLine)).Append("</div>");
                }
                body.Append("</div>\n");
                idx = endFm + 1;
            }
        }

        if (!string.IsNullOrWhiteSpace(infoBanner))
            body.Append("<div class=\"preview-banner\">").Append(WebUtility.HtmlEncode(infoBanner)).Append("</div>\n");

        var paragraph = new List<string>();
        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            string joined = string.Join(" ", paragraph.Select(p => p.Trim()));
            body.Append("<p>").Append(FormatInlineWithHighlight(joined, terms)).Append("</p>\n");
            paragraph.Clear();
        }

        while (idx < lines.Length)
        {
            string line = lines[idx];
            string trimmed = line.Trim();

            if (trimmed.Length == 0)
            {
                FlushParagraph();
                idx++;
                continue;
            }

            if (TryParseFenceStart(trimmed, out string fenceMarker, out string lang))
            {
                FlushParagraph();
                idx++;
                var codeLines = new List<string>();
                while (idx < lines.Length && !lines[idx].TrimStart().StartsWith(fenceMarker, StringComparison.Ordinal))
                {
                    codeLines.Add(lines[idx]);
                    idx++;
                }
                if (idx < lines.Length) idx++;
                body.Append("<div class=\"code-block\">");
                if (!string.IsNullOrWhiteSpace(lang))
                    body.Append("<div class=\"code-lang\">").Append(WebUtility.HtmlEncode(lang)).Append("</div>");
                body.Append("<pre><code>").Append(WebUtility.HtmlEncode(string.Join("\n", codeLines))).Append("</code></pre></div>\n");
                continue;
            }

            if (TryParseHeading(trimmed, out int level, out string headingText))
            {
                FlushParagraph();
                body.Append($"<h{level}>").Append(FormatInlineWithHighlight(headingText, terms)).Append($"</h{level}>\n");
                idx++;
                continue;
            }

            if (IsHorizontalRule(trimmed))
            {
                FlushParagraph();
                body.Append("<hr/>\n");
                idx++;
                continue;
            }

            if (idx + 1 < lines.Length && IsTableRow(trimmed) && IsTableSeparator(lines[idx + 1].Trim()))
            {
                FlushParagraph();
                var headers = SplitTableCells(trimmed);
                idx += 2;
                body.Append("<div class=\"table-wrap\"><table><thead><tr>");
                foreach (var h in headers)
                    body.Append("<th>").Append(FormatInlineWithHighlight(h, terms)).Append("</th>");
                body.Append("</tr></thead><tbody>");
                while (idx < lines.Length && IsTableRow(lines[idx].Trim()))
                {
                    var cells = SplitTableCells(lines[idx].Trim());
                    body.Append("<tr>");
                    for (int c = 0; c < Math.Max(headers.Count, cells.Count); c++)
                    {
                        string val = c < cells.Count ? cells[c] : string.Empty;
                        body.Append("<td>").Append(FormatInlineWithHighlight(val, terms)).Append("</td>");
                    }
                    body.Append("</tr>");
                    idx++;
                }
                body.Append("</tbody></table></div>\n");
                continue;
            }

            if (trimmed.StartsWith('>'))
            {
                FlushParagraph();
                var quoteLines = new List<string>();
                while (idx < lines.Length && lines[idx].TrimStart().StartsWith('>'))
                {
                    string q = lines[idx].TrimStart();
                    q = q.Length > 1 && q[1] == ' ' ? q[2..] : q[1..];
                    quoteLines.Add(q);
                    idx++;
                }
                body.Append("<blockquote><p>").Append(FormatInlineWithHighlight(string.Join("<br/>", quoteLines), terms)).Append("</p></blockquote>\n");
                continue;
            }

            if (TryParseListItem(trimmed, out bool ordered, out string itemText))
            {
                FlushParagraph();
                string tag = ordered ? "ol" : "ul";
                body.Append($"<{tag}>");
                while (idx < lines.Length && TryParseListItem(lines[idx].Trim(), out bool nextOrdered, out string nextText) && nextOrdered == ordered)
                {
                    if (nextText.StartsWith("[ ] ", StringComparison.Ordinal))
                        body.Append("<li class=\"task\"><span class=\"chk\">☐</span> ").Append(FormatInlineWithHighlight(nextText[4..], terms)).Append("</li>");
                    else if (nextText.StartsWith("[x] ", StringComparison.OrdinalIgnoreCase))
                        body.Append("<li class=\"task done\"><span class=\"chk\">☑</span> ").Append(FormatInlineWithHighlight(nextText[4..], terms)).Append("</li>");
                    else
                        body.Append("<li>").Append(FormatInlineWithHighlight(nextText, terms)).Append("</li>");
                    idx++;
                }
                body.Append($"</{tag}>\n");
                continue;
            }

            paragraph.Add(line);
            idx++;
        }

        FlushParagraph();

        string css = BuildPaperCss(darkTheme);
        return $$"""
            <!doctype html>
            <html lang="zh-CN">
            <head>
            <meta charset="utf-8"/>
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:;"/>
            <style>{{css}}</style>
            </head>
            <body>
            <article class="ws-md">
            {{body}}
            </article>
            </body>
            </html>
            """;
    }

    public static string PrepareSandboxedLocalHtml(string rawHtml, bool darkTheme, string? infoBanner = null)
    {
        string html = rawHtml ?? string.Empty;
        html = DangerousTagBlockRegex().Replace(html, string.Empty);
        html = DangerousSingleTagRegex().Replace(html, string.Empty);
        html = RefreshMetaRegex().Replace(html, string.Empty);
        html = InlineEventAttrRegex().Replace(html, string.Empty);
        html = UnsafeSchemeAttrRegex().Replace(html, " href=\"#blocked\"");
        html = SrcdocAttrRegex().Replace(html, " data-srcdoc-blocked=\"true\"");

        const string cspMeta = "<meta charset=\"utf-8\"/><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline' data:; img-src data:; font-src data:; media-src 'none'; object-src 'none'; frame-src 'none'; connect-src 'none'; script-src 'none';\"/>";
        string baseStyle = darkTheme
            ? "<style id=\"ws-preview-guard\">html{color-scheme:dark;}body{margin:16px 20px;font-family:'Segoe UI Variable Text','Microsoft YaHei UI',sans-serif;line-height:1.6;overflow-wrap:anywhere;background:#1e1f22;color:#e6e8ec;}table{border-collapse:collapse;max-width:100%;}pre,code{white-space:pre-wrap;word-break:break-word;}.ws-banner{margin:0 0 12px;padding:6px 10px;border-radius:6px;font-size:12px;background:#2a2d34;color:#cbd5e1;border:1px solid #3c404a;}</style>"
            : "<style id=\"ws-preview-guard\">html{color-scheme:light;}body{margin:16px 20px;font-family:'Segoe UI Variable Text','Microsoft YaHei UI',sans-serif;line-height:1.6;overflow-wrap:anywhere;background:#ffffff;color:#1f2328;}table{border-collapse:collapse;max-width:100%;}pre,code{white-space:pre-wrap;word-break:break-word;}.ws-banner{margin:0 0 12px;padding:6px 10px;border-radius:6px;font-size:12px;background:#f3f6fb;color:#334155;border:1px solid #d8e1ee;}</style>";

        string bannerHtml = string.IsNullOrWhiteSpace(infoBanner)
            ? string.Empty
            : $"<div class=\"ws-banner\">{WebUtility.HtmlEncode(infoBanner)}</div>";

        var headMatch = HeadOpenRegex().Match(html);
        if (headMatch.Success)
        {
            int insertPos = headMatch.Index + headMatch.Length;
            html = html.Insert(insertPos, "\n" + cspMeta + "\n" + baseStyle + "\n");
            if (!string.IsNullOrEmpty(bannerHtml))
            {
                var bodyMatch = BodyOpenRegex().Match(html);
                if (bodyMatch.Success)
                    html = html.Insert(bodyMatch.Index + bodyMatch.Length, bannerHtml);
            }
            return html;
        }

        if (HtmlOpenRegex().IsMatch(html))
        {
            var htmlMatch = HtmlOpenRegex().Match(html);
            return html.Insert(htmlMatch.Index + htmlMatch.Length, $"<head>{cspMeta}{baseStyle}</head>{bannerHtml}");
        }

        return $"<!doctype html><html><head>{cspMeta}{baseStyle}</head><body>{bannerHtml}{html}</body></html>";
    }

    private static string BuildPaperCss(bool darkTheme) => darkTheme
        ? """
          :root { color-scheme: dark; }
          html, body { margin: 0; padding: 0; background: #1e1f22; color: #e6e8ec; font-family: 'Segoe UI Variable Text', 'Microsoft YaHei UI', sans-serif; font-size: 14px; line-height: 1.72; }
          .ws-md { max-width: 860px; margin: 0 auto; padding: 18px 22px 28px; overflow-wrap: anywhere; }
          .frontmatter { margin: 0 0 14px; padding: 10px 12px; border-radius: 8px; background: #262930; border: 1px solid #353944; font-family: 'Cascadia Code', Consolas, monospace; font-size: 12px; color: #b8c2d3; }
          .preview-banner { margin: 0 0 14px; padding: 7px 11px; border-radius: 6px; background: #262b36; border: 1px solid #384152; color: #cbd5e1; font-size: 12px; }
          h1, h2, h3, h4, h5, h6 { margin: 1.15em 0 0.45em; font-weight: 650; line-height: 1.3; color: #f3f5f8; }
          h1 { font-size: 1.55em; padding-bottom: 0.25em; border-bottom: 1px solid #323640; margin-top: 0.2em; }
          h2 { font-size: 1.3em; padding-bottom: 0.2em; border-bottom: 1px solid #2b2f38; }
          h3 { font-size: 1.12em; }
          p { margin: 0.55em 0; }
          ul, ol { margin: 0.5em 0 0.7em; padding-left: 1.5em; }
          li { margin: 0.22em 0; }
          li.task { list-style: none; margin-left: -1.1em; }
          li.task .chk { color: #60a5fa; margin-right: 4px; }
          li.task.done { color: #9aa5b4; }
          blockquote { margin: 0.7em 0; padding: 6px 14px; border-left: 3px solid #60a5fa; background: #252830; color: #cbd5e1; border-radius: 0 6px 6px 0; }
          code { font-family: 'Cascadia Code', Consolas, monospace; font-size: 0.9em; background: #2b2f38; color: #e2e8f0; padding: 1px 5px; border-radius: 4px; }
          .code-block { margin: 0.75em 0; border-radius: 8px; border: 1px solid #323640; background: #16181c; overflow: hidden; }
          .code-lang { padding: 3px 10px; font-size: 11px; color: #94a3b8; background: #20232a; border-bottom: 1px solid #2d313a; font-family: 'Cascadia Code', Consolas, monospace; }
          pre { margin: 0; padding: 10px 12px; overflow-x: auto; line-height: 1.5; }
          pre code { background: transparent; padding: 0; font-size: 12.5px; }
          .table-wrap { margin: 0.8em 0; overflow-x: auto; border: 1px solid #333742; border-radius: 8px; }
          table { width: 100%; border-collapse: collapse; font-size: 13px; }
          th, td { padding: 7px 10px; border-bottom: 1px solid #2e323c; border-right: 1px solid #2e323c; text-align: left; vertical-align: top; }
          th:last-child, td:last-child { border-right: 0; }
          tr:last-child td { border-bottom: 0; }
          th { background: #252932; color: #f1f5f9; font-weight: 600; }
          tr:nth-child(even) td { background: #21242b; }
          hr { border: 0; border-top: 1px solid #323640; margin: 1.1em 0; }
          .md-link { color: #7cb7ff; text-decoration: underline; text-decoration-color: rgba(124,183,255,0.45); }
          .md-img { display: inline-block; padding: 1px 6px; border-radius: 4px; background: #2a2e38; color: #94a3b8; font-size: 12px; }
          mark { background: rgba(245, 158, 11, 0.34); color: #fef3c7; padding: 0 2px; border-radius: 3px; }
          """
        : """
          :root { color-scheme: light; }
          html, body { margin: 0; padding: 0; background: #ffffff; color: #1f2328; font-family: 'Segoe UI Variable Text', 'Microsoft YaHei UI', sans-serif; font-size: 14px; line-height: 1.72; }
          .ws-md { max-width: 860px; margin: 0 auto; padding: 18px 22px 28px; overflow-wrap: anywhere; }
          .frontmatter { margin: 0 0 14px; padding: 10px 12px; border-radius: 8px; background: #f6f8fa; border: 1px solid #e1e6ed; font-family: 'Cascadia Code', Consolas, monospace; font-size: 12px; color: #475569; }
          .preview-banner { margin: 0 0 14px; padding: 7px 11px; border-radius: 6px; background: #f3f6fb; border: 1px solid #d8e1ee; color: #334155; font-size: 12px; }
          h1, h2, h3, h4, h5, h6 { margin: 1.15em 0 0.45em; font-weight: 650; line-height: 1.3; color: #0f172a; }
          h1 { font-size: 1.55em; padding-bottom: 0.25em; border-bottom: 1px solid #e5e7eb; margin-top: 0.2em; }
          h2 { font-size: 1.3em; padding-bottom: 0.2em; border-bottom: 1px solid #eef0f4; }
          h3 { font-size: 1.12em; }
          p { margin: 0.55em 0; }
          ul, ol { margin: 0.5em 0 0.7em; padding-left: 1.5em; }
          li { margin: 0.22em 0; }
          li.task { list-style: none; margin-left: -1.1em; }
          li.task .chk { color: #2563eb; margin-right: 4px; }
          li.task.done { color: #64748b; }
          blockquote { margin: 0.7em 0; padding: 6px 14px; border-left: 3px solid #2563eb; background: #f8fafc; color: #475569; border-radius: 0 6px 6px 0; }
          code { font-family: 'Cascadia Code', Consolas, monospace; font-size: 0.9em; background: #f1f5f9; color: #0f172a; padding: 1px 5px; border-radius: 4px; }
          .code-block { margin: 0.75em 0; border-radius: 8px; border: 1px solid #e2e8f0; background: #f8fafc; overflow: hidden; }
          .code-lang { padding: 3px 10px; font-size: 11px; color: #64748b; background: #eef2f6; border-bottom: 1px solid #e2e8f0; font-family: 'Cascadia Code', Consolas, monospace; }
          pre { margin: 0; padding: 10px 12px; overflow-x: auto; line-height: 1.5; }
          pre code { background: transparent; padding: 0; font-size: 12.5px; }
          .table-wrap { margin: 0.8em 0; overflow-x: auto; border: 1px solid #dbe2ea; border-radius: 8px; }
          table { width: 100%; border-collapse: collapse; font-size: 13px; }
          th, td { padding: 7px 10px; border-bottom: 1px solid #e5e9f0; border-right: 1px solid #e5e9f0; text-align: left; vertical-align: top; }
          th:last-child, td:last-child { border-right: 0; }
          tr:last-child td { border-bottom: 0; }
          th { background: #f3f6fa; color: #0f172a; font-weight: 600; }
          tr:nth-child(even) td { background: #fafbfd; }
          hr { border: 0; border-top: 1px solid #e5e7eb; margin: 1.1em 0; }
          .md-link { color: #1d4ed8; text-decoration: underline; text-decoration-color: rgba(29,78,216,0.4); }
          .md-img { display: inline-block; padding: 1px 6px; border-radius: 4px; background: #f1f5f9; color: #475569; font-size: 12px; }
          mark { background: rgba(245, 158, 11, 0.35); color: #1f2328; padding: 0 2px; border-radius: 3px; }
          """;

    private static string FormatInlineWithHighlight(string raw, IReadOnlyList<string> terms)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;

        // Preserve intentional blockquote <br/> markers temporarily.
        const string BrSentinel = "\u0001BR\u0001";
        string working = raw.Replace("<br/>", BrSentinel, StringComparison.Ordinal);

        // Extract inline code spans before HTML encoding or emphasis parsing.
        var codeSpans = new List<string>();
        working = InlineCodeRegex().Replace(working, m =>
        {
            int id = codeSpans.Count;
            codeSpans.Add($"<code>{WebUtility.HtmlEncode(m.Groups[1].Value)}</code>");
            return $"\u0002C{id}\u0002";
        });

        working = WebUtility.HtmlEncode(working);
        working = InlineImageRegex().Replace(working, m =>
        {
            string alt = m.Groups[1].Value;
            return string.IsNullOrWhiteSpace(alt) ? "<span class=\"md-img\">[图片]</span>" : $"<span class=\"md-img\">[图片: {alt}]</span>";
        });
        working = InlineLinkRegex().Replace(working, m => $"<span class=\"md-link\" title=\"{m.Groups[2].Value}\">{m.Groups[1].Value}</span>");
        working = BoldStarRegex().Replace(working, "<strong>$1</strong>");
        working = BoldUnderscoreRegex().Replace(working, "<strong>$1</strong>");
        working = ItalicStarRegex().Replace(working, "<em>$1</em>");
        working = StrikeRegex().Replace(working, "<del>$1</del>");

        for (int i = 0; i < codeSpans.Count; i++)
            working = working.Replace($"\u0002C{i}\u0002", codeSpans[i], StringComparison.Ordinal);

        working = working.Replace(BrSentinel, "<br/>", StringComparison.Ordinal);
        return ApplyHighlightToRenderedHtml(working, terms);
    }

    private static string ApplyHighlightToRenderedHtml(string html, IReadOnlyList<string> terms)
    {
        if (terms.Count == 0 || string.IsNullOrEmpty(html)) return html;

        // Highlight only text outside HTML tags.
        var sb = new StringBuilder(html.Length + 32);
        int pos = 0;
        while (pos < html.Length)
        {
            int lt = html.IndexOf('<', pos);
            if (lt < 0)
            {
                sb.Append(HighlightTextSegment(html[pos..], terms));
                break;
            }
            if (lt > pos)
                sb.Append(HighlightTextSegment(html[pos..lt], terms));
            int gt = html.IndexOf('>', lt);
            if (gt < 0)
            {
                sb.Append(html[lt..]);
                break;
            }
            sb.Append(html, lt, gt - lt + 1);
            pos = gt + 1;
        }
        return sb.ToString();
    }

    private static string HighlightTextSegment(string text, IReadOnlyList<string> terms)
    {
        if (text.Length == 0) return text;
        var ranges = new List<(int Start, int Length)>();
        foreach (var term in terms)
        {
            int idx = 0;
            while (idx < text.Length)
            {
                int found = text.IndexOf(term, idx, StringComparison.OrdinalIgnoreCase);
                if (found < 0) break;
                ranges.Add((found, term.Length));
                idx = found + term.Length;
            }
        }
        if (ranges.Count == 0) return text;
        ranges.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.Length.CompareTo(a.Length));
        var sb = new StringBuilder(text.Length + 16);
        int cursor = 0;
        foreach (var (s, len) in ranges)
        {
            if (s < cursor) continue;
            if (s > cursor) sb.Append(text, cursor, s - cursor);
            sb.Append("<mark>").Append(text, s, len).Append("</mark>");
            cursor = s + len;
        }
        if (cursor < text.Length) sb.Append(text, cursor, text.Length - cursor);
        return sb.ToString();
    }

    private static List<string> ExtractHighlightTerms(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        var list = new List<string>();
        foreach (var raw in query.Split(QuerySeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw.Contains(':', StringComparison.Ordinal)) continue;
            string t = raw.Trim();
            if (t.Length > 0 && !list.Contains(t, StringComparer.OrdinalIgnoreCase))
                list.Add(t);
        }
        return list.Take(12).ToList();
    }

    private static bool TryParseFenceStart(string trimmed, out string marker, out string lang)
    {
        marker = string.Empty;
        lang = string.Empty;
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            marker = "```";
            lang = trimmed[3..].Trim();
            return true;
        }
        if (trimmed.StartsWith("~~~", StringComparison.Ordinal))
        {
            marker = "~~~";
            lang = trimmed[3..].Trim();
            return true;
        }
        return false;
    }

    private static bool TryParseHeading(string trimmed, out int level, out string text)
    {
        level = 0;
        text = string.Empty;
        if (trimmed.Length < 3 || trimmed[0] != '#') return false;
        int count = 0;
        while (count < trimmed.Length && count < 6 && trimmed[count] == '#') count++;
        if (count == 0 || count >= trimmed.Length || trimmed[count] != ' ') return false;
        level = count;
        text = trimmed[(count + 1)..].Trim().TrimEnd('#').Trim();
        return text.Length > 0;
    }

    private static bool IsHorizontalRule(string trimmed)
    {
        if (trimmed.Length < 3) return false;
        char c = trimmed[0];
        if (c is not ('-' or '*' or '_')) return false;
        int count = 0;
        foreach (char ch in trimmed)
        {
            if (ch == c) count++;
            else if (ch != ' ') return false;
        }
        return count >= 3;
    }

    private static bool IsTableRow(string trimmed) => trimmed.Contains('|', StringComparison.Ordinal);

    private static bool IsTableSeparator(string trimmed)
    {
        var cells = SplitTableCells(trimmed);
        if (cells.Count == 0) return false;
        foreach (var cell in cells)
        {
            string c = cell.Trim();
            if (c.Length < 2) return false;
            string inner = c.Trim(':');
            if (inner.Length == 0 || inner.Any(ch => ch != '-')) return false;
        }
        return true;
    }

    private static List<string> SplitTableCells(string row)
    {
        string s = row.Trim();
        if (s.StartsWith('|')) s = s[1..];
        if (s.EndsWith('|') && !s.EndsWith("\\|", StringComparison.Ordinal)) s = s[..^1];
        var cells = new List<string>();
        var current = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length && s[i + 1] == '|')
            {
                current.Append('|');
                i++;
                continue;
            }
            if (s[i] == '|')
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
            }
            else
            {
                current.Append(s[i]);
            }
        }
        cells.Add(current.ToString().Trim());
        return cells;
    }

    private static bool TryParseListItem(string trimmed, out bool ordered, out string text)
    {
        ordered = false;
        text = string.Empty;
        if (trimmed.Length >= 3 && (trimmed[0] is '-' or '*' or '+') && trimmed[1] == ' ')
        {
            ordered = false;
            text = trimmed[2..].TrimStart();
            return true;
        }
        int i = 0;
        while (i < trimmed.Length && i < 6 && char.IsAsciiDigit(trimmed[i])) i++;
        if (i > 0 && i + 1 < trimmed.Length && (trimmed[i] == '.' || trimmed[i] == ')') && trimmed[i + 1] == ' ')
        {
            ordered = true;
            text = trimmed[(i + 2)..].TrimStart();
            return true;
        }
        return false;
    }

    [GeneratedRegex(@"`([^`\r\n]+)`", RegexOptions.CultureInvariant, 250)]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"!\[([^\]]*)\]\(([^)\s]+)\)", RegexOptions.CultureInvariant, 250)]
    private static partial Regex InlineImageRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)]+)\)", RegexOptions.CultureInvariant, 250)]
    private static partial Regex InlineLinkRegex();

    [GeneratedRegex(@"\*\*([^\*\r\n]+?)\*\*", RegexOptions.CultureInvariant, 250)]
    private static partial Regex BoldStarRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])__([^_\r\n]+?)__(?![A-Za-z0-9_])", RegexOptions.CultureInvariant, 250)]
    private static partial Regex BoldUnderscoreRegex();

    [GeneratedRegex(@"(?<!\*)\*([^\*\r\n]+?)\*(?!\*)", RegexOptions.CultureInvariant, 250)]
    private static partial Regex ItalicStarRegex();

    [GeneratedRegex(@"~~([^~\r\n]+?)~~", RegexOptions.CultureInvariant, 250)]
    private static partial Regex StrikeRegex();

    [GeneratedRegex(@"<\s*(script|iframe|object|embed|applet|frameset|frame)\b[^>]*>[\s\S]*?<\s*/\s*\1\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex DangerousTagBlockRegex();

    [GeneratedRegex(@"<\s*(script|iframe|object|embed|applet|base|frame)\b[^>]*/?\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex DangerousSingleTagRegex();

    [GeneratedRegex(@"<\s*meta\b[^>]*http-equiv\s*=\s*[""']?\s*refresh\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex RefreshMetaRegex();

    [GeneratedRegex(@"\s+on[a-z]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex InlineEventAttrRegex();

    [GeneratedRegex(@"\s+(?:href|xlink:href|src|action|formaction)\s*=\s*(?:""\s*(?:javascript|vbscript|data\s*:\s*text/html):[^""]*""|'\s*(?:javascript|vbscript|data\s*:\s*text/html):[^']*'|[^\s>]*?(?:javascript|vbscript):[^\s>]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex UnsafeSchemeAttrRegex();

    [GeneratedRegex(@"\s+srcdoc\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex SrcdocAttrRegex();

    [GeneratedRegex(@"<\s*head\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex HeadOpenRegex();

    [GeneratedRegex(@"<\s*body\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex BodyOpenRegex();

    [GeneratedRegex(@"<\s*html\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex HtmlOpenRegex();
}
