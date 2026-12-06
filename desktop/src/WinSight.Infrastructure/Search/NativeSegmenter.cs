using System.Buffers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;


namespace WinSight.Infrastructure.Search;

/// <summary>Raised when the native Chinese segmenter cannot be loaded or fails. Lexical search degrades
/// visibly instead of silently returning nothing.</summary>
public sealed class SegmenterUnavailableException : Exception
{
    public SegmenterUnavailableException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Managed wrapper over winsight_segmenter.dll (jieba-rs). Indexing and querying must both go through this
/// so the lexical rules are identical on both sides.
/// </summary>
public static class NativeSegmenter
{
    private const string Library = "winsight_segmenter";
    private static readonly Lazy<IntPtr> Handle = new(() => Create(null, Array.Empty<string>()));
    private static readonly object Gate = new();

    static NativeSegmenter() => NativeLibrary.SetDllImportResolver(typeof(NativeSegmenter).Assembly, Resolve);

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != Library) return 0;
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64", "native", Library + ".dll"),
            Path.Combine(AppContext.BaseDirectory, Library + ".dll")
        };
        foreach (var candidate in candidates)
            if (File.Exists(candidate)) return NativeLibrary.Load(candidate);
        throw new DllNotFoundException($"Pinned native library '{Library}.dll' not found under '{AppContext.BaseDirectory}'.");
    }

    public static bool IsAvailable
    {
        get
        {
            try { _ = Handle.Value; return true; }
            catch (Exception error) when (error is DllNotFoundException or FileNotFoundException or EntryPointNotFoundException or BadImageFormatException or SegmenterUnavailableException) { return false; }
        }
    }

    /// <summary>
    /// Query-mode segmentation (precise, HMM on). Order-stable and NOT de-duplicated. The text is used as given;
    /// call <see cref="SegmentQuery"/> to apply the shared lexical normalization first.
    /// Throws when the native library is unusable.
    /// </summary>
    public static IReadOnlyList<string> Segment(string text) => SegmentCore(text, QueryMode);

    /// <summary>Normalizes like the lexical index, then segments in query mode. Throws when the library is unusable.</summary>
    public static IReadOnlyList<string> SegmentQuery(string text) => SegmentCore(SearchText.Normalize(text ?? ""), QueryMode);

    /// <summary>
    /// Index-mode segmentation (jieba search mode: whole words plus their sub-words, HMM on). Duplicates are kept so
    /// BM25 sees real term frequency. The text must already be normalized by the caller.
    /// </summary>
    internal static IReadOnlyList<string> SegmentForIndex(string normalizedText) => SegmentCore(normalizedText, IndexMode);

    internal static string SegmentForIndexJoined(string normalizedText) => SegmentCoreJoined(normalizedText, IndexMode);

    internal static unsafe string[] SegmentBatchForIndexJoined(IReadOnlyList<string> normalizedTexts)
    {
        int count = normalizedTexts.Count;
        if (count == 0) return Array.Empty<string>();
        if (count <= 4) return SegmentBatchFallback(normalizedTexts);

        const int SingleItemUtf8Cap = 1_048_576;
        const int BatchUtf8Cap = 64 * 1024 * 1024;
        var itemByteCounts = ArrayPool<int>.Shared.Rent(count);
        int totalInputBytes = 0;
        try
        {
            for (int i = 0; i < count; i++)
            {
                var item = normalizedTexts[i];
                if (string.IsNullOrEmpty(item))
                {
                    itemByteCounts[i] = 0;
                    continue;
                }
                int bytes = Encoding.UTF8.GetMaxByteCount(item.Length) >= SingleItemUtf8Cap
                    ? Encoding.UTF8.GetByteCount(item)
                    : Encoding.UTF8.GetByteCount(item);
                if (bytes >= SingleItemUtf8Cap || totalInputBytes + bytes > BatchUtf8Cap)
                    return SegmentBatchFallback(normalizedTexts);
                itemByteCounts[i] = bytes;
                totalInputBytes += bytes;
            }

            if (totalInputBytes == 0)
            {
                var empties = new string[count];
                Array.Fill(empties, string.Empty);
                return empties;
            }

            var handle = LoadHandle();
            var utf8Buf = ArrayPool<byte>.Shared.Rent(Math.Max(1, totalInputBytes));
            var offsets = ArrayPool<nuint>.Shared.Rent(count);
            var lengths = ArrayPool<nuint>.Shared.Rent(count);
            try
            {
                int cursor = 0;
                for (int i = 0; i < count; i++)
                {
                    offsets[i] = (nuint)cursor;
                    int byteLen = itemByteCounts[i];
                    if (byteLen == 0)
                    {
                        lengths[i] = 0;
                        continue;
                    }
                    int written = Encoding.UTF8.GetBytes(normalizedTexts[i].AsSpan(), utf8Buf.AsSpan(cursor, byteLen));
                    lengths[i] = (nuint)written;
                    cursor += written;
                }

                IntPtr flatTokens = IntPtr.Zero;
                nuint totalOutBytes = 0;
                IntPtr itemLensPtr = IntPtr.Zero;
                int status;
                try
                {
                    status = ws_segment_batch_ex(
                        handle, utf8Buf, offsets, lengths, (nuint)count, IndexMode,
                        out flatTokens, out totalOutBytes, out itemLensPtr);
                }
                catch (EntryPointNotFoundException)
                {
                    return SegmentBatchFallback(normalizedTexts);
                }

                try
                {
                    if (status != 0)
                        throw new SegmenterUnavailableException($"Batch segmenter rejected input (status {status}).");

                    var output = new string[count];
                    if (itemLensPtr == IntPtr.Zero || totalOutBytes == 0)
                    {
                        Array.Fill(output, string.Empty);
                        return output;
                    }

                    var itemLens = new ReadOnlySpan<nuint>((void*)itemLensPtr, count);
                    var flatSpan = new ReadOnlySpan<byte>((void*)flatTokens, checked((int)totalOutBytes));
                    int outCursor = 0;
                    var charBuf = ArrayPool<char>.Shared.Rent(Math.Min(65536, Math.Max(256, checked((int)totalOutBytes))));
                    try
                    {
                        for (int i = 0; i < count; i++)
                        {
                            int itemLen = checked((int)itemLens[i]);
                            if (itemLen == 0)
                            {
                                output[i] = string.Empty;
                                continue;
                            }
                            var itemSlice = flatSpan.Slice(outCursor, itemLen);
                            outCursor += itemLen;
                            if (charBuf.Length < itemLen)
                            {
                                ArrayPool<char>.Shared.Return(charBuf);
                                charBuf = ArrayPool<char>.Shared.Rent(itemLen);
                            }
                            int charsWritten = Encoding.UTF8.GetChars(itemSlice, charBuf);
                            var charSpan = charBuf.AsSpan(0, charsWritten);
                            charSpan.Replace('\n', ' ');
                            output[i] = new string(charSpan);
                        }
                    }
                    finally
                    {
                        ArrayPool<char>.Shared.Return(charBuf);
                    }
                    return output;
                }
                finally
                {
                    if (flatTokens != IntPtr.Zero) ws_segment_free_tokens(flatTokens, totalOutBytes);
                    if (itemLensPtr != IntPtr.Zero) ws_segment_free_lens(itemLensPtr, (nuint)count);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(utf8Buf);
                ArrayPool<nuint>.Shared.Return(offsets);
                ArrayPool<nuint>.Shared.Return(lengths);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(itemByteCounts);
        }
    }

    private static string[] SegmentBatchFallback(IReadOnlyList<string> normalizedTexts)
    {
        var result = new string[normalizedTexts.Count];
        for (int i = 0; i < normalizedTexts.Count; i++)
            result[i] = SegmentForIndexJoined(normalizedTexts[i]);
        return result;
    }

    private const uint QueryMode = 0, IndexMode = 1;

    private const int SafeUtf8SliceBytes = 512 * 1024;

    private static string SegmentCoreRaw(string text, uint mode)
    {
        if (Encoding.UTF8.GetMaxByteCount(text.Length) < 1_048_576 || Encoding.UTF8.GetByteCount(text) < 1_048_576)
            return SegmentCoreRawSingle(text, mode);

        var sb = new StringBuilder();
        int pos = 0;
        while (pos < text.Length)
        {
            int end = Math.Min(text.Length, pos + SafeUtf8SliceBytes / 3);
            if (end == pos) end = Math.Min(text.Length, pos + 1);
            while (end < text.Length && Encoding.UTF8.GetByteCount(text.AsSpan(pos, end - pos)) < SafeUtf8SliceBytes)
            {
                int step = Math.Min(text.Length - end, 4096);
                if (Encoding.UTF8.GetByteCount(text.AsSpan(pos, end + step - pos)) >= SafeUtf8SliceBytes)
                    break;
                end += step;
            }
            if (end < text.Length && char.IsHighSurrogate(text[end - 1])) end--;
            if (end <= pos) end = Math.Min(text.Length, pos + (char.IsHighSurrogate(text[pos]) ? 2 : 1));
            if (end < text.Length)
            {
                int nl = text.LastIndexOf('\n', end - 1, end - pos);
                if (nl > pos) end = nl + 1;
                else
                {
                    int ws = text.LastIndexOf(' ', end - 1, end - pos);
                    if (ws > pos) end = ws + 1;
                }
            }
            var chunk = SegmentCoreRawSingle(text[pos..end], mode);
            if (chunk.Length > 0)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(chunk);
            }
            pos = end;
        }
        return sb.ToString();
    }

    private static unsafe string SegmentCoreRawSingle(string text, uint mode)
    {
        var handle = LoadHandle();
        int maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        var bytes = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            int byteCount = Encoding.UTF8.GetBytes(text.AsSpan(), bytes.AsSpan());
            var status = ws_segment_text_ex(handle, bytes, (nuint)byteCount, mode, out var tokens, out var length);
            if (status != 0)
            {
                if (tokens != IntPtr.Zero) ws_segment_free_tokens(tokens, length);
                throw new SegmenterUnavailableException($"Segmenter rejected input (status {status}).");
            }
            try
            {
                if (tokens == IntPtr.Zero || length == 0) return string.Empty;
                return Encoding.UTF8.GetString(new ReadOnlySpan<byte>((void*)tokens, checked((int)length)));
            }
            finally
            {
                ws_segment_free_tokens(tokens, length);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    private static IReadOnlyList<string> SegmentCore(string text, uint mode)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<string>();
        var raw = SegmentCoreRaw(text, mode);
        return raw.Length == 0 ? Array.Empty<string>() : raw.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string SegmentCoreJoined(string text, uint mode)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var raw = SegmentCoreRaw(text, mode);
        if (raw.Length == 0) return string.Empty;
        return raw.IndexOf('\n') >= 0 ? raw.Replace('\n', ' ') : raw;
    }

    /// <summary>Stable fingerprint of the lexicon configuration, stored with the index metadata.</summary>
    public static string Fingerprint(IEnumerable<string> userWords)
    {
        var ordered = userWords.Distinct(StringComparer.Ordinal).OrderBy(w => w, StringComparer.Ordinal).ToArray();
        var payload = Encoding.UTF8.GetBytes("jieba-rs=0.11.0|schema=3|hmm=on|index=search|tf=kept|norm=shared|user=" + string.Join('\u0001', ordered));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)).ToLowerInvariant();
    }

    private static IntPtr LoadHandle()
    {
        if (Handle.IsValueCreated) return Handle.Value;
        try
        {
            lock (Gate) { return Handle.Value; }
        }
        catch (Exception error) when (error is DllNotFoundException or FileNotFoundException or EntryPointNotFoundException or BadImageFormatException or SegmenterUnavailableException)
        {
            throw new SegmenterUnavailableException("The Chinese segmenter library is not available.", error);
        }
    }

    private static IntPtr Create(string? baseDictionary, IReadOnlyList<string> userWords)
    {
        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { @base = baseDictionary, user = userWords }));
        IntPtr handle = IntPtr.Zero;
        var status = ws_segment_new(payload, (nuint)payload.Length, out handle);
        if (status != 0 || handle == IntPtr.Zero) throw new SegmenterUnavailableException($"Segmenter failed to initialise (status {status}).");
        return handle;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ws_segment_new(byte[] dictJsonUtf8, nuint length, out IntPtr handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ws_segment_text_ex(IntPtr handle, byte[] textUtf8, nuint length, uint mode, out IntPtr tokens, out nuint tokenLength);

    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ws_segment_free_tokens(IntPtr tokens, nuint length);

    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ws_segment_batch_ex(IntPtr handle, byte[] textsUtf8, nuint[] textOffsets, nuint[] textLengths, nuint itemCount, uint mode, out IntPtr tokens, out nuint totalLength, out IntPtr itemLens);

    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ws_segment_free_lens(IntPtr itemLens, nuint count);

    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ws_segment_free(IntPtr handle);
}
