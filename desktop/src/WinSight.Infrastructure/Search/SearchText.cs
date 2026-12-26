using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using WinSight.Core;
using System.Text.RegularExpressions;

namespace WinSight.Infrastructure.Search;

internal static partial class SearchText
{
    private static readonly HashSet<string> Stopwords = new(("a an the of in on at to for with and or my me that this these those from about where what which who when is was are were be it its some any find show file files photo photos picture image images screenshot screenshots video videos pdf document documents recording " +
        "এবং ও এই সেই একটি আমার থেকে জন্য সাথে মধ্যে কোথায় কোন কী কি যে ছবি স্ক্রিনশট ভিডিও ফাইল পিডিএফ " +
        "في من على الى عن مع هذا هذه ذلك التي الذي اين ما صورة صور لقطة شاشة فيديو ملف مستند").Split(' '), StringComparer.Ordinal);

    internal static bool IsStopword(string term) => Stopwords.Contains(term);

    internal static string CollapseCjkSpaces(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        static bool IsCjk(char ch) => ch is >= '\u3400' and <= '\u9FFF';

        int len = text.Length;
        bool needsCollapse = false;
        for (int i = 0; i < len; i++)
        {
            if (text[i] is ' ' or '\t')
            {
                bool prevCjk = i > 0 && IsCjk(text[i - 1]);
                int j = i + 1;
                while (j < len && text[j] is ' ' or '\t') j++;
                bool nextCjk = j < len && IsCjk(text[j]);
                if (prevCjk || nextCjk)
                {
                    needsCollapse = true;
                    break;
                }
                i = j - 1;
            }
        }
        if (!needsCollapse)
            return text;

        var sb = new System.Text.StringBuilder(len);
        for (int i = 0; i < len; i++)
        {
            char ch = text[i];
            if (ch is ' ' or '\t')
            {
                bool prevCjk = sb.Length > 0 && IsCjk(sb[sb.Length - 1]);
                int j = i + 1;
                while (j < len && text[j] is ' ' or '\t') j++;
                bool nextCjk = j < len && IsCjk(text[j]);
                if (prevCjk || nextCjk)
                {
                    i = j - 1;
                    continue;
                }
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    internal static readonly IReadOnlyDictionary<string, string> KindWords = new Dictionary<string, string>
    {
        ["screenshot"] = "screenshot", ["screenshots"] = "screenshot", ["photo"] = "image", ["photos"] = "image",
        ["picture"] = "image", ["pictures"] = "image", ["image"] = "image", ["images"] = "image",
        ["pdf"] = "pdf", ["pdfs"] = "pdf", ["paper"] = "pdf", ["papers"] = "pdf", ["document"] = "doc",
        ["documents"] = "doc", ["note"] = "doc", ["notes"] = "doc", ["video"] = "video", ["videos"] = "video",
        ["clip"] = "video", ["movie"] = "video", ["audio"] = "audio", ["song"] = "audio", ["podcast"] = "audio",
        ["voice"] = "audio", ["sound"] = "audio", ["স্ক্রিনশট"] = "screenshot", ["ছবি"] = "image",
        ["পিডিএফ"] = "pdf", ["নোট"] = "doc", ["ভিডিও"] = "video", ["অডিও"] = "audio", ["গান"] = "audio",
        ["রেকর্ডিং"] = "audio", ["لقطة"] = "screenshot", ["صورة"] = "image", ["صور"] = "image",
        ["مستند"] = "doc", ["ملاحظات"] = "doc", ["فيديو"] = "video", ["مقطع"] = "video",
        ["صوت"] = "audio", ["تسجيل"] = "audio", ["اغنية"] = "audio"
    };

    private static readonly ConcurrentDictionary<string, string> NormalizedShortCache = new(StringComparer.Ordinal);
    private const int NormalizedShortCacheLimit = 8_192;

    private static class BmpTables
    {
        internal static readonly char[] SimplifiedMap;
        internal static readonly char[] SimplifiedLowerMap;
        internal static readonly ulong[] NeedsSlowPathBitmap;

        static BmpTables()
        {
            var simMap = new char[65536];
            var simLowMap = new char[65536];
            var slowBits = new ulong[1024];

            static void MarkSlow(ulong[] bits, int ch) => bits[ch >> 6] |= 1UL << (ch & 63);

            for (int c = 0; c < 128; c++)
            {
                simMap[c] = (char)c;
                simLowMap[c] = c is >= 'A' and <= 'Z' ? (char)(c + 32) : (char)c;
            }

            // Collect CJK chars that survive FormKC as single BMP char for one-shot LCMapStringEx batch call
            var cjkCoords = new List<int>(28000);
            var cjkChars = new List<char>(28000);
            Span<char> oneChar = stackalloc char[1];

            for (int c = 128; c < 65536; c++)
            {
                char ch = (char)c;
                simMap[c] = ch;
                simLowMap[c] = ch;

                if (char.IsSurrogate(ch)
                    || c is 0x00AD or >= 0x061C and <= 0x0671 or >= 0x200B and <= 0x2069 or 0xFEFF
                    || c is >= 0x1100 and <= 0x11FF or >= 0x3130 and <= 0x318F or >= 0xA960 and <= 0xA97F or >= 0xD7B0 and <= 0xD7FF)
                {
                    MarkSlow(slowBits, c);
                    continue;
                }

                var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
                if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
                {
                    MarkSlow(slowBits, c);
                    continue;
                }

                oneChar[0] = ch;
                string norm;
                try
                {
                    norm = new string(oneChar).Normalize(NormalizationForm.FormKC);
                }
                catch (ArgumentException)
                {
                    MarkSlow(slowBits, c);
                    continue;
                }
                if (norm.Length != 1)
                {
                    MarkSlow(slowBits, c);
                    continue;
                }

                char mid = norm[0];
                if (char.IsSurrogate(mid)
                    || mid is '\u00AD' or >= '\u061C' and <= '\u0671' or >= '\u200B' and <= '\u2069' or '\uFEFF'
                    || mid is >= '\u1100' and <= '\u11FF' or >= '\u3130' and <= '\u318F' or >= '\uA960' and <= '\uA97F' or >= '\uD7B0' and <= '\uD7FF')
                {
                    MarkSlow(slowBits, c);
                    continue;
                }

                var midCat = CharUnicodeInfo.GetUnicodeCategory(mid);
                if (midCat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
                {
                    MarkSlow(slowBits, c);
                    continue;
                }

                simMap[c] = mid;
                if (OperatingSystem.IsWindows() && IsBmpCjk(mid))
                {
                    cjkCoords.Add(c);
                    cjkChars.Add(mid);
                }
            }

            if (OperatingSystem.IsWindows() && cjkChars.Count > 0)
            {
                const uint simplifiedChinese = 0x02000000;
                char[] srcArr = cjkChars.ToArray();
                char[] dstArr = new char[srcArr.Length];
                unsafe
                {
                    fixed (char* srcPtr = srcArr)
                    fixed (char* dstPtr = dstArr)
                    {
                        int written = LCMapStringEx("zh-CN", simplifiedChinese, srcPtr, srcArr.Length, dstPtr, dstArr.Length, 0, 0, 0);
                        if (written == srcArr.Length)
                        {
                            for (int i = 0; i < srcArr.Length; i++)
                            {
                                char mapped = dstArr[i];
                                int origCode = cjkCoords[i];
                                if (char.IsSurrogate(mapped)
                                    || mapped is '\u00AD' or >= '\u061C' and <= '\u0671' or >= '\u200B' and <= '\u2069' or '\uFEFF')
                                {
                                    MarkSlow(slowBits, origCode);
                                }
                                else
                                {
                                    simMap[origCode] = mapped;
                                }
                            }
                        }
                        else
                        {
                            // Fallback per-char if batch length ever differs
                            foreach (int origCode in cjkCoords)
                            {
                                char mid = simMap[origCode];
                                string s = SimplifyChinese(mid.ToString());
                                if (s.Length != 1 || char.IsSurrogate(s[0]))
                                    MarkSlow(slowBits, origCode);
                                else
                                    simMap[origCode] = s[0];
                            }
                        }
                    }
                }
            }

            for (int c = 128; c < 65536; c++)
            {
                if ((slowBits[c >> 6] & (1UL << (c & 63))) != 0) continue;
                char mapped = simMap[c];
                char low = char.ToLowerInvariant(mapped);
                // Guard rare 1->2 char lowercase expansions like U+0130 (Turkish İ)
                if (mapped == '\u0130')
                {
                    MarkSlow(slowBits, c);
                }
                else
                {
                    simLowMap[c] = low;
                }
            }

            SimplifiedMap = simMap;
            SimplifiedLowerMap = simLowMap;
            NeedsSlowPathBitmap = slowBits;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsBmpCjk(char c) =>
            c is >= '\u3040' and <= '\u30FF' or >= '\u3400' and <= '\u9FFF' or >= '\uAC00' and <= '\uD7AF' or >= '\uF900' and <= '\uFAFF';

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool NeedsSlowPath(char c) =>
            (NeedsSlowPathBitmap[c >> 6] & (1UL << (c & 63))) != 0;
    }

    internal static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (Ascii.IsValid(text)) return text;

        var slowBits = BmpTables.NeedsSlowPathBitmap;
        var map = BmpTables.SimplifiedMap;
        bool anyChanged = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if ((slowBits[c >> 6] & (1UL << (c & 63))) != 0)
                goto SlowPath;
            if (map[c] != c)
                anyChanged = true;
        }
        if (!anyChanged) return text;
        return string.Create(text.Length, text, static (dst, src) =>
        {
            var m = BmpTables.SimplifiedMap;
            for (int i = 0; i < src.Length; i++)
                dst[i] = m[src[i]];
        });

    SlowPath:
        if (text.Length <= 256 && NormalizedShortCache.TryGetValue(text, out var cached))
            return cached;
        var original = text;
        text = text.Normalize(NormalizationForm.FormKC);
        if (OperatingSystem.IsWindows() && ContainsCjk(text))
            text = SimplifyChinese(text);

        bool needsScan = false;
        foreach (char c in text)
        {
            if (c is '\u00AD' or >= '\u061C' and <= '\u0671' or >= '\u200B' and <= '\u2069' or '\uFEFF')
            {
                needsScan = true;
                break;
            }
        }

        string result;
        if (!needsScan)
        {
            result = text;
        }
        else
        {
            var output = new StringBuilder(text.Length);
            foreach (var rune in text.EnumerateRunes())
            {
                int n = rune.Value;
                if (n == 0x200B) output.Append(' ');
                else if (n is 0x00AD or 0x061C or >= 0x200C and <= 0x200F or >= 0x202A and <= 0x202E or
                         >= 0x2060 and <= 0x2064 or >= 0x2066 and <= 0x2069 or 0xFEFF or 0x0640 or
                         >= 0x064B and <= 0x065F or 0x0670) continue;
                else if (n is 0x0622 or 0x0623 or 0x0625 or 0x0671) output.Append('\u0627');
                else if (rune.IsBmp) output.Append((char)n);
                else output.Append(rune.ToString());
            }
            result = output.ToString();
        }

        if (original.Length <= 256 && NormalizedShortCache.Count < NormalizedShortCacheLimit)
        {
            NormalizedShortCache.TryAdd(original, result);
        }
        return result;
    }

    internal static string NormalizeLowerFast(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (Ascii.IsValid(text))
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] is >= 'A' and <= 'Z')
                    return text.ToLowerInvariant();
            }
            return text;
        }

        var slowBits = BmpTables.NeedsSlowPathBitmap;
        var lowMap = BmpTables.SimplifiedLowerMap;
        bool anyChanged = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if ((slowBits[c >> 6] & (1UL << (c & 63))) != 0)
                return Normalize(text).ToLowerInvariant();
            if (lowMap[c] != c)
                anyChanged = true;
        }
        if (!anyChanged) return text;
        return string.Create(text.Length, text, static (dst, src) =>
        {
            var m = BmpTables.SimplifiedLowerMap;
            for (int i = 0; i < src.Length; i++)
                dst[i] = m[src[i]];
        });
    }

    internal static void ClearCaches() => NormalizedShortCache.Clear();

    private static unsafe string SimplifyChinese(string value)
    {
        const uint simplifiedChinese = 0x02000000;
        if (value.Length <= 256)
        {
            Span<char> stackBuf = stackalloc char[value.Length];
            fixed (char* srcPtr = value)
            fixed (char* dstPtr = stackBuf)
            {
                int w = LCMapStringEx("zh-CN", simplifiedChinese, srcPtr, value.Length, dstPtr, stackBuf.Length, 0, 0, 0);
                if (w > 0 && w <= stackBuf.Length)
                    return new string(stackBuf[..w]);
            }
        }
        fixed (char* srcPtr = value)
        {
            int length = LCMapStringEx("zh-CN", simplifiedChinese, srcPtr, value.Length, null, 0, 0, 0, 0);
            if (length <= 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "Chinese normalization length failed.");
            var buffer = ArrayPool<char>.Shared.Rent(length);
            try
            {
                fixed (char* dstPtr = buffer)
                {
                    int written = LCMapStringEx("zh-CN", simplifiedChinese, srcPtr, value.Length, dstPtr, length, 0, 0, 0);
                    if (written <= 0 || written > length) throw new Win32Exception(Marshal.GetLastPInvokeError(), "Chinese normalization failed.");
                    return new string(buffer, 0, written);
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(buffer);
            }
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static unsafe partial int LCMapStringEx(string localeName, uint flags, char* source, int sourceLength,
        char* destination, int destinationLength, nint version, nint reserved, nint sortHandle);

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentThread();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetThreadInformation(nint hThread, int threadInformationClass, ref ThreadPowerThrottlingState threadInformation, uint threadInformationSize);

    /// <summary>
    /// Guides the Windows 11 Thread Director on hybrid CPUs (e.g. Zen 5 + Zen 5c / P-Core + E-Core):
    /// highPerformance=true pins interactive search/manual indexing to P-Cores (HighQoS);
    /// highPerformance=false guides background idle maintenance to E-Cores (EcoQoS).
    /// </summary>
    internal static void SetCurrentThreadQoS(bool highPerformance)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var state = new ThreadPowerThrottlingState
            {
                Version = 1,
                ControlMask = 0x1, // THREAD_POWER_THROTTLING_EXECUTION_SPEED
                StateMask = highPerformance ? 0x0u : 0x1u
            };
            SetThreadInformation(GetCurrentThread(), 4 /* ThreadPowerThrottling */, ref state, (uint)Marshal.SizeOf<ThreadPowerThrottlingState>());
        }
        catch { }
    }

    internal static string[] Words(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        bool? previousCjk = null;
        foreach (var rune in Normalize(text).ToLowerInvariant().EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (Rune.IsLetterOrDigit(rune) || category is UnicodeCategory.NonSpacingMark or
                UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                bool cjk = IsCjkRune(rune.Value);
                if (Rune.IsLetterOrDigit(rune) && previousCjk is { } previous && previous != cjk && word.Length > 0)
                { words.Add(word.ToString()); word.Clear(); }
                if (rune.IsBmp) word.Append((char)rune.Value);
                else word.Append(rune.ToString());
                if (Rune.IsLetterOrDigit(rune)) previousCjk = cjk;
            }
            else if (word.Length > 0) { words.Add(word.ToString()); word.Clear(); previousCjk = null; }
        }
        if (word.Length > 0) words.Add(word.ToString());
        return words.ToArray();
    }

    // Unit keys are compared for every cached vector on every query; computing them (a JSON serialization for
    // page/sheet sources) once per segment object removes an allocation-heavy pass from the hot path.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IndexSegment, string> UnitKeys = new();
    internal static string SourceUnit(IndexSegment segment) => UnitKeys.GetValue(segment, ComputeSourceUnit);

    internal static string ComputeSourceUnit(IndexSegment segment)
    {
        if (segment.Source is { } source)
        {
            var loc = source.Location;
            return loc.Type is "text" or "image"
                ? "file"
                : $"{loc.Type}:{loc.Page}:{loc.Paragraph}:{loc.Sheet}:{loc.Range}:{loc.Part}";
        }
        return segment.Kind is "name" or "chunk"
            ? "file"
            : $"{segment.Kind}:{segment.Location}:{segment.LocationEnd}";
    }

    private static bool IsCjkRune(int v) =>
        v is >= 0x3400 and <= 0x9fff or >= 0xf900 and <= 0xfaff or >= 0x20000 and <= 0x323af
            or >= 0x3040 and <= 0x30ff or >= 0xac00 and <= 0xd7af;

    internal static bool ContainsCjk(string text)
    {
        foreach (char c in text)
        {
            if (c is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff' or >= '\uac00' and <= '\ud7af' or >= '\uf900' and <= '\ufaff')
                return true;
            if (char.IsSurrogate(c))
                return text.EnumerateRunes().Any(r => IsCjkRune(r.Value));
        }
        return false;
    }

    internal static string[] Terms(string query)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var word in Words(query).Where(w => (w.EnumerateRunes().Count() >= 2 || ContainsCjk(w) || w.All(char.IsDigit)) && !Stopwords.Contains(w)))
        {
            if (seen.Add(word)) result.Add(word);
            if (ContainsCjk(word))
            {
                var runes = word.EnumerateRunes().ToArray();
                for (int i = 0; i + 1 < runes.Length && result.Count < 64; i++)
                {
                    var term = runes[i].ToString() + runes[i + 1];
                    if (seen.Add(term)) result.Add(term);
                }
            }
            if (result.Count >= 64) break;
        }
        return result.ToArray();
    }

    internal static bool Inflects(string word) => word.EnumerateRunes().Any(r => r.Value is >= 0x0900 and <= 0x0DFF or >= 0x0600 and <= 0x06FF);
    internal static string Quote(string word) => "\"" + word.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>
    /// Splits CamelCase, PascalCase, ACRONYMWord, snake_case, and alpha-digit identifier boundaries
    /// while keeping the full normalized token for exact matching.
    /// </summary>
    internal static string[] SplitIdentifierSubwords(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return [];
        var list = new List<string>(6);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddToken(string raw)
        {
            if (raw.Length == 0) return;
            var lower = raw.ToLowerInvariant();
            if (seen.Add(lower)) list.Add(lower);
        }

        var parts = token.Split(['_', '-', '.', ':', '/', '\\', '$', '#'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (part.Length >= 2) AddToken(part);
            int start = 0;
            int letterRunStart = -1;
            bool inLetterDigitCompound = false;
            for (int i = 1; i < part.Length; i++)
            {
                char prev = part[i - 1];
                char cur = part[i];
                bool nextIsLower = i + 1 < part.Length && char.IsLower(part[i + 1]);
                bool split = (char.IsLower(prev) && char.IsUpper(cur))
                    || (char.IsUpper(prev) && char.IsUpper(cur) && nextIsLower)
                    || (char.IsLetter(prev) && char.IsDigit(cur))
                    || (char.IsDigit(prev) && char.IsLetter(cur));
                if (split)
                {
                    var sub = part[start..i];
                    if (sub.Length >= 2) AddToken(sub);
                    if (char.IsLetter(prev) && char.IsDigit(cur))
                    {
                        letterRunStart = start;
                        inLetterDigitCompound = true;
                    }
                    else if (char.IsDigit(prev) && char.IsLetter(cur) && inLetterDigitCompound)
                    {
                        if (letterRunStart >= 0 && i - letterRunStart >= 2)
                            AddToken(part[letterRunStart..i]);
                        inLetterDigitCompound = false;
                        letterRunStart = -1;
                    }
                    else
                    {
                        inLetterDigitCompound = false;
                        letterRunStart = -1;
                    }
                    start = i;
                }
            }
            if (start < part.Length)
            {
                var tail = part[start..];
                if (tail.Length >= 2) AddToken(tail);
                if (inLetterDigitCompound && letterRunStart >= 0 && part.Length - letterRunStart >= 2)
                    AddToken(part[letterRunStart..]);
            }
        }
        return list.ToArray();
    }

    /// <summary>
    /// Extracts technical symbol-bearing tokens that punctuation stripping in <see cref="Words"/> would otherwise erase.
    /// </summary>
    [GeneratedRegex(@"(?:\b[CFcf]\+\+(?:\d{2}\b)?|\b[CFcf]#|\.NET\b|\b(?:ISO/IEC|ISO|IEC)\s*\d+(?:[-:]\d+)*\b|\b[A-Z]{2,4}\d{0,2}/[TZ]\s*\d+(?:[-.]\d+)*\b|\bICD-(?:9|10|11)(?:-[A-Z0-9]+)?\b|\bv?\d+(?:\.\d+){1,3}\b|\b[A-Z]{2,8}/[A-Z]{2,8}\b)", RegexOptions.CultureInvariant, 300)]
    private static partial Regex PreservedSymbolsRegex();

    internal static string[] ExtractPreservedSymbols(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        var list = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in PreservedSymbolsRegex().Matches(query))
        {
            var val = m.Value.Trim();
            if (val.Length > 0 && seen.Add(val))
                list.Add(val);
        }
        return list.ToArray();
    }

    internal static string[]? Identifier(string query)
    {
        var name = query.Trim();
        if (name.EndsWith("()", StringComparison.Ordinal)) name = name[..^2];
        if (!Regex.IsMatch(name, @"^[A-Za-z_$][A-Za-z0-9_$]*(?:(?:\.|::|->|#)[A-Za-z_$][A-Za-z0-9_$]*)*$", RegexOptions.CultureInvariant)) return null;
        if (!(name.Skip(1).Any(char.IsUpper) && name.Any(char.IsLower)) && !name.Any(c => "_.:#$".Contains(c) || char.IsDigit(c))) return null;
        // Exact FTS5 unicode61 token sequence is required for phrase match in SqliteIndexRepository.
        // Use SplitIdentifierSubwords() separately for CamelCase/PascalCase subword expansion.
        return Words(name);
    }

    internal static HashSet<string> KindHints(string query)
    {
        var hints = new HashSet<string>(StringComparer.Ordinal);
        foreach (var word in Words(query))
        {
            if (KindWords.TryGetValue(word, out var kind)) hints.Add(kind);
            else foreach (var entry in KindWords)
                if (Inflects(entry.Key) && entry.Key.EnumerateRunes().Count() >= 3 && word.StartsWith(entry.Key, StringComparison.Ordinal)) hints.Add(entry.Value);
        }
        return hints;
    }

    /// <summary>
    /// Tokens for the segmented FTS table. Uses the shared native segmenter so indexing and querying agree;
    /// a missing segmenter is a hard error rather than an empty token set.
    /// </summary>
    internal static string SegmentedTokens(string text) => SegmentedTokensFromNormalized(Normalize(text));

    internal static string SegmentedTokensFromNormalized(string normalizedText) =>
        NativeSegmenter.SegmentForIndexJoined(normalizedText);

    internal static string[] SegmentedTokensBatchFromNormalized(IReadOnlyList<string> normalizedTexts) =>
        NativeSegmenter.SegmentBatchForIndexJoined(normalizedTexts);

    // Single-character CJK function words and multi-character Chinese query/intent filler words.
    // Filtering them from queries prevents high-frequency stopwords from diluting coverage or triggering slow FTS scans.
    private static readonly HashSet<string> CjkFunctionWords = new((
        "的 了 是 在 和 与 及 或 我 你 他 她 它 们 这 那 有 为 以 就 都 也 要 从 到 对 把 被 让 给 吗 呢 吧 啊 哦 之 其 而 且 等 并 但 若 则 么").Split(' '), StringComparer.Ordinal);

    // Keep temporal anchors (上周/本周/今年/去年/最近) out of silent dropping so date-intent queries retain recall signals.
    private static readonly HashSet<string> CjkQueryStopwords = new((
        "帮我 帮忙 请问 查找 找一下 搜索 搜一下 查询 关于 相关 如何 怎么 怎样 为什么 哪些 哪个 什么 多少 一下 一些 一个 这个 那个 这些 那些 可以 能够 需要 应该 之前 之后 里面 其中").Split(' '), StringComparer.Ordinal);

    internal static bool IsCjkFunctionWord(string token) => CjkFunctionWords.Contains(token) || CjkQueryStopwords.Contains(token);

    internal static string[] CjkBigrams(string word)
    {
        var runes = word.EnumerateRunes().ToArray();
        if (runes.Length < 2) return [];
        var list = new List<string>(runes.Length - 1);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i + 1 < runes.Length; i++)
        {
            var term = runes[i].ToString() + runes[i + 1];
            if (seen.Add(term)) list.Add(term);
        }
        return list.ToArray();
    }

    /// <summary>
    /// Lexical query terms split by index: <c>Latin</c> terms go to the literal (porter) index, <c>Cjk</c> tokens come from
    /// the shared segmenter and go to the segmented index. Coverage is computed over the union.
    /// When the segmenter is unavailable the whole CJK words are returned as literal terms (degraded, never silent).
    /// </summary>
    internal static (string[] Latin, string[] Cjk) LexicalTerms(string query)
    {
        var latin = new List<string>();
        var cjk = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cjkFallback = new List<string>();
        foreach (var word in Words(query).Where(w => (w.EnumerateRunes().Count() >= 2 || ContainsCjk(w) || w.All(char.IsDigit)) && !Stopwords.Contains(w)))
        {
            if (latin.Count + cjk.Count >= 64) break;
            if (!ContainsCjk(word)) { if (seen.Add(word)) latin.Add(word); continue; }
            IReadOnlyList<string> tokens;
            try { tokens = NativeSegmenter.Segment(word); }
            catch (SegmenterUnavailableException) { if (seen.Add(word)) latin.Add(word); continue; }
            foreach (var token in tokens)
            {
                if (token.Length == 0) continue;
                if (IsCjkFunctionWord(token))
                {
                    if (cjkFallback.Count < 64) cjkFallback.Add(token);
                    continue;
                }
                if (seen.Add(token))
                {
                    cjk.Add(token);
                    if (latin.Count + cjk.Count >= 64) break;
                }
            }
        }
        if (latin.Count == 0 && cjk.Count == 0 && cjkFallback.Count > 0)
        {
            foreach (var token in cjkFallback)
            {
                if (seen.Add(token))
                {
                    cjk.Add(token);
                    if (latin.Count + cjk.Count >= 64) break;
                }
            }
        }
        return (latin.ToArray(), cjk.ToArray());
    }

    /// <summary>True when the segmented lexical channel can be used for this process.</summary>
    internal static bool SegmentationAvailable => NativeSegmenter.IsAvailable;
}
