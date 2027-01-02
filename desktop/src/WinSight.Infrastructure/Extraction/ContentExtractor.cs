using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WinSight.Core;
using WinSight.Infrastructure.Media;
using WinSight.Infrastructure.Search;
using UglyToad.PdfPig;

namespace WinSight.Infrastructure.Extraction;

public sealed partial class ContentExtractor : IContentExtractor
{
    private readonly NativeMediaProcessClient? nativeMedia;
    public ContentExtractor() { }
    internal ContentExtractor(NativeMediaProcessClient? nativeMedia) => this.nativeMedia = nativeMedia;
    internal const int MaxCharacters = 9_000_000;
    internal const int MaxSegments = 5000;
    internal const long MaxBytes = 32L * 1024 * 1024;

    [GeneratedRegex("[ \\t\u00A0]+", RegexOptions.None, 2000)]
    private static partial Regex HorizontalSpaceRegex();
    [GeneratedRegex(@"\n\s*\n\s*\n+", RegexOptions.None, 2000)]
    private static partial Regex BlankLinesRegex();
    [GeneratedRegex(@"<script\b.*?</script\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, 2000)]
    private static partial Regex HtmlScriptRegex();
    [GeneratedRegex(@"<style\b.*?</style\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, 2000)]
    private static partial Regex HtmlStyleRegex();
    [GeneratedRegex(@"<!--.*?-->", RegexOptions.IgnoreCase | RegexOptions.Singleline, 2000)]
    private static partial Regex HtmlCommentRegex();
    [GeneratedRegex(@"<head\b.*?</head\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, 2000)]
    private static partial Regex HtmlHeadRegex();
    [GeneratedRegex(@"<(br|/p|/div|/li|/h[1-6]|/tr|/section|/article)\b[^>]*>", RegexOptions.IgnoreCase, 2000)]
    private static partial Regex HtmlBlockBreakRegex();
    [GeneratedRegex("<[^>]+>", RegexOptions.None, 2000)]
    private static partial Regex HtmlTagRegex();

    public bool CanExtract(string path, bool code) => FilePolicy.Kind(path, code) is not null;

    internal bool HasNativeMedia => nativeMedia is not null;

    internal async Task<(ExtractionResult Result, CachedOcrPage? NewOcrEntry)> ExtractImageWithOcrCacheAsync(
        string path, CachedOcrPage? cachedOcr, CancellationToken cancellationToken)
    {
        using var file = SafeFile.Open(path);
        var stream = file.Stream ?? throw new IOException("Empty file stream.");
        if (stream.CanSeek && stream.Length >= 4)
        {
            Span<byte> header = stackalloc byte[16];
            int n = stream.Read(header);
            stream.Position = 0;
            if (n >= 5 && header[..5].SequenceEqual("%PDF-"u8))
                return (new([], "skipped", "Extension mismatch: file header is PDF, not a raster image."), null);
            if (n >= 8 && header[..8].SequenceEqual<byte>([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]))
                return (new([], "skipped", "Extension mismatch: file header is legacy Office OLE2, not a raster image."), null);
            if (n >= 4 && header[..4].SequenceEqual<byte>([0x50, 0x4B, 0x03, 0x04]))
                return (new([], "skipped", "Extension mismatch: file header is ZIP/OOXML archive, not a raster image."), null);
            if (n >= 4 && header[..4].SequenceEqual("8BPS"u8))
                return (new([], "skipped", "Extension mismatch: file header is Photoshop PSD (8BPS), not a raster image."), null);
        }
        if (nativeMedia is null)
            return (new([new("image", "image", null, null, null)], "partial", "Native image inspection is not configured; EXIF/OCR is unavailable."), null);

        NativeImageInspection image;
        try
        {
            image = await nativeMedia.InspectImageAsync(path, skipOcr: cachedOcr is not null, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex) when (ex.Message.Contains("40 MP / 32768", StringComparison.Ordinal))
        {
            return (new([], "skipped", "Image dimensions exceed the 40 MP / 32768 px safety limit; OCR was skipped."), null);
        }

        if (cachedOcr is not null)
        {
            bool truncated = cachedOcr.Truncated || image.State != "done";
            string? detail = image.Detail;
            if (cachedOcr.Truncated)
                detail = string.IsNullOrWhiteSpace(detail) ? "OCR coverage partial (cached)." : detail + " OCR coverage partial.";
            image = image with
            {
                OcrText = cachedOcr.Text,
                OcrRegions = cachedOcr.Regions,
                OcrRegionsTruncated = cachedOcr.Truncated,
                State = truncated ? "partial" : "done",
                Detail = detail
            };
            return (NativeImageExtraction.Create(image, Title(path)), null);
        }

        var entry = new CachedOcrPage(0, image.OcrText, image.OcrRegions, image.OcrRegionsTruncated || image.State != "done");
        return (NativeImageExtraction.Create(image, Title(path)), entry);
    }

    public Task<ExtractionResult> ExtractAsync(string path, bool code, CancellationToken cancellationToken = default) =>
        ExtractAsync(path, code, new DocumentExtractionOptions(), cancellationToken);

    public async Task<ExtractionResult> ExtractAsync(string path, bool code, DocumentExtractionOptions options,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        path = FilePolicy.Normalize(path);
        var kind = FilePolicy.Kind(path, code);
        if (kind is null) return new([], "skipped", "Unsupported, generated, data or secret file type.");
        using var file = SafeFile.Open(path);
        return await ExtractAsync(path, file.Stream!, code, options, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<ExtractionResult> ExtractAsync(string path, Stream stream, bool code, DocumentExtractionOptions options,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        path = FilePolicy.Normalize(path);
        var kind = FilePolicy.Kind(path, code);
        if (kind is null) return new([], "skipped", "Unsupported, generated, data or secret file type.");
        var limit = code ? FilePolicy.Extension(path) == "ipynb" ? 20L << 20 : 1L << 20 : MaxBytes;
        if (stream.Length > limit) return new([], "skipped", $"File exceeds extraction byte limit ({limit}).");
        if (stream.Length == 0) return new([], "skipped", "Empty file.");
        if (kind is "audio" or "video")
            return new([], "skipped", "Unsupported: native audio windows/video frame extraction is not implemented; no whole-file or filename-only semantic fallback.");
        if (kind is "image" or "screenshot")
            return (await ExtractImageWithOcrCacheAsync(path, cachedOcr: null, cancellationToken).ConfigureAwait(false)).Result;
        if (kind == "pdf") return ReadPdf(stream, path, cancellationToken);
        var ext = FilePolicy.Extension(path);
        if (code && ext is "ts" or "mts")
        {
            var header = new byte[600];
            var length = await stream.ReadAsync(header, cancellationToken);
            stream.Position = 0;
            if (length >= 400 && (header[0] == 0x47 && header[188] == 0x47 && header[376] == 0x47
                || header[4] == 0x47 && header[196] == 0x47 && header[388] == 0x47))
                return new([], "skipped", "MPEG transport stream, not TypeScript source.");
        }
        if (code && ext == "ipynb") return await ReadNotebookAsync(stream, path, cancellationToken);
        if (!code && FilePolicy.LegacyBinaryOffice.Contains(ext))
        {
            // OLE/BIFF parsing only ever runs in the isolated host: a malformed file can end that short-lived process, not this one.
            if (nativeMedia is not null && FilePolicy.LegacyOfficeText.Contains(ext))
            {
                var legacy = await nativeMedia.ExtractLegacyOfficeTextAsync(path, cancellationToken).ConfigureAwait(false);
                if (legacy.State == "skipped") return new([], "skipped", legacy.Detail ?? $"No searchable text in the legacy .{ext} file.");
                if (legacy.Text.Contains("PRIVATE KEY-----", StringComparison.Ordinal)) return new([], "skipped", "Content holds a private key.");
                var (legacyChunks, legacyOmitted) = Chunks(legacy.Text, cancellationToken);
                return Result(legacyChunks, legacy.State == "partial" || legacyOmitted, legacy.Detail ?? "Document text/chunk limit reached.", Path.GetFileNameWithoutExtension(path));
            }
            return new([], "skipped", $"Legacy binary Office format .{ext} is not extracted"
                + (FilePolicy.LegacyOfficeText.Contains(ext) ? " because the isolated reader host is unavailable" : " (WPS formats are not supported)")
                + "; save it as .docx/.xlsx/.pptx (or PDF) to make its content searchable. The file name remains searchable.");
        }
        if (!code && ext is "docx" or "pptx" or "xlsx")
        {
            // Legacy OLE2 .doc/.xls/.ppt files renamed to .docx/.xlsx/.pptx lack a ZIP EOCD; route them to the isolated legacy reader.
            if (stream.CanSeek && stream.Length >= 6)
            {
                Span<byte> peek = stackalloc byte[256];
                int n = stream.Read(peek);
                stream.Position = 0;
                if (nativeMedia is not null && n >= 8 && peek[..8].SequenceEqual<byte>([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]))
                {
                    var legacy = await nativeMedia.ExtractLegacyOfficeTextAsync(path, cancellationToken).ConfigureAwait(false);
                    if (legacy.State == "skipped") return new([], "skipped", legacy.Detail ?? $"No searchable text in the legacy OLE2 .{ext} file.");
                    if (legacy.Text.Contains("PRIVATE KEY-----", StringComparison.Ordinal)) return new([], "skipped", "Content holds a private key.");
                    var (legacyChunks, legacyOmitted) = Chunks(legacy.Text, cancellationToken);
                    return Result(legacyChunks, legacy.State == "partial" || legacyOmitted, legacy.Detail ?? "Document text/chunk limit reached.", Path.GetFileNameWithoutExtension(path));
                }
                if (LooksLikeHtmlHeader(peek[..n]))
                {
                    var (htmlRaw, htmlTruncated) = await ReadTextAsync(stream, cancellationToken);
                    var htmlBody = HtmlText(htmlRaw);
                    if (htmlBody.Contains("PRIVATE KEY-----", StringComparison.Ordinal)) return new([], "skipped", "Content holds a private key.");
                    if (htmlBody.Contains('\0')) return new([], "skipped", "Not text (NUL characters).");
                    var (htmlChunks, htmlOmitted) = Chunks(htmlBody, cancellationToken);
                    return Result(htmlChunks, htmlTruncated || htmlOmitted, "Document text/chunk limit reached.", Path.GetFileNameWithoutExtension(path));
                }
            }
            return OfficeDocumentExtractor.Read(stream, ext, Path.GetFileNameWithoutExtension(path), options, cancellationToken);
        }
        string text;
        var truncated = false;
        if (!code && ext == "odt")
        {
            text = OdfText.Extract(stream, MaxCharacters, cancellationToken);
            if (text.Length > MaxCharacters) { text = Prefix(text, MaxCharacters); truncated = true; }
        }
        else if (!code && ext == "rtf")
        {
            (text, truncated) = await ReadDecodedAsync(stream, Encoding.Latin1, cancellationToken);
            text = RtfText.Extract(text, MaxCharacters, cancellationToken);
            if (text.Length > MaxCharacters) { text = Prefix(text, MaxCharacters); truncated = true; }
        }
        else (text, truncated) = await ReadTextAsync(stream, cancellationToken);
        if (!code && ext is "html" or "htm") text = HtmlText(text);
        if (text.Contains("PRIVATE KEY-----", StringComparison.Ordinal)) return new([], "skipped", "Content holds a private key.");
        if (text.Contains('\0')) return new([], "skipped", "Not text (NUL characters).");
        if (code)
        {
            var reason = CodeRejection(text, FilePolicy.Sources.Contains(ext));
            if (reason is not null) return new([], "skipped", reason);
            var (segments, cut) = CodeLines(text, cancellationToken);
            return Result(segments, truncated || cut, "Code input or line/segment limit reached.", Title(path));
        }
        var (chunks, omitted) = Chunks(text, cancellationToken);
        return Result(chunks, truncated || omitted, "Document text/chunk limit reached.", Path.GetFileNameWithoutExtension(path));
    }

    private static bool LooksLikeHtmlHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            bytes = bytes[3..];
        int i = 0;
        while (i < bytes.Length && bytes[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            i++;
        var trimmed = bytes[i..];
        return trimmed.Length >= 14 && System.Text.Ascii.EqualsIgnoreCase(trimmed[..14], "<!DOCTYPE html"u8)
            || trimmed.Length >= 5 && System.Text.Ascii.EqualsIgnoreCase(trimmed[..5], "<html"u8);
    }

    private static ExtractionResult Result(List<IndexSegment> segments, bool partial, string detail, string title) =>
        new(segments, partial ? "partial" : segments.Count == 0 ? "skipped" : "done",
            partial ? detail : segments.Count == 0 ? "No searchable text." : null,
            JsonSerializer.Serialize(new { title, segments = segments.Count }));

    private static async Task<(string Text, bool Truncated)> ReadTextAsync(Stream stream, CancellationToken token)
    {
        // UTF-8 (strict) first; UTF-16 BOMs are honoured rather than read as NUL-bearing binary. A legacy Windows file that is
        // not UTF-8 is far more often GBK/GB18030 than Latin-1 for this product's users, so it is detected by byte structure.
        try { return await ReadDecodedAsync(stream, new UTF8Encoding(false, true), token); }
        catch (DecoderFallbackException) { }
        stream.Position = 0;
        var sample = new byte[Math.Min(stream.Length, 1 << 20)];
        await stream.ReadExactlyAsync(sample, token);
        if (LegacyText.LooksLikeGb18030(sample) && LegacyText.TryGetEncoding(54936, strict: true) is { } gb)
        {
            stream.Position = 0;
            try { return await ReadDecodedAsync(stream, gb, token); }
            catch (DecoderFallbackException) { }
        }
        stream.Position = 0;
        return await ReadDecodedAsync(stream, Encoding.Latin1, token);
    }
    private static async Task<(string Text, bool Truncated)> ReadDecodedAsync(Stream stream, Encoding encoding, CancellationToken token)
    {
        using var reader = new StreamReader(stream, encoding, true, 65536, true);
        var output = new StringBuilder();
        var buffer = new char[16384];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var count = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, MaxCharacters + 1 - output.Length)), token);
            if (count == 0) return (output.ToString(), false);
            output.Append(buffer, 0, count);
            if (output.Length > MaxCharacters) return (Prefix(output.ToString(), MaxCharacters), true);
        }
    }

    private static byte[] ReadPdfBytes(Stream stream, long maxBytes, CancellationToken token)
    {
        if (stream is MemoryStream ms
            && ms.Position == 0
            && ms.TryGetBuffer(out var seg)
            && seg.Offset == 0
            && seg.Array is not null
            && seg.Count == seg.Array.Length
            && seg.Count <= maxBytes)
        {
            return seg.Array;
        }

        const int chunkSize = 65536;
        if (stream.CanSeek)
        {
            stream.Position = 0;
            long length = stream.Length;
            if (length > maxBytes)
                throw new InvalidDataException($"PDF exceeds extraction byte limit ({maxBytes}).");
            byte[] bytes = new byte[(int)length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                token.ThrowIfCancellationRequested();
                int toRead = Math.Min(chunkSize, bytes.Length - offset);
                int read = stream.Read(bytes, offset, toRead);
                if (read <= 0)
                {
                    Array.Resize(ref bytes, offset);
                    break;
                }
                offset += read;
            }
            return bytes;
        }

        using var bufferStream = new MemoryStream();
        byte[] chunk = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            long total = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int read = stream.Read(chunk, 0, chunkSize);
                if (read <= 0) break;
                total += read;
                if (total > maxBytes)
                    throw new InvalidDataException($"PDF exceeds extraction byte limit ({maxBytes}).");
                bufferStream.Write(chunk, 0, read);
            }
            return bufferStream.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static ExtractionResult ReadPdf(Stream stream, string path, CancellationToken token)
    {
        byte[] pdfBytes = ReadPdfBytes(stream, MaxBytes, token);
        PdfDocument pdf;
        try
        {
            pdf = PdfDocument.Open(pdfBytes);
        }
        catch (UglyToad.PdfPig.Exceptions.PdfDocumentEncryptedException)
        {
            return new([], "skipped", "The PDF is password-protected; its text cannot be indexed.");
        }
        catch (UglyToad.PdfPig.Core.PdfDocumentFormatException)
        {
            if (!HasValidPdfFraming(pdfBytes))
                throw;

            return CreatePdfPigFallbackResult(
                Path.GetFileNameWithoutExtension(path),
                pages: 1,
                shortPages: 1,
                failedPages: 0,
                textLimited: false,
                "PdfPig could not parse PDF structure; delegating to native PDF renderer/OCR.");
        }
        using var _ = pdf;
        var segments = new List<IndexSegment>();
        var pageLimit = Math.Min(pdf.NumberOfPages, MaxSegments);
        var partial = pdf.NumberOfPages > MaxSegments;
        var textLimited = partial;
        var chars = 0;
        var noText = 0;
        var failedPages = 0;
        Exception? firstPageError = null;
        var rasterPages = new List<int>();
        for (var i = 1; i <= pageLimit; i++)
        {
            token.ThrowIfCancellationRequested();
            string text;
            try
            {
                var page = pdf.GetPage(i);
                if (page.NumberOfImages > 0) rasterPages.Add(i);
                var sb = new System.Text.StringBuilder();
                foreach (var word in page.GetWords())
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(word.Text);
                    if (sb.Length >= 65536) break;
                }
                text = sb.ToString().Trim();
            }
            catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
            {
                firstPageError ??= error;
                failedPages++;
                partial = true;
                continue;
            }
            // PDF rendering/OCR are not available through PdfPig; scans must not look successfully indexed.
            if (text.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
                return new([], "skipped", "Secret key material excluded.");
            if (text.Length < 200) { noText++; partial = true; }
            if (text.Length == 0) continue;
            var remaining = Math.Min(65536, MaxCharacters - chars);
            if (text.Length > remaining) { text = Prefix(text, remaining); partial = true; textLimited = true; }
            if (text.Length > 0) segments.Add(new("page", "text", i, null, text, Source: new(new("pdf-page", Page: i), Fields: DocumentSearchQuery.FieldsFromText(text))));
            chars += text.Length;
            if (chars >= MaxCharacters) { textLimited |= i < pdf.NumberOfPages; partial |= textLimited; break; }
        }
        if (pageLimit > 0 && failedPages == pageLimit && segments.Count == 0 && firstPageError is not null)
        {
            if (firstPageError is UglyToad.PdfPig.Core.PdfDocumentFormatException && HasValidPdfFraming(pdfBytes))
            {
                var pdfTitle = string.IsNullOrWhiteSpace(pdf.Information.Title)
                    ? Path.GetFileNameWithoutExtension(path)
                    : pdf.Information.Title;
                return CreatePdfPigFallbackResult(
                    pdfTitle,
                    pages: pdf.NumberOfPages,
                    shortPages: pageLimit,
                    failedPages: failedPages,
                    textLimited: textLimited,
                    "PdfPig could not parse PDF page content; delegating to native PDF renderer/OCR.");
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstPageError).Throw();
        }
        var detail = partial
            ? $"Text-only PDF: {noText} short/scan pages need rendering/OCR; limits {MaxSegments} pages/{MaxCharacters} characters. Text order/layout may differ from PDFium."
              + (failedPages > 0 ? $" ({failedPages} unreadable pages skipped.)" : "")
            : null;
        return new(segments, partial ? "partial" : segments.Count == 0 ? "skipped" : "done",
            detail,
            JsonSerializer.Serialize(new { title = string.IsNullOrWhiteSpace(pdf.Information.Title) ? Path.GetFileNameWithoutExtension(path) : pdf.Information.Title, pages = pdf.NumberOfPages, short_pages = noText, failed_pages = failedPages, text_limits_reached = textLimited, raster_pages = rasterPages }));
    }

    private static bool HasValidPdfFraming(byte[] pdfBytes)
    {
        if (pdfBytes.Length == 0 || !pdfBytes.AsSpan().ContainsAnyExcept((byte)0))
            return false;
        int headerSearchLen = Math.Min(pdfBytes.Length, 1024);
        int tailLen = Math.Min(pdfBytes.Length, 4096);
        return pdfBytes.AsSpan(0, headerSearchLen).IndexOf("%PDF-"u8) >= 0
            && pdfBytes.AsSpan(pdfBytes.Length - tailLen, tailLen).LastIndexOf("%%EOF"u8) >= 0;
    }

    private static ExtractionResult CreatePdfPigFallbackResult(string title, int pages, int shortPages, int failedPages, bool textLimited, string detail) =>
        new([], "partial", detail,
            JsonSerializer.Serialize(new
            {
                title,
                pages,
                short_pages = shortPages,
                failed_pages = failedPages,
                text_limits_reached = textLimited,
                raster_pages = Array.Empty<int>(),
                pdfpig_fallback = true
            }));

    private static async Task<ExtractionResult> ReadNotebookAsync(Stream stream, string path, CancellationToken token)
    {
        using var notebook = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 64 }, token);
        var root = notebook.RootElement;
        JsonElement cells;
        if (!root.TryGetProperty("cells", out cells))
        {
            if (!root.TryGetProperty("worksheets", out var sheets) || sheets.ValueKind != JsonValueKind.Array || sheets.GetArrayLength() == 0 || !sheets[0].TryGetProperty("cells", out cells))
                throw new InvalidDataException("Not a supported Jupyter notebook.");
        }
        if (cells.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Notebook cells must be an array.");
        var segments = new List<IndexSegment>();
        var characters = 0;
        var number = 0;
        var partial = false;
        foreach (var cell in cells.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            number++;
            if (!cell.TryGetProperty("source", out var source) && !cell.TryGetProperty("input", out source)) continue;
            var text = source.ValueKind switch
            {
                JsonValueKind.String => source.GetString()!,
                JsonValueKind.Array => ConcatStringArray(source),
                _ => throw new InvalidDataException("Notebook cell source must be a string or strings.")
            };
            characters += text.Length;
            if (characters > 1 << 20) return new([], "skipped", "Notebook source exceeds 1 MiB characters.");
            var rejected = CodeRejection(text, true);
            if (rejected is not null) return new([], "skipped", rejected);
            var (pieces, cut) = CodeLines(text, token);
            partial |= cut;
            foreach (var piece in pieces)
            {
                if (segments.Count >= MaxSegments) { partial = true; break; }
                segments.Add(piece with { Kind = "cells", Location = number, LocationEnd = number });
            }
            if (segments.Count >= MaxSegments) { partial = true; break; }
        }
        return Result(segments, partial, "Notebook line/cell limit reached.", Title(path));
    }

    private static string ConcatStringArray(JsonElement array)
    {
        var sb = new StringBuilder();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Notebook cell source array must contain only strings.");
            sb.Append(item.GetString());
        }
        return sb.ToString();
    }

    private static string? CodeRejection(string text, bool source)
    {
        if (text.Contains("PRIVATE KEY-----", StringComparison.Ordinal)) return "Content holds a private key.";
        if (text.Contains('\0')) return "Not text (NUL characters).";
        if (!source) return null;
        var top = Prefix(text, 1000);
        if (new[] { "DO NOT EDIT", "@generated", "Code generated by", "Autogenerated by", "Generated by the protocol" }.Any(top.Contains)) return "Generated code.";
        var lines = text.Split('\n');
        return text.Length / Math.Max(1, lines.Length) > 300 && lines.Any(l => l.Length > 3000) ? "Minified code." : null;
    }

    private static (List<IndexSegment>, bool) CodeLines(string text, CancellationToken token)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var segments = new List<IndexSegment>();
        var partial = false;
        var start = 0;
        while (start < lines.Length && segments.Count < MaxSegments)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(lines[start])) { start++; continue; }
            var end = start + 1;
            var length = lines[start].Length;
            while (end < lines.Length && length + 1 + lines[end].Length <= 1800) { length += 1 + lines[end].Length; end++; }
            var natural = end >= lines.Length;
            if (!natural)
            {
                var offset = length;
                for (var cut = end; cut > start + 1 && offset >= 720; cut--)
                {
                    if (string.IsNullOrWhiteSpace(lines[cut - 1]) || (cut < lines.Length && StartsBlock(lines[cut]))) { end = cut; natural = true; break; }
                    offset -= lines[cut - 1].Length + 1;
                }
            }
            var last = end;
            while (last > start + 1 && string.IsNullOrWhiteSpace(lines[last - 1])) last--;
            var body = string.Join("\n", lines[start..last]);
            if (body.Length > 4000) { body = Prefix(body, 4000); partial = true; }
            segments.Add(new("lines", "text", start + 1, last, body));
            start = natural ? end : Math.Max(end - 2, start + 1);
        }
        return (segments, partial || start < lines.Length);
    }
    private static bool StartsBlock(string line) => line.Length > 0 && !char.IsWhiteSpace(line[0]) && !"})]".Contains(line[0])
        && !new[] { "end", "fi", "done", "esac", "@end", "#endif", "end;", "end)" }.Contains(line.Trim());

    // Chunk budget in ESTIMATED MODEL TOKENS, not characters. Latin text averages about 4 characters per token (so the
    // budget is the same 1800 characters as before), CJK about 1.5, which keeps Chinese chunks at a comparable
    // embedding granularity instead of 3-4 times longer.
    internal const int ChunkTokens = 450, OverlapTokens = 50;
    private const double LatinTokenCost = 1.0 / 4.0, CjkTokenCost = 1.0 / 1.5, SurrogateTokenCost = 1.0 / 2.0;

    private static double TokenCost(char c) =>
        c is >= '\u3400' and <= '\u9fff' or >= '\uf900' and <= '\ufaff' or >= '\u3040' and <= '\u30ff' or >= '\uac00' and <= '\ud7af' ? CjkTokenCost
        : char.IsSurrogate(c) ? SurrogateTokenCost : LatinTokenCost;

    private static bool IsSentenceEnd(string text, int index) // index = the punctuation character
    {
        char c = text[index];
        if (c is '\u3002' or '\uff01' or '\uff1f' or '\uff1b' or '\u2026') return true;
        if (c is '.' or '!' or '?' or ';') return index + 1 >= text.Length || char.IsWhiteSpace(text[index + 1]);
        return false;
    }

    private static bool IsClauseMark(char c) => c is '\uff0c' or '\u3001' or '\uff1a' or ',' or ':';

    /// <summary>Furthest end (exclusive) of a chunk starting at <paramref name="start"/> that fits <paramref name="tokens"/>.</summary>
    private static int FitEnd(string text, int start, int tokens)
    {
        double used = 0;
        int i = start;
        while (i < text.Length)
        {
            double cost = TokenCost(text[i]);
            if (used + cost > tokens) break;
            used += cost;
            i++;
        }
        if (i < text.Length && i > start && char.IsHighSurrogate(text[i - 1])) i--;
        return Math.Max(i, start + 1);
    }

    /// <summary>
    /// Picks the cut nearest to <paramref name="end"/> in the upper half of the chunk, preferring paragraph, line,
    /// sentence, whitespace and clause boundaries in that order. Falls back to a hard cut only when none exists.
    /// </summary>
    private static int BestBoundary(string text, int start, int end)
    {
        int floor = start + (end - start) / 2;
        for (int level = 0; level < 5; level++)
            for (int i = end; i > floor; i--)
            {
                bool hit = level switch
                {
                    0 => i >= 2 && text[i - 1] == '\n' && text[i - 2] == '\n',
                    1 => text[i - 1] == '\n',
                    2 => IsSentenceEnd(text, i - 1),
                    3 => i < text.Length && char.IsWhiteSpace(text[i]),
                    _ => IsClauseMark(text[i - 1])
                };
                if (hit) return i;
            }
        if (end < text.Length && char.IsHighSurrogate(text[end - 1])) end--;
        return end;
    }

    /// <summary>Start of the next chunk: about <see cref="OverlapTokens"/> before <paramref name="end"/>, snapped to a boundary.</summary>
    private static int NextStart(string text, int start, int end)
    {
        double used = 0;
        int back = end;
        while (back > start && used + TokenCost(text[back - 1]) <= OverlapTokens) { used += TokenCost(text[back - 1]); back--; }
        int next = back;
        for (int p = back; p < end; p++)
        {
            bool boundary = p > 0 && (text[p - 1] == '\n' || IsSentenceEnd(text, p - 1) || char.IsWhiteSpace(text[p - 1]) || IsClauseMark(text[p - 1]));
            if (boundary) { next = p; break; }
        }
        next = Math.Max(next, start + 1);
        if (next < text.Length && char.IsLowSurrogate(text[next])) next++;
        return Math.Min(next, end);
    }

    internal static (List<IndexSegment>, bool) Chunks(string text, CancellationToken token)
    {
        text = HorizontalSpaceRegex().Replace(text, " ").Trim();
        text = BlankLinesRegex().Replace(text, "\n\n");
        var result = new List<IndexSegment>();
        var start = 0;
        while (start < text.Length && result.Count < MaxSegments)
        {
            token.ThrowIfCancellationRequested();
            var end = FitEnd(text, start, ChunkTokens);
            if (end < text.Length) end = BestBoundary(text, start, end);
            var body = text[start..end].Trim();
            if (body.Length > 0) result.Add(new("chunk", "text", result.Count + 1, null, body));
            if (end == text.Length) return (result, false);
            start = NextStart(text, start, end);
        }
        return (result, start < text.Length);
    }

    internal static string HtmlText(string html)
    {
        html = HtmlScriptRegex().Replace(html, " ");
        html = HtmlStyleRegex().Replace(html, " ");
        html = HtmlCommentRegex().Replace(html, " ");
        html = HtmlHeadRegex().Replace(html, " ");
        html = HtmlBlockBreakRegex().Replace(html, "\n");
        return WebUtility.HtmlDecode(HtmlTagRegex().Replace(html, " "));
    }
    internal static string Prefix(string text, int length) => FilePolicy.Prefix(text, length);
    internal static string Title(string path) => FilePolicy.Title(path);

    /// <summary>
    /// Seekable pass-through stream wrapper that incrementally hashes contiguous prefixes [0..hashedUpTo]
    /// during extraction so callers avoid a second file open and full-stream rewind for SHA-256 snapshotting.
    /// </summary>
    internal sealed class HashingReadStream(Stream inner) : Stream
    {
        private readonly IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long hashedUpTo;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private void TrackBytes(long readStart, ReadOnlySpan<byte> slice)
        {
            if (slice.Length == 0) return;
            long readEnd = readStart + slice.Length;
            if (readStart <= hashedUpTo && readEnd > hashedUpTo)
            {
                int deltaOffset = (int)(hashedUpTo - readStart);
                int deltaCount = (int)(readEnd - hashedUpTo);
                hasher.AppendData(slice.Slice(deltaOffset, deltaCount));
                hashedUpTo = readEnd;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            long start = inner.Position;
            int n = inner.Read(buffer);
            if (n > 0) TrackBytes(start, buffer[..n]);
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            long start = inner.Position;
            int n = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (n > 0) TrackBytes(start, buffer.Span[..n]);
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        internal async Task<string> CompleteHashAsync(CancellationToken cancellationToken)
        {
            long length = inner.Length;
            if (hashedUpTo < length)
            {
                inner.Position = hashedUpTo;
                var buf = ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    while (true)
                    {
                        int n = await inner.ReadAsync(buf, cancellationToken).ConfigureAwait(false);
                        if (n == 0) break;
                        hasher.AppendData(buf.AsSpan(0, n));
                        hashedUpTo += n;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }
            }
            return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) hasher.Dispose();
            base.Dispose(disposing);
        }
    }
}
