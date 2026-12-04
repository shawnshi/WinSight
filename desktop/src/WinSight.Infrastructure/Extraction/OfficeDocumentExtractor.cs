using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using WinSight.Core;
using WinSight.Infrastructure.Search;
using W = DocumentFormat.OpenXml.Wordprocessing;
using P = DocumentFormat.OpenXml.Presentation;
using S = DocumentFormat.OpenXml.Spreadsheet;
using A = DocumentFormat.OpenXml.Drawing;

namespace WinSight.Infrastructure.Extraction;

internal static class OfficeDocumentExtractor
{
    internal const string Revision = "office-source-units-v2";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);
    internal static string Identity(DocumentExtractionOptions options) => $"{Revision};comments={options.IncludeWordComments};headers={options.IncludeWordHeadersFooters}";

    internal static ExtractionResult Read(Stream stream, string extension, string title,
        DocumentExtractionOptions options, CancellationToken token)
    {
        Stream packageStream = stream;
        MemoryStream? buffered = null;
        if (stream.CanSeek && stream.Length is > 0 and <= 16L << 20)
        {
            buffered = new MemoryStream(checked((int)stream.Length));
            stream.CopyTo(buffered);
            buffered.Position = 0;
            packageStream = buffered;
        }
        try
        {
            GuardPackage(packageStream, token);
            var output = new Collector(token);
            int? sourceUnits = null;
            var settings = new OpenSettings { MaxCharactersInPart = 64L << 20 };
            try
            {
                switch (extension)
                {
                    case "docx":
                        using (var doc = WordprocessingDocument.Open(packageStream, false, settings)) ReadWord(doc, options, output);
                        break;
                    case "pptx":
                        using (var doc = PresentationDocument.Open(packageStream, false, settings)) sourceUnits = ReadSlides(doc, output);
                        break;
                    case "xlsx":
                        using (var doc = SpreadsheetDocument.Open(packageStream, false, settings)) ReadSheets(doc, output);
                        break;
                    default: throw new ArgumentException("Unsupported Office package.", nameof(extension));
                }
            }
            catch (Exception error) when (error is OpenXmlPackageException or InvalidOperationException or FormatException)
            {
                output.Reset();
                packageStream.Position = 0;
                if (!ReadZipFallback(packageStream, extension, options, output, out sourceUnits, token))
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            }
            if (output.Secret) return new([], "skipped", "Content holds a private key or NUL characters.");
            return new(output.Segments, output.Partial ? "partial" : output.Segments.Count == 0 ? "skipped" : "done",
                output.Partial ? string.Join(" ", output.Problems.Order()) : output.Segments.Count == 0 ? "No searchable Office text." : null,
                JsonSerializer.Serialize(new { title, sourceRevision = Identity(options), segments = output.Segments.Count, sourceUnits, nativeVisualEligible = extension == "pptx",
                    visualCoverage = extension == "pptx" ? "not-rendered; text/tables/notes only" : "not-applicable" }));
        }
        finally
        {
            buffered?.Dispose();
        }
    }

    private static void GuardPackage(Stream stream, CancellationToken token)
    {
        const long MaxPackageBytes = 128L << 20;
        const long MaxXmlPartBytes = 64L << 20;
        const long MaxMediaExpandedBytes = 256L << 20;
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
        {
            if (zip.Entries.Count > 10000) throw new InvalidDataException("Office package exceeds 10000 entries.");
            long declaredExpanded = 0, declaredMedia = 0, nodes = 0;
            var names = new HashSet<string>(StringComparer.Ordinal);
            var controlEntries = new List<ZipArchiveEntry>();
            var otherEntries = new List<ZipArchiveEntry>();

            static bool IsMediaEntry(string fullName) =>
                fullName.StartsWith("word/media/", StringComparison.OrdinalIgnoreCase)
                || fullName.StartsWith("xl/media/", StringComparison.OrdinalIgnoreCase)
                || fullName.StartsWith("ppt/media/", StringComparison.OrdinalIgnoreCase);

            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Length < 0) throw new InvalidDataException("Office package has negative entry length.");
                if (IsMediaEntry(entry.FullName))
                {
                    declaredMedia = checked(declaredMedia + entry.Length);
                    if (declaredMedia > MaxMediaExpandedBytes)
                        throw new InvalidDataException("Office package media exceeds 256 MiB expanded.");
                }
                else
                {
                    declaredExpanded = checked(declaredExpanded + entry.Length);
                }
                if (declaredExpanded > MaxPackageBytes || !names.Add(entry.FullName) || entry.FullName.Length > 1024
                    || entry.FullName.Split('/').Contains("..") || entry.FullName.Contains('\\') || entry.FullName.StartsWith('/'))
                    throw new InvalidDataException("Office package has ambiguous entries or exceeds 128 MiB expanded.");
                if (entry.FullName.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Macro-bearing packages are not supported.");

                if (entry.FullName.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase)
                    || entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
                {
                    controlEntries.Add(entry);
                }
                else
                {
                    otherEntries.Add(entry);
                }
            }

            long[] packageBudget = [MaxPackageBytes];
            var xmlTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var xmlExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".xml", ".rels" };

            static string ResolvePartTarget(string relsFullName, string target)
            {
                var relNorm = relsFullName.Replace('\\', '/');
                // _rels/.rels sits at package root; xl/_rels/workbook.xml.rels owns xl/
                int relsIdx = relNorm.LastIndexOf("/_rels/", StringComparison.OrdinalIgnoreCase);
                string baseDir = relsIdx >= 0 ? relNorm[..(relsIdx + 1)] : string.Empty;
                if (target.StartsWith('/')) return target.TrimStart('/');
                var combined = (baseDir + target).Split('/', StringSplitOptions.RemoveEmptyEntries);
                var stack = new Stack<string>();
                foreach (var seg in combined)
                {
                    if (seg == ".") continue;
                    if (seg == "..")
                    {
                        if (stack.Count == 0) throw new InvalidDataException("Office relationship target escapes package root.");
                        stack.Pop();
                        continue;
                    }
                    stack.Push(seg);
                }
                return string.Join('/', stack.Reverse());
            }

            static bool IsXmlContentType(string? contentType)
            {
                if (string.IsNullOrWhiteSpace(contentType)) return false;
                int semi = contentType.IndexOf(';');
                ReadOnlySpan<char> mediaType = (semi >= 0 ? contentType.AsSpan(0, semi) : contentType.AsSpan()).Trim();
                // Embedded SVG media (image/svg+xml) frequently carries W3C DOCTYPE headers and is never parsed as Office text.
                if (mediaType.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase)) return false;
                // Binary OOXML MIME types such as application/vnd.openxmlformats-officedocument.oleObject contain "xml"
                // inside "openxmlformats"; only true XML media types (+xml, /xml, or VML drawing XML) may enter XmlReader.
                return mediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase)
                    || mediaType.Equals("text/xml", StringComparison.OrdinalIgnoreCase)
                    || mediaType.EndsWith("+xml", StringComparison.OrdinalIgnoreCase)
                    || mediaType.EndsWith("/vmlDrawing", StringComparison.OrdinalIgnoreCase);
            }

            static bool IsKnownBinaryRelationshipType(string? relType) =>
                !string.IsNullOrEmpty(relType)
                && (relType.EndsWith("/image", StringComparison.OrdinalIgnoreCase)
                    || relType.EndsWith("/audio", StringComparison.OrdinalIgnoreCase)
                    || relType.EndsWith("/video", StringComparison.OrdinalIgnoreCase)
                    || relType.EndsWith("/thumbnail", StringComparison.OrdinalIgnoreCase)
                    || relType.EndsWith("/hdphoto", StringComparison.OrdinalIgnoreCase)
                    || relType.EndsWith("/oleObject", StringComparison.OrdinalIgnoreCase)
                    || relType.EndsWith("/package", StringComparison.OrdinalIgnoreCase)
                    || relType.EndsWith("/printerSettings", StringComparison.OrdinalIgnoreCase)
                    || relType.EndsWith("/control", StringComparison.OrdinalIgnoreCase)
                    || relType.EndsWith("/font", StringComparison.OrdinalIgnoreCase)
                    || relType.EndsWith("/customProperty", StringComparison.OrdinalIgnoreCase)
                    || relType.EndsWith("/media", StringComparison.OrdinalIgnoreCase));

            var xmlOverrideTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nonXmlOverrideTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nonXmlDefaultExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void ParseXmlEntry(ZipArchiveEntry entry, bool collectTargets)
            {
                if (entry.Length > MaxXmlPartBytes) throw new InvalidDataException("Office XML part exceeds 64 MiB.");
                using var bounded = new BoundedReadStream(entry.Open(), MaxXmlPartBytes, packageBudget);
                using var scrubbed = new XmlControlScrubStream(bounded);
                using var reader = XmlReader.Create(scrubbed, new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxXmlPartBytes, CheckCharacters = false });
                bool isContentTypes = collectTargets && entry.FullName.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase);
                bool isRels = collectTargets && entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase);
                while (reader.Read())
                {
                    if (++nodes > 5_000_000 || reader.Depth > 128) throw new InvalidDataException("Office XML node/depth limit exceeded.");
                    if (nodes % 1024 == 0) token.ThrowIfCancellationRequested();
                    if (reader.NodeType != XmlNodeType.Element) continue;
                    if (isContentTypes)
                    {
                        var contentType = reader.GetAttribute("ContentType");
                        if (reader.LocalName == "Override" && reader.GetAttribute("PartName") is { Length: > 0 } partName)
                        {
                            var normalized = partName.TrimStart('/');
                            if (IsXmlContentType(contentType))
                            {
                                xmlOverrideTargets.Add(normalized);
                                xmlTargets.Add(normalized);
                            }
                            else if (!string.IsNullOrEmpty(contentType))
                            {
                                nonXmlOverrideTargets.Add(normalized);
                            }
                        }
                        else if (reader.LocalName == "Default"
                            && reader.GetAttribute("Extension") is { Length: > 0 } extName)
                        {
                            var normalizedExt = "." + extName.TrimStart('.');
                            if (IsXmlContentType(contentType)) xmlExtensions.Add(normalizedExt);
                            else if (!string.IsNullOrEmpty(contentType)) nonXmlDefaultExtensions.Add(normalizedExt);
                        }
                    }
                    else if (isRels && reader.LocalName == "Relationship")
                    {
                        var targetMode = reader.GetAttribute("TargetMode");
                        if (!string.Equals(targetMode, "External", StringComparison.OrdinalIgnoreCase)
                            && reader.GetAttribute("Target") is { Length: > 0 } target
                            && !IsKnownBinaryRelationshipType(reader.GetAttribute("Type")))
                        {
                            var resolved = ResolvePartTarget(entry.FullName, target);
                            var relType = reader.GetAttribute("Type") ?? string.Empty;
                            bool isCoreXmlRel = relType.EndsWith("/officeDocument", StringComparison.OrdinalIgnoreCase)
                                || relType.EndsWith("/worksheet", StringComparison.OrdinalIgnoreCase)
                                || relType.EndsWith("/slide", StringComparison.OrdinalIgnoreCase)
                                || relType.EndsWith("/sharedStrings", StringComparison.OrdinalIgnoreCase)
                                || relType.EndsWith("/styles", StringComparison.OrdinalIgnoreCase)
                                || relType.EndsWith("/comments", StringComparison.OrdinalIgnoreCase)
                                || relType.EndsWith("/header", StringComparison.OrdinalIgnoreCase)
                                || relType.EndsWith("/footer", StringComparison.OrdinalIgnoreCase)
                                || relType.EndsWith("/notesSlide", StringComparison.OrdinalIgnoreCase);
                            bool isDeclaredBinary = nonXmlOverrideTargets.Contains(resolved)
                                || (!xmlOverrideTargets.Contains(resolved) && nonXmlDefaultExtensions.Contains(Path.GetExtension(resolved)));
                            if (isCoreXmlRel || !isDeclaredBinary)
                                xmlTargets.Add(resolved);
                        }
                    }
                }
            }

            // Process [Content_Types].xml first so Override ContentTypes inform .rels target classification.
            foreach (var entry in controlEntries.OrderByDescending(e => e.FullName.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase)))
            {
                token.ThrowIfCancellationRequested();
                ParseXmlEntry(entry, collectTargets: true);
            }

            var drainBuffer = ArrayPool<byte>.Shared.Rent(16384);
            try
            {
                foreach (var entry in otherEntries)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.FullName.EndsWith('/')) continue; // ZIP directory entry
                    if (IsMediaEntry(entry.FullName))
                    {
                        // Embedded media (images, SVG diagrams, audio/video) is never parsed as Office XML; enforce ratio guard only.
                        if (entry.CompressedLength > 0 && entry.Length > 0 && entry.CompressedLength >= (entry.Length + 19L) / 20L)
                            continue;
                        long[] mediaBudget = [MaxMediaExpandedBytes];
                        using var boundedMedia = new BoundedReadStream(entry.Open(), MaxMediaExpandedBytes, mediaBudget);
                        while (boundedMedia.Read(drainBuffer, 0, drainBuffer.Length) > 0)
                            token.ThrowIfCancellationRequested();
                        continue;
                    }
                    var ext = Path.GetExtension(entry.FullName);
                    bool isXmlPart = xmlExtensions.Contains(ext) || xmlTargets.Contains(entry.FullName);
                    if (isXmlPart)
                    {
                        ParseXmlEntry(entry, collectTargets: false);
                    }
                    else
                    {
                        using var bounded = new BoundedReadStream(entry.Open(), MaxPackageBytes, packageBudget);
                        while (bounded.Read(drainBuffer, 0, drainBuffer.Length) > 0)
                        {
                            token.ThrowIfCancellationRequested();
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(drainBuffer);
            }
        }
        stream.Position = 0;
    }

    private static readonly Regex InvalidXmlControlOrCharRef = new(
        @"[\x01-\x08\x0B\x0C\x0E-\x1F]|&#(?:x0*(?:[1-8BbCcEeFf]|1[0-9A-Fa-f])|0*(?:[1-8]|1[124-9]|2[0-9]|3[01]));",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(2));

    private sealed class XmlControlScrubStream(Stream inner) : Stream
    {
        private int headerState; // 0 = undecided, 1 = verified XML start ('<' after optional BOM/ws), -1 = non-XML
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = inner.Read(buffer, offset, count);
            if (n <= 0 || headerState < 0) return n;
            int i = offset;
            int end = offset + n;
            if (headerState == 0)
            {
                // Allow optional UTF-8 BOM (EF BB BF) and XML whitespace before root '<'.
                if (end - i >= 3 && buffer[i] == 0xEF && buffer[i + 1] == 0xBB && buffer[i + 2] == 0xBF) i += 3;
                while (i < end && buffer[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') i++;
                if (i < end)
                {
                    headerState = buffer[i] == (byte)'<' ? 1 : -1;
                    if (headerState < 0) return n;
                }
            }
            if (headerState == 1)
            {
                for (; i < end; i++)
                {
                    byte b = buffer[i];
                    // Scrub non-NUL C0 control bytes (e.g. 0x0B/0x0C emitted by legacy Office converters); keep 0x00 invalid.
                    if (b is (>= 0x01 and <= 0x08) or 0x0B or 0x0C or (>= 0x0E and <= 0x1F))
                        buffer[i] = (byte)' ';
                }
            }
            return n;
        }
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    private static string SanitizeXml(string rawXml)
    {
        if (rawXml.Contains('\0')) throw new XmlException("XML contains NUL characters.");
        string sanitized = InvalidXmlControlOrCharRef.Replace(rawXml, " ").TrimStart();
        if (sanitized.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase))
        {
            int piEnd = sanitized.IndexOf("?>", StringComparison.Ordinal);
            if (piEnd >= 0) sanitized = sanitized[(piEnd + 2)..].TrimStart();
        }
        return sanitized;
    }

    private static string ReadSanitizedZipXml(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return SanitizeXml(reader.ReadToEnd());
    }

    private static TRoot? LoadRootLenient<TRoot>(OpenXmlPart part, Func<TRoot?> directAccessor, Func<string, TRoot> fromOuterXml)
        where TRoot : OpenXmlPartRootElement
    {
        try
        {
            return directAccessor();
        }
        catch (XmlException)
        {
            using var rawStream = part.GetStream(FileMode.Open, FileAccess.Read);
            using var reader = new StreamReader(rawStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return fromOuterXml(SanitizeXml(reader.ReadToEnd()));
        }
    }

    private static bool ReadZipFallback(Stream stream, string extension, DocumentExtractionOptions options,
        Collector output, out int? sourceUnits, CancellationToken token)
    {
        sourceUnits = null;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.EndsWith('/'))
                entries.TryAdd(entry.FullName, entry);
        }

        switch (extension)
        {
            case "docx":
            {
                if (!entries.TryGetValue("word/document.xml", out var docEntry))
                    return false;
                W.Document docRoot;
                try { docRoot = new W.Document(ReadSanitizedZipXml(docEntry)); }
                catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException) { return false; }
                var body = docRoot.Body;
                if (body is null) return false;
                WordPart(body, "body", output);
                if (options.IncludeWordHeadersFooters)
                {
                    foreach (var entry in entries.Values
                        .Where(e => e.FullName.StartsWith("word/", StringComparison.OrdinalIgnoreCase)
                            && (Path.GetFileName(e.FullName).StartsWith("header", StringComparison.OrdinalIgnoreCase)
                                || Path.GetFileName(e.FullName).StartsWith("footer", StringComparison.OrdinalIgnoreCase))
                            && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
                    {
                        output.Check();
                        try
                        {
                            var fileName = Path.GetFileName(entry.FullName);
                            if (fileName.StartsWith("header", StringComparison.OrdinalIgnoreCase))
                                WordPart(new W.Header(ReadSanitizedZipXml(entry)), "/" + entry.FullName, output);
                            else
                                WordPart(new W.Footer(ReadSanitizedZipXml(entry)), "/" + entry.FullName, output);
                        }
                        catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException)
                        {
                            output.Omit("DOCX contained an unreadable header, footer, or comment part; body text indexed.");
                        }
                    }
                }
                if (options.IncludeWordComments && entries.TryGetValue("word/comments.xml", out var commentsEntry))
                {
                    try
                    {
                        var comments = new W.Comments(ReadSanitizedZipXml(commentsEntry));
                        foreach (var comment in comments.Elements<W.Comment>())
                            WordPart(comment, "comment:" + (comment.Id?.Value ?? "0"), output);
                    }
                    catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException)
                    {
                        output.Omit("DOCX contained an unreadable header, footer, or comment part; body text indexed.");
                    }
                }
                output.Omit("Office package had missing or invalid optional parts; extracted directly from archive.");
                return true;
            }
            case "pptx":
            {
                static int SlideSortKey(string fullName)
                {
                    var match = Regex.Match(Path.GetFileName(fullName), @"^slide(\d+)\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);
                    return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int num) ? num : int.MaxValue;
                }
                var slideEntries = entries.Values
                    .Where(e => e.FullName.StartsWith("ppt/slides/", StringComparison.OrdinalIgnoreCase)
                        && !e.FullName.StartsWith("ppt/slides/_rels/", StringComparison.OrdinalIgnoreCase)
                        && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(e => SlideSortKey(e.FullName))
                    .ThenBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (slideEntries.Count == 0) return false;
                int parsedSlides = 0;
                for (int i = 0; i < slideEntries.Count; i++)
                {
                    output.Check();
                    if (output.Full) break;
                    int number = i + 1;
                    var slideEntry = slideEntries[i];
                    try
                    {
                        var slideRoot = new P.Slide(ReadSanitizedZipXml(slideEntry));
                        ReadSlideRoot(slideRoot, number, output);
                        parsedSlides++;
                    }
                    catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException)
                    {
                        output.Omit("PPTX referenced a missing or corrupt slide part; remaining slides indexed.");
                        continue;
                    }
                    var notesPath = $"ppt/notesSlides/notesSlide{number}.xml";
                    if (entries.TryGetValue(notesPath, out var notesEntry))
                    {
                        try { ReadNotesRoot(new P.NotesSlide(ReadSanitizedZipXml(notesEntry)), number, output); }
                        catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException)
                        {
                            output.Omit("PPTX contained an unreadable notes slide part; slide body indexed.");
                        }
                    }
                }
                if (parsedSlides == 0) return false;
                sourceUnits = slideEntries.Count;
                output.Omit("Office package had missing or invalid optional parts; extracted directly from archive.");
                return true;
            }
            case "xlsx":
            {
                string[] strings = [];
                if (entries.TryGetValue("xl/sharedStrings.xml", out var sstEntry))
                {
                    try
                    {
                        var sst = new S.SharedStringTable(ReadSanitizedZipXml(sstEntry));
                        strings = sst.Elements<S.SharedStringItem>().Select(s => s.InnerText).ToArray();
                        if (strings.Length > 200000) throw new InvalidDataException("XLSX shared string count exceeds limit.");
                    }
                    catch (InvalidDataException) { throw; }
                    catch (Exception ex) when (ex is XmlException or InvalidOperationException)
                    {
                        output.Omit("XLSX shared string table was unreadable; cell text may be incomplete.");
                    }
                }
                S.Stylesheet? stylesheet = null;
                if (entries.TryGetValue("xl/styles.xml", out var stylesEntry))
                {
                    try { stylesheet = new S.Stylesheet(ReadSanitizedZipXml(stylesEntry)); }
                    catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException) { }
                }

                bool date1904 = false;
                var sheetTargets = new List<(string Name, ZipArchiveEntry? Entry)>();
                if (entries.TryGetValue("xl/workbook.xml", out var wbEntry))
                {
                    try
                    {
                        var workbook = new S.Workbook(ReadSanitizedZipXml(wbEntry));
                        date1904 = workbook.WorkbookProperties?.Date1904?.Value == true;
                        var relTargets = new Dictionary<string, string>(StringComparer.Ordinal);
                        if (entries.TryGetValue("xl/_rels/workbook.xml.rels", out var wbRelsEntry))
                        {
                            using var relStream = wbRelsEntry.Open();
                            using var xr = XmlReader.Create(relStream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                            while (xr.Read())
                            {
                                if (xr.NodeType == XmlNodeType.Element && xr.LocalName == "Relationship"
                                    && xr.GetAttribute("Id") is { Length: > 0 } rid
                                    && xr.GetAttribute("Target") is { Length: > 0 } target)
                                {
                                    var resolved = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target.TrimStart('/');
                                    relTargets[rid] = resolved;
                                }
                            }
                        }
                        foreach (var sheet in workbook.Sheets?.Elements<S.Sheet>() ?? [])
                        {
                            if (sheet.State?.Value == S.SheetStateValues.Hidden || sheet.State?.Value == S.SheetStateValues.VeryHidden)
                            { output.Omit("Hidden worksheets were not indexed."); continue; }
                            var sheetName = sheet.Name?.Value ?? "Sheet";
                            if (sheet.Id?.Value is { } rid && relTargets.TryGetValue(rid, out var targetPath) && entries.TryGetValue(targetPath, out var sheetEntry))
                                sheetTargets.Add((sheetName, sheetEntry));
                            else
                                sheetTargets.Add((sheetName, null));
                        }
                    }
                    catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException)
                    {
                        sheetTargets.Clear();
                    }
                }
                if (sheetTargets.Count == 0)
                {
                    static int SheetSortKey(string fullName)
                    {
                        var match = Regex.Match(Path.GetFileName(fullName), @"^sheet(\d+)\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);
                        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int num) ? num : int.MaxValue;
                    }
                    foreach (var entry in entries.Values
                        .Where(e => e.FullName.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase)
                            && !e.FullName.StartsWith("xl/worksheets/_rels/", StringComparison.OrdinalIgnoreCase)
                            && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(e => SheetSortKey(e.FullName))
                        .ThenBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
                    {
                        sheetTargets.Add((Path.GetFileNameWithoutExtension(entry.FullName), entry));
                    }
                }
                if (sheetTargets.Count == 0) return false;
                int parsedSheets = 0;
                foreach (var (sheetName, sheetEntry) in sheetTargets)
                {
                    output.Check();
                    if (output.Full) break;
                    if (sheetEntry is null)
                    {
                        output.Omit("XLSX referenced a missing or corrupt worksheet part; remaining sheets indexed.");
                        continue;
                    }
                    try
                    {
                        var sheetRoot = new S.Worksheet(ReadSanitizedZipXml(sheetEntry));
                        ReadWorksheetRoot(sheetRoot, sheetName, stylesheet, strings, date1904, output);
                        parsedSheets++;
                    }
                    catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException)
                    {
                        output.Omit("XLSX referenced a missing or corrupt worksheet part; remaining sheets indexed.");
                    }
                }
                if (parsedSheets == 0) return false;
                output.Omit("Office package had missing or invalid optional parts; extracted directly from archive.");
                return true;
            }
            default:
                return false;
        }
    }

    private static void ReadWord(WordprocessingDocument document, DocumentExtractionOptions options, Collector output)
    {
        var main = document.MainDocumentPart ?? throw new InvalidDataException("DOCX has no main document part.");
        var docRoot = LoadRootLenient(main, () => main.Document, xml => new W.Document(xml));
        var body = docRoot?.Body ?? throw new InvalidDataException("DOCX has no body.");
        WordPart(body, "body", output);
        if (options.IncludeWordHeadersFooters)
        {
            try
            {
                foreach (var part in main.HeaderParts.OrderBy(p => p.Uri.ToString(), StringComparer.Ordinal))
                {
                    try
                    {
                        var header = LoadRootLenient(part, () => part.Header, xml => new W.Header(xml));
                        if (header is not null) WordPart(header, part.Uri.ToString(), output);
                        else output.Omit("DOCX contained an unreadable header, footer, or comment part; body text indexed.");
                    }
                    catch (Exception error) when (error is OpenXmlPackageException or InvalidOperationException or XmlException or InvalidDataException)
                    {
                        output.Omit("DOCX contained an unreadable header, footer, or comment part; body text indexed.");
                    }
                }
                foreach (var part in main.FooterParts.OrderBy(p => p.Uri.ToString(), StringComparer.Ordinal))
                {
                    try
                    {
                        var footer = LoadRootLenient(part, () => part.Footer, xml => new W.Footer(xml));
                        if (footer is not null) WordPart(footer, part.Uri.ToString(), output);
                        else output.Omit("DOCX contained an unreadable header, footer, or comment part; body text indexed.");
                    }
                    catch (Exception error) when (error is OpenXmlPackageException or InvalidOperationException or XmlException or InvalidDataException)
                    {
                        output.Omit("DOCX contained an unreadable header, footer, or comment part; body text indexed.");
                    }
                }
            }
            catch (Exception error) when (error is OpenXmlPackageException or InvalidOperationException or XmlException or InvalidDataException)
            {
                output.Omit("DOCX contained an unreadable header, footer, or comment part; body text indexed.");
            }
        }
        if (options.IncludeWordComments)
        {
            try
            {
                if (main.WordprocessingCommentsPart is { } commentsPart
                    && LoadRootLenient(commentsPart, () => commentsPart.Comments, xml => new W.Comments(xml)) is { } comments)
                {
                    foreach (var comment in comments.Elements<W.Comment>())
                        WordPart(comment, "comment:" + (comment.Id?.Value ?? throw new InvalidDataException("DOCX comment has no id.")), output);
                }
            }
            catch (Exception error) when (error is OpenXmlPackageException or InvalidOperationException or XmlException or InvalidDataException)
            {
                output.Omit("DOCX contained an unreadable header, footer, or comment part; body text indexed.");
            }
        }
    }

    private static void WordPart(OpenXmlElement root, string part, Collector output)
    {
        const int CoalesceThresholdParagraphs = 16;
        const int CoalescedChunkChars = 1200;
        int number = 0;
        var emittedRows = new HashSet<W.TableRow>();
        var tableHeaders = new Dictionary<W.Table, string[]>();
        var items = new List<(int Number, bool IsTableRow, string Text, IReadOnlyList<SearchField>? Fields)>();
        foreach (var paragraph in root.Descendants<W.Paragraph>())
        {
            output.Check();
            number++;
            if (paragraph.Ancestors().Any(a => a.LocalName is "del" or "moveFrom")) continue;
            var row = paragraph.Ancestors<W.TableRow>().FirstOrDefault();
            string text;
            IReadOnlyList<SearchField>? fields = null;
            bool isTableRow = row is not null;
            if (row is not null)
            {
                if (!emittedRows.Add(row)) continue;
                var table = row.Ancestors<W.Table>().First();
                if (!tableHeaders.TryGetValue(table, out var headers))
                {
                    headers = table.Elements<W.TableRow>().FirstOrDefault()?.Elements<W.TableCell>().Select(WordText).ToArray() ?? [];
                    tableHeaders[table] = headers;
                }
                var values = row.Elements<W.TableCell>().Select(WordText).ToArray();
                (text, fields) = RowContext(headers, values);
            }
            else text = WordText(paragraph);
            if (string.IsNullOrWhiteSpace(text)) continue;
            items.Add((number, isTableRow, text, fields));
        }

        if (items.Count <= CoalesceThresholdParagraphs)
        {
            foreach (var item in items)
            {
                if (output.Full) break;
                output.Add(item.Text, new(new("paragraph", Paragraph: item.Number, Part: part), "body", item.Fields), "chunk", item.Number);
            }
            return;
        }

        int firstNumber = 0;
        var buffer = new StringBuilder();
        void Flush()
        {
            if (buffer.Length == 0 || output.Full) return;
            output.Add(buffer.ToString(), new(new("paragraph", Paragraph: firstNumber, Part: part), "body", null), "chunk", firstNumber);
            buffer.Clear();
            firstNumber = 0;
        }

        foreach (var item in items)
        {
            if (output.Full) break;
            if (item.IsTableRow)
            {
                Flush();
                if (output.Full) break;
                output.Add(item.Text, new(new("paragraph", Paragraph: item.Number, Part: part), "body", item.Fields), "chunk", item.Number);
                continue;
            }
            if (buffer.Length > 0 && buffer.Length + 1 + item.Text.Length > CoalescedChunkChars)
                Flush();
            if (output.Full) break;
            if (firstNumber == 0) firstNumber = item.Number;
            else buffer.Append('\n');
            buffer.Append(item.Text);
        }
        Flush();
    }

    private static string WordText(OpenXmlElement node) => node is W.Paragraph
        ? string.Concat(node.Descendants().Where(t => t is W.Text || t.LocalName is "tab" or "br" or "cr")
            .Where(t => !t.Ancestors().Any(a => a.LocalName is "del" or "moveFrom"))
            .Select(t => t is W.Text text ? text.Text : t.LocalName == "tab" ? "\t" : "\n")).Trim()
        : string.Join("\n", node.Descendants<W.Paragraph>().Select(WordText));

    private static int ReadSlides(PresentationDocument document, Collector output)
    {
        var presentation = document.PresentationPart ?? throw new InvalidDataException("PPTX has no presentation part.");
        var slides = presentation.Presentation?.SlideIdList ?? throw new InvalidDataException("PPTX has no slide list.");
        int number = 0;
        foreach (var slideId in slides.Elements<P.SlideId>())
        {
            output.Check();
            if (output.Full) break;
            number++;
            if (slideId.RelationshipId?.Value is not { } id)
            {
                output.Omit("PPTX referenced a missing or corrupt slide part; remaining slides indexed.");
                continue;
            }
            SlidePart slide;
            P.Slide? slideRoot;
            try
            {
                if (presentation.GetPartById(id) is not SlidePart resolvedSlide)
                {
                    output.Omit("PPTX referenced a missing or corrupt slide part; remaining slides indexed.");
                    continue;
                }
                slide = resolvedSlide;
                slideRoot = LoadRootLenient(slide, () => slide.Slide, xml => new P.Slide(xml));
                if (slideRoot is null)
                {
                    output.Omit("PPTX referenced a missing or corrupt slide part; remaining slides indexed.");
                    continue;
                }
            }
            catch (Exception error) when (error is ArgumentOutOfRangeException or InvalidOperationException or OpenXmlPackageException or XmlException or InvalidDataException)
            {
                output.Omit("PPTX referenced a missing or corrupt slide part; remaining slides indexed.");
                continue;
            }
            ReadSlideRoot(slideRoot, number, output);
            try
            {
                if (slide.NotesSlidePart is { } notesPart && LoadRootLenient(notesPart, () => notesPart.NotesSlide, xml => new P.NotesSlide(xml)) is { } notes)
                    ReadNotesRoot(notes, number, output);
            }
            catch (Exception error) when (error is ArgumentOutOfRangeException or InvalidOperationException or OpenXmlPackageException or XmlException or InvalidDataException)
            {
                output.Omit("PPTX contained an unreadable notes slide part; slide body indexed.");
            }
        }
        return slides.Elements<P.SlideId>().Count();
    }

    private static void ReadSlideRoot(P.Slide slideRoot, int number, Collector output)
    {
        var location = new SourceLocation("slide", Page: number);
        var bodyBuffer = new StringBuilder();
        void FlushSlideBody(SourceLocation loc, int slideNum)
        {
            if (bodyBuffer.Length > 0)
            {
                output.Add(bodyBuffer.ToString(), new(loc), "page", slideNum);
                bodyBuffer.Clear();
            }
        }
        void AppendSlideBody(string chunk, SourceLocation loc, int slideNum)
        {
            if (bodyBuffer.Length > 0 && bodyBuffer.Length + 1 + chunk.Length > 1200)
                FlushSlideBody(loc, slideNum);
            if (bodyBuffer.Length > 0) bodyBuffer.Append('\n');
            bodyBuffer.Append(chunk);
        }
        foreach (var shape in slideRoot.Descendants<P.Shape>())
        {
            var text = DrawingText(shape);
            if (string.IsNullOrWhiteSpace(text)) continue;
            var title = shape.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.GetFirstChild<P.PlaceholderShape>()?.Type?.Value;
            if (title == P.PlaceholderValues.Title || title == P.PlaceholderValues.CenteredTitle) text = "Title: " + text;
            AppendSlideBody(text, location, number);
        }
        FlushSlideBody(location, number);
        foreach (var table in slideRoot.Descendants<A.Table>())
        {
            var headers = table.Elements<A.TableRow>().FirstOrDefault()?.Elements<A.TableCell>().Select(DrawingText).ToArray() ?? [];
            foreach (var row in table.Elements<A.TableRow>())
            {
                var (text, fields) = RowContext(headers, row.Elements<A.TableCell>().Select(DrawingText).ToArray());
                if (string.IsNullOrWhiteSpace(text)) continue;
                if (fields.Count > 0)
                {
                    FlushSlideBody(location, number);
                    output.Add(text, new(location, "body", fields), "page", number);
                }
                else
                {
                    AppendSlideBody(text, location, number);
                }
            }
        }
        FlushSlideBody(location, number);
    }

    private static void ReadNotesRoot(P.NotesSlide notes, int number, Collector output)
    {
        var location = new SourceLocation("slide", Page: number);
        var notesBuffer = new StringBuilder();
        void FlushSlideNotes(SourceLocation loc, int slideNum)
        {
            if (notesBuffer.Length > 0)
            {
                output.Add(notesBuffer.ToString(), new(loc, "notes"), "page", slideNum);
                notesBuffer.Clear();
            }
        }
        foreach (var shape in notes.Descendants<P.Shape>())
        {
            var placeholder = shape.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.GetFirstChild<P.PlaceholderShape>()?.Type?.Value;
            if (placeholder == P.PlaceholderValues.SlideNumber || placeholder == P.PlaceholderValues.Header || placeholder == P.PlaceholderValues.Footer || placeholder == P.PlaceholderValues.DateAndTime || placeholder == P.PlaceholderValues.SlideImage) continue;
            var noteText = DrawingText(shape);
            if (string.IsNullOrWhiteSpace(noteText)) continue;
            if (notesBuffer.Length > 0 && notesBuffer.Length + 1 + noteText.Length > 1200)
                FlushSlideNotes(location, number);
            if (notesBuffer.Length > 0) notesBuffer.Append('\n');
            notesBuffer.Append(noteText);
        }
        FlushSlideNotes(location, number);
    }

    private static string DrawingText(OpenXmlElement node) => string.Join("\n", node.Descendants<A.Paragraph>()
        .Select(p => string.Concat(p.Descendants<A.Text>().Select(t => t.Text)))).Trim();

    private static void ReadSheets(SpreadsheetDocument document, Collector output)
    {
        var book = document.WorkbookPart ?? throw new InvalidDataException("XLSX has no workbook part.");
        var sstRoot = book.SharedStringTablePart is { } sstPart
            ? LoadRootLenient(sstPart, () => sstPart.SharedStringTable, xml => new S.SharedStringTable(xml))
            : null;
        var strings = sstRoot?.Elements<S.SharedStringItem>().Select(s => s.InnerText).ToArray() ?? [];
        if (strings.Length > 200000) throw new InvalidDataException("XLSX shared string count exceeds limit.");
        var workbook = book.Workbook ?? throw new InvalidDataException("XLSX has no workbook XML.");
        var stylesheet = book.WorkbookStylesPart?.Stylesheet;
        bool date1904 = workbook.WorkbookProperties?.Date1904?.Value == true;
        foreach (var sheet in workbook.Sheets?.Elements<S.Sheet>() ?? [])
        {
            output.Check();
            if (output.Full) break;
            if (sheet.State?.Value == S.SheetStateValues.Hidden || sheet.State?.Value == S.SheetStateValues.VeryHidden)
            { output.Omit("Hidden worksheets were not indexed."); continue; }
            if (sheet.Id?.Value is not { } id)
            {
                output.Omit("XLSX contained a worksheet with missing relationship id; remaining sheets indexed.");
                continue;
            }
            WorksheetPart worksheet;
            try
            {
                if (book.GetPartById(id) is not WorksheetPart resolvedSheet)
                {
                    output.Omit("XLSX contained a non-worksheet sheet relationship; remaining sheets indexed.");
                    continue;
                }
                worksheet = resolvedSheet;
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException or OpenXmlPackageException)
            {
                output.Omit("XLSX referenced a missing or corrupt worksheet part; remaining sheets indexed.");
                continue;
            }
            var name = sheet.Name?.Value ?? throw new InvalidDataException("XLSX sheet has no name.");
            var sheetRoot = LoadRootLenient(worksheet, () => worksheet.Worksheet, xml => new S.Worksheet(xml))
                ?? throw new InvalidDataException("XLSX worksheet has no XML root.");
            ReadWorksheetRoot(sheetRoot, name, stylesheet, strings, date1904, output);
        }
    }

    private static void ReadWorksheetRoot(S.Worksheet sheetRoot, string name, S.Stylesheet? stylesheet, string[] strings, bool date1904, Collector output)
    {
        Dictionary<int, string> headers = [];
        int inferredRow = 0;
        const int CoalesceSheetChars = 800;
        const int CoalesceSheetRows = 16;
        const int MaxIndividualFieldedRowsPerSheet = 128;
        var plainBuffer = new StringBuilder();
        var plainFields = new List<SearchField>();
        var plainFieldKeys = new HashSet<string>(StringComparer.Ordinal);
        int plainRowFirst = 0, plainRowLast = 0, plainMinCol = int.MaxValue, plainMaxCol = 0, plainRowCount = 0;
        int fieldedRowsEmitted = 0;

        void FlushPlainRows()
        {
            if (plainRowCount == 0 || output.Full) { plainBuffer.Clear(); plainFields.Clear(); plainFieldKeys.Clear(); plainRowCount = 0; return; }
            var range = $"{ColumnName(plainMinCol)}{plainRowFirst}:{ColumnName(plainMaxCol)}{plainRowLast}";
            IReadOnlyList<SearchField>? mergedFields = plainFields.Count > 0 ? plainFields.ToArray() : null;
            output.Add(plainBuffer.ToString(), new(new("sheet", Sheet: name, Range: range), "table", mergedFields), "cells", plainRowFirst, plainRowLast);
            plainBuffer.Clear();
            plainFields.Clear();
            plainFieldKeys.Clear();
            plainRowFirst = 0;
            plainRowLast = 0;
            plainMinCol = int.MaxValue;
            plainMaxCol = 0;
            plainRowCount = 0;
        }

        foreach (var row in sheetRoot.Descendants<S.Row>())
        {
            output.Check();
            if (output.Full) break;
            var rowIndex = checked((int)(row.RowIndex?.Value ?? (uint)(inferredRow + 1)));
            if (rowIndex <= inferredRow) throw new InvalidDataException("XLSX rows must have unique increasing indices.");
            inferredRow = rowIndex;
            if (rowIndex is < 1 or > 1048576) throw new InvalidDataException("Invalid XLSX row index.");
            if (row.Hidden?.Value == true) { output.Omit("Hidden rows were not indexed."); continue; }
            var cells = new SortedDictionary<int, string>();
            int column = 0;
            var seenColumns = new HashSet<int>();
            foreach (var cell in row.Elements<S.Cell>())
            {
                if (cell.CellReference?.Value is { } reference)
                {
                    var match = Regex.Match(reference, "^([A-Z]{1,3})([1-9][0-9]{0,6})$", RegexOptions.CultureInvariant, Timeout);
                    if (!match.Success || int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) != rowIndex)
                        throw new InvalidDataException("XLSX cell reference disagrees with its row.");
                    column = ColumnNumber(match.Groups[1].Value);
                }
                else column++;
                if (column > 16384 || !seenColumns.Add(column)) throw new InvalidDataException("Invalid/duplicate XLSX column.");
                var value = CellText(cell, stylesheet, strings, date1904, output);
                if (value.Length != 0) cells.Add(column, value);
            }
            if (cells.Count == 0) continue;
            if (headers.Count == 0 && cells.Values.Any(value => DocumentSearchQuery.HeaderField(value) is not null))
                headers = new(cells);
            var labels = cells.Keys.Select(c => headers.GetValueOrDefault(c, ColumnName(c))).ToArray();
            var (text, fields) = RowContext(labels, cells.Values.ToArray());
            int firstCol = cells.Keys.First();
            int lastCol = cells.Keys.Last();
            bool hasStructuredFields = fields.Count > 0 || DocumentSearchQuery.FieldsFromText(text).Count > 0;
            if (hasStructuredFields && fieldedRowsEmitted < MaxIndividualFieldedRowsPerSheet)
            {
                fieldedRowsEmitted++;
                FlushPlainRows();
                var range = $"{ColumnName(firstCol)}{rowIndex}:{ColumnName(lastCol)}{rowIndex}";
                output.Add(text, new(new("sheet", Sheet: name, Range: range), "table", fields), "cells", rowIndex);
            }
            else
            {
                if (plainRowCount > 0 && (plainBuffer.Length + 1 + text.Length > CoalesceSheetChars || plainRowCount >= CoalesceSheetRows))
                    FlushPlainRows();
                if (output.Full) break;
                if (plainRowCount == 0) plainRowFirst = rowIndex;
                else plainBuffer.Append('\n');
                plainRowLast = rowIndex;
                plainMinCol = Math.Min(plainMinCol, firstCol);
                plainMaxCol = Math.Max(plainMaxCol, lastCol);
                plainRowCount++;
                plainBuffer.Append(text);
                if (fields.Count > 0 && plainFields.Count < 64)
                {
                    foreach (var f in fields)
                    {
                        if (plainFields.Count >= 64) break;
                        if (plainFieldKeys.Add($"{f.Name}\0{f.Value}"))
                            plainFields.Add(f);
                    }
                }
            }
        }
        FlushPlainRows();
        if (headers.Count == 0) output.Omit("Worksheet header context could not be established; columns use original cell letters.");
    }

    private static string CellText(S.Cell cell, S.Stylesheet? stylesheet, string[] strings, bool date1904, Collector output)
    {
        var raw = cell.CellValue?.Text ?? "";
        if (cell.CellFormula is not null && cell.CellValue is null)
        { output.Omit("Formula has no cached value; formulas were not evaluated."); return ""; }
        if (cell.CellFormula is not null) output.Omit("Formula values are saved caches, not recalculated.");
        if (cell.DataType?.Value == S.CellValues.SharedString)
        {
            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index < 0 || index >= strings.Length)
            {
                output.Omit("XLSX contained an out-of-range shared-string index; cell omitted.");
                return "";
            }
            return strings[index];
        }
        if (cell.DataType?.Value == S.CellValues.InlineString) return cell.InlineString?.InnerText ?? "";
        if (cell.DataType?.Value == S.CellValues.Boolean) return raw switch { "0" => "false", "1" => "true", _ => throw new InvalidDataException("Invalid XLSX Boolean.") };
        if (cell.DataType?.Value is { } type && type != S.CellValues.Number) return raw;
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number)) return raw;
        var style = cell.StyleIndex?.Value ?? 0;
        var format = stylesheet?.CellFormats?.Elements<S.CellFormat>().ElementAtOrDefault(checked((int)style));
        uint formatId = format?.NumberFormatId?.Value ?? 0;
        var custom = stylesheet?.NumberingFormats?.Elements<S.NumberingFormat>()
            .FirstOrDefault(f => f.NumberFormatId?.Value == formatId)?.FormatCode?.Value ?? "";
        if (Regex.IsMatch(custom, "^0{2,20}$", RegexOptions.CultureInvariant, Timeout) && number >= 0 && number == Math.Truncate(number))
            return number.ToString(custom, CultureInfo.InvariantCulture);
        var unquoted = Regex.Replace(custom, "\"[^\"]*\"|\\[[^\\]]*\\]|\\\\.", "", RegexOptions.CultureInvariant, Timeout);
        bool calendar = formatId is >= 14 and <= 22 || Regex.IsMatch(unquoted, "(?i)y{2,4}|d{2,4}", RegexOptions.CultureInvariant, Timeout);
        if (!calendar) return raw;
        if (!date1904 && number >= 60 && number < 61)
        { output.Omit("Excel serial60 is a nonexistent calendar date; raw cache retained."); return raw; }
        try { return DateTime.FromOADate(number + (date1904 ? 1462 : number is >= 1 and < 60 ? 1 : 0)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }
        catch (ArgumentException) { output.Omit("Invalid Excel date cache retained as raw value."); return raw; }
    }

    private static int ColumnNumber(string value) => value.Aggregate(0, (current, c) => checked(current * 26 + c - 'A' + 1));
    private static string ColumnName(int value)
    {
        var result = "";
        while (value > 0) { value--; result = (char)('A' + value % 26) + result; value /= 26; }
        return result;
    }

    private static (string, IReadOnlyList<SearchField>) RowContext(string[] labels, string[] values)
    {
        var fields = new List<SearchField>();
        var text = new List<string>();
        for (int i = 0; i < values.Length; i++)
        {
            var label = i < labels.Length ? labels[i] : "";
            text.Add($"{label}: {values[i]}");
            {
                var name = DocumentSearchQuery.HeaderField(label);
                if (name is not null && values[i].Length <= 256) fields.Add(new(name, values[i]));
            }
        }
        return (string.Join(" | ", text), fields);
    }

    private sealed class Collector(CancellationToken token)
    {
        internal List<IndexSegment> Segments { get; } = [];
        internal HashSet<string> Problems { get; } = new(StringComparer.Ordinal);
        internal bool Partial => Problems.Count != 0;
        internal bool Secret { get; private set; }
        internal bool Full
        {
            get
            {
                var reached = Segments.Count >= ContentExtractor.MaxSegments || characters >= ContentExtractor.MaxCharacters;
                if (reached) Omit("Office source-unit/character limit reached.");
                return reached;
            }
        }
        private int characters;
        internal void Check() => token.ThrowIfCancellationRequested();
        internal void Omit(string reason) => Problems.Add(reason);
        internal void Reset()
        {
            Segments.Clear();
            Problems.Clear();
            Secret = false;
            characters = 0;
        }
        internal void Add(string text, SourceAnchor source, string kind, int location, int? locationEnd = null)
        {
            Check();
            if (text.Contains("PRIVATE KEY-----", StringComparison.Ordinal) || text.Contains('\0')) { Secret = true; return; }
            if (string.IsNullOrWhiteSpace(text)) return;
            var fields = (source.Fields ?? []).Concat(DocumentSearchQuery.FieldsFromText(text)).Distinct().ToArray();
            if (fields.Length > 64) Omit("Structured fields exceeded64 per source unit; full text remains searchable.");
            source = source with { Fields = fields.Take(64).ToArray() };
            if (Full) { Omit("Office source-unit/character limit reached."); return; }
            int endLoc = locationEnd ?? location;
            for (int offset = 0; offset < text.Length;)
            {
                if (Full) { Omit("Office source-unit/character limit reached."); break; }
                int length = Math.Min(Math.Min(1800, text.Length - offset), ContentExtractor.MaxCharacters - characters);
                if (length > 0 && char.IsHighSurrogate(text[offset + length - 1])) length--;
                if (length <= 0) { Omit("Office character limit reached."); break; }
                var excerpt = text.Substring(offset, length);
                Segments.Add(new(kind, "text", location, endLoc, excerpt, Source: source));
                characters += length;
                if (offset + length >= text.Length) break;
                offset += Math.Max(1, length - 200);
                if (offset < text.Length && char.IsLowSurrogate(text[offset])) offset++;
            }
        }
    }
}
