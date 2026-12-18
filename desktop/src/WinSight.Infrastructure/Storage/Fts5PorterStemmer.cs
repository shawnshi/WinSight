namespace WinSight.Infrastructure.Storage;

/// <summary>
/// Porter1 stemmer matching SQLite FTS5's built-in <c>porter unicode61</c> tokenizer rules
/// for ASCII English tokens so query-side LexBin lookups match FTS5 stemmed vocabulary terms.
/// </summary>
internal static class Fts5PorterStemmer
{
    private const int MaxStemLength = 64;

    private static readonly string[] PreimageSuffixes =
    [
        "e", "s", "es", "ed", "ing", "al", "er", "ion", "tion", "ation", "able", "ible", "ive", "ize",
        "y", "ly", "ment", "ness", "ity", "ic", "ous", "ant", "ent", "ance", "ence", "ism", "ist", "or", "ar", "ate"
    ];

    private static readonly string[] TrailingISuffixes =
    [
        "y", "es", "ed", "al", "an", "ic", "ty", "ti", "ous", "on", "ation", "ize"
    ];

    /// <summary>
    /// Resolves a raw query word whose Porter1 stem under SQLite FTS5 matches <paramref name="stemmedTerm"/>
    /// (preventing FTS5 double-stemming when querying non-idempotent stems retrieved from <c>fts5vocab</c>).
    /// </summary>
    internal static string? FindFtsQueryPreimage(string stemmedTerm)
    {
        if (string.IsNullOrEmpty(stemmedTerm))
            return stemmedTerm;
        if (string.Equals(StemAscii(stemmedTerm), stemmedTerm, StringComparison.Ordinal))
            return stemmedTerm;

        foreach (string suf in PreimageSuffixes)
        {
            string cand = stemmedTerm + suf;
            if (string.Equals(StemAscii(cand), stemmedTerm, StringComparison.Ordinal))
                return cand;
        }

        if (stemmedTerm.EndsWith('i') && stemmedTerm.Length >= 2)
        {
            string prefix = stemmedTerm[..^1];
            foreach (string suf in TrailingISuffixes)
            {
                string cand = prefix + suf;
                if (string.Equals(StemAscii(cand), stemmedTerm, StringComparison.Ordinal))
                    return cand;
            }
        }

        return null;
    }

    internal static string StemAscii(string word)
    {
        if (string.IsNullOrEmpty(word) || word.Length < 3 || word.Length > MaxStemLength)
            return word;

        Span<char> buf = stackalloc char[MaxStemLength + 4];
        for (int i = 0; i < word.Length; i++)
        {
            char c = word[i];
            if (c is >= 'A' and <= 'Z')
            {
                buf[i] = (char)(c + ('a' - 'A'));
            }
            else if (c is >= 'a' and <= 'z')
            {
                buf[i] = c;
            }
            else
            {
                return word;
            }
        }

        int len = word.Length;

        bool IsConsonant(Span<char> b, int idx)
        {
            char ch = b[idx];
            return ch switch
            {
                'a' or 'e' or 'i' or 'o' or 'u' => false,
                'y' => idx == 0 || !IsConsonant(b, idx - 1),
                _ => true
            };
        }

        // Measure m of prefix b[0..end)
        int Measure(Span<char> b, int end)
        {
            int n = 0;
            int i = 0;
            while (true)
            {
                if (i >= end) return n;
                if (!IsConsonant(b, i)) break;
                i++;
            }
            i++;
            while (true)
            {
                while (true)
                {
                    if (i >= end) return n;
                    if (IsConsonant(b, i)) break;
                    i++;
                }
                i++;
                n++;
                while (true)
                {
                    if (i >= end) return n;
                    if (!IsConsonant(b, i)) break;
                    i++;
                }
                i++;
            }
        }

        bool HasVowel(Span<char> b, int end)
        {
            for (int i = 0; i < end; i++)
            {
                if (!IsConsonant(b, i))
                    return true;
            }
            return false;
        }

        bool EndsDoubleConsonant(Span<char> b, int end)
        {
            if (end < 2) return false;
            return b[end - 1] == b[end - 2] && IsConsonant(b, end - 1);
        }

        bool EndsCvc(Span<char> b, int end)
        {
            if (end < 3) return false;
            if (!IsConsonant(b, end - 1) || IsConsonant(b, end - 2) || !IsConsonant(b, end - 3))
                return false;
            char ch = b[end - 1];
            return ch != 'w' && ch != 'x' && ch != 'y';
        }

        bool EndsWith(Span<char> b, int end, ReadOnlySpan<char> suffix)
        {
            if (end < suffix.Length) return false;
            return b.Slice(end - suffix.Length, suffix.Length).SequenceEqual(suffix);
        }

        void SetSuffix(Span<char> b, ref int curLen, int stemEnd, ReadOnlySpan<char> rep)
        {
            rep.CopyTo(b[stemEnd..]);
            curLen = stemEnd + rep.Length;
        }

        // Step 1a
        if (bEnds(buf, len, 's'))
        {
            if (EndsWith(buf, len, "sses")) len -= 2;
            else if (EndsWith(buf, len, "ies")) len -= 2;
            else if (buf[len - 2] != 's') len -= 1;
        }

        // Step 1b
        bool step1b2 = false;
        if (EndsWith(buf, len, "eed"))
        {
            int stem = len - 3;
            if (Measure(buf, stem) > 0) len -= 1;
        }
        else if (EndsWith(buf, len, "ed") && HasVowel(buf, len - 2))
        {
            len -= 2;
            step1b2 = true;
        }
        else if (EndsWith(buf, len, "ing") && HasVowel(buf, len - 3))
        {
            len -= 3;
            step1b2 = true;
        }

        if (step1b2)
        {
            if (EndsWith(buf, len, "at") || EndsWith(buf, len, "bl") || EndsWith(buf, len, "iz"))
            {
                buf[len++] = 'e';
            }
            else if (EndsDoubleConsonant(buf, len))
            {
                char last = buf[len - 1];
                if (last != 'l' && last != 's' && last != 'z')
                    len--;
            }
            else if (Measure(buf, len) == 1 && EndsCvc(buf, len))
            {
                buf[len++] = 'e';
            }
        }

        // Step 1c
        if (len > 1 && buf[len - 1] == 'y' && HasVowel(buf, len - 1))
        {
            buf[len - 1] = 'i';
        }

        // Step 2
        if (len > 2)
        {
            char penult = buf[len - 2];
            switch (penult)
            {
                case 'a':
                    if (EndsWith(buf, len, "ational")) { if (Measure(buf, len - 7) > 0) SetSuffix(buf, ref len, len - 7, "ate"); }
                    else if (EndsWith(buf, len, "tional")) { if (Measure(buf, len - 6) > 0) len -= 2; }
                    break;
                case 'c':
                    if (EndsWith(buf, len, "enci") || EndsWith(buf, len, "anci"))
                    {
                        if (Measure(buf, len - 4) > 0) buf[len - 1] = 'e';
                    }
                    break;
                case 'e':
                    if (EndsWith(buf, len, "izer")) { if (Measure(buf, len - 4) > 0) len -= 1; }
                    break;
                case 'g':
                    if (EndsWith(buf, len, "logi")) { if (Measure(buf, len - 4) > 0) len -= 1; }
                    break;
                case 'l':
                    if (EndsWith(buf, len, "bli")) { if (Measure(buf, len - 3) > 0) buf[len - 1] = 'e'; }
                    else if (EndsWith(buf, len, "alli")) { if (Measure(buf, len - 4) > 0) len -= 2; }
                    else if (EndsWith(buf, len, "entli")) { if (Measure(buf, len - 5) > 0) len -= 2; }
                    else if (EndsWith(buf, len, "eli")) { if (Measure(buf, len - 3) > 0) len -= 2; }
                    else if (EndsWith(buf, len, "ousli")) { if (Measure(buf, len - 5) > 0) len -= 2; }
                    break;
                case 'o':
                    if (EndsWith(buf, len, "ization")) { if (Measure(buf, len - 7) > 0) SetSuffix(buf, ref len, len - 7, "ize"); }
                    else if (EndsWith(buf, len, "ation")) { if (Measure(buf, len - 5) > 0) SetSuffix(buf, ref len, len - 5, "ate"); }
                    else if (EndsWith(buf, len, "ator")) { if (Measure(buf, len - 4) > 0) SetSuffix(buf, ref len, len - 4, "ate"); }
                    break;
                case 's':
                    if (EndsWith(buf, len, "alism")) { if (Measure(buf, len - 5) > 0) len -= 3; }
                    else if (EndsWith(buf, len, "iveness") || EndsWith(buf, len, "fulness") || EndsWith(buf, len, "ousness"))
                    {
                        if (Measure(buf, len - 7) > 0) len -= 4;
                    }
                    break;
                case 't':
                    if (EndsWith(buf, len, "aliti")) { if (Measure(buf, len - 5) > 0) len -= 3; }
                    else if (EndsWith(buf, len, "iviti")) { if (Measure(buf, len - 5) > 0) SetSuffix(buf, ref len, len - 5, "ive"); }
                    else if (EndsWith(buf, len, "biliti")) { if (Measure(buf, len - 6) > 0) SetSuffix(buf, ref len, len - 6, "ble"); }
                    break;
            }
        }

        // Step 3
        if (len > 2)
        {
            switch (buf[len - 1])
            {
                case 'e':
                    if (EndsWith(buf, len, "icate")) { if (Measure(buf, len - 5) > 0) len -= 3; }
                    else if (EndsWith(buf, len, "ative")) { if (Measure(buf, len - 5) > 0) len -= 5; }
                    else if (EndsWith(buf, len, "alize")) { if (Measure(buf, len - 5) > 0) len -= 3; }
                    break;
                case 'i':
                    if (EndsWith(buf, len, "iciti")) { if (Measure(buf, len - 5) > 0) len -= 3; }
                    break;
                case 'l':
                    if (EndsWith(buf, len, "ical")) { if (Measure(buf, len - 4) > 0) len -= 2; }
                    else if (EndsWith(buf, len, "ful")) { if (Measure(buf, len - 3) > 0) len -= 3; }
                    break;
                case 's':
                    if (EndsWith(buf, len, "ness")) { if (Measure(buf, len - 4) > 0) len -= 4; }
                    break;
            }
        }

        // Step 4
        if (len > 2)
        {
            int stem = -1;
            switch (buf[len - 2])
            {
                case 'a':
                    if (EndsWith(buf, len, "al")) stem = len - 2;
                    break;
                case 'c':
                    if (EndsWith(buf, len, "ance") || EndsWith(buf, len, "ence")) stem = len - 4;
                    break;
                case 'e':
                    if (EndsWith(buf, len, "er")) stem = len - 2;
                    break;
                case 'i':
                    if (EndsWith(buf, len, "ic")) stem = len - 2;
                    break;
                case 'l':
                    if (EndsWith(buf, len, "able") || EndsWith(buf, len, "ible")) stem = len - 4;
                    break;
                case 'n':
                    if (EndsWith(buf, len, "ant")) stem = len - 3;
                    else if (EndsWith(buf, len, "ement")) stem = len - 5;
                    else if (EndsWith(buf, len, "ment")) stem = len - 4;
                    else if (EndsWith(buf, len, "ent")) stem = len - 3;
                    break;
                case 'o':
                    if (EndsWith(buf, len, "ion") && len >= 4 && (buf[len - 4] == 's' || buf[len - 4] == 't'))
                        stem = len - 3;
                    else if (EndsWith(buf, len, "ou"))
                        stem = len - 2;
                    break;
                case 's':
                    if (EndsWith(buf, len, "ism")) stem = len - 3;
                    break;
                case 't':
                    if (EndsWith(buf, len, "ate") || EndsWith(buf, len, "iti")) stem = len - 3;
                    break;
                case 'u':
                    if (EndsWith(buf, len, "ous")) stem = len - 3;
                    break;
                case 'v':
                    if (EndsWith(buf, len, "ive")) stem = len - 3;
                    break;
                case 'z':
                    if (EndsWith(buf, len, "ize")) stem = len - 3;
                    break;
            }

            if (stem >= 0 && Measure(buf, stem) > 1)
                len = stem;
        }

        // Step 5a
        if (len > 1 && buf[len - 1] == 'e')
        {
            int m = Measure(buf, len - 1);
            if (m > 1 || (m == 1 && !EndsCvc(buf, len - 1)))
                len--;
        }

        // Step 5b
        if (len > 2 && buf[len - 1] == 'l' && EndsDoubleConsonant(buf, len) && Measure(buf, len - 1) > 1)
        {
            len--;
        }

        var resultSpan = buf[..len];
        if (resultSpan.SequenceEqual(word))
            return word;

        return new string(resultSpan);

        static bool bEnds(Span<char> b, int end, char ch) => end > 0 && b[end - 1] == ch;
    }
}
