using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using WinSight.Core;
using WinSight.Infrastructure.Search;

namespace WinSight.Infrastructure.Extraction;

internal static partial class OfficeDocumentExtractor
{
    internal const string Revision = "office-source-units-v2";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);
    private const long MaxPackageBytes = 512L << 20;
    private const long MaxXmlPartBytes = 320L << 20;
    private const long MaxMediaExpandedBytes = 512L << 20;
    private const long MaxPackageXmlNodes = 30_000_000;
    private const long ZipBombCheckBytes = 2L << 20;

    private sealed class OfficeNodeLimitReachedException : Exception;

    private static InvalidDataException PolicyRejection(string message)
    {
        var ex = new InvalidDataException(message);
        ex.Data["WinSight.Policy"] = true;
        return ex;
    }

    private static bool IsZipContainerCorruption(InvalidDataException ex) =>
        !ex.Data.Contains("WinSight.Policy")
        && (string.Equals(ex.Source, "System.IO.Compression", StringComparison.Ordinal)
            || ex.TargetSite?.DeclaringType?.Assembly == typeof(ZipArchive).Assembly);

    internal static string Identity(DocumentExtractionOptions options) =>
        $"{Revision};comments={options.IncludeWordComments};headers={options.IncludeWordHeadersFooters}";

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
            var output = new Collector(token);
            int? sourceUnits;
            try
            {
                sourceUnits = ReadSinglePassPackage(packageStream, extension, options, output, token);
            }
            catch (InvalidDataException ex) when (IsZipContainerCorruption(ex) && packageStream.CanSeek)
            {
                packageStream.Position = 0;
                if (!TryRecoverDamagedZipPackage(packageStream, extension, out var repairedZip, out int recoveredXmlCount, token)
                    || repairedZip is null)
                {
                    throw;
                }
                using (repairedZip)
                {
                    var recoveredOutput = new Collector(token);
                    int? recoveredUnits = ReadSinglePassPackage(repairedZip, extension, options, recoveredOutput, token);
                    if (recoveredOutput.Secret) return new([], "skipped", "Content holds a private key or NUL characters.");
                    if (recoveredOutput.Segments.Count == 0)
                        throw new InvalidDataException("Corrupted/truncated Office package: archive structure damaged with no recoverable text parts.");
                    recoveredOutput.Omit($"Recovered from damaged/truncated Office ZIP archive ({recoveredXmlCount} XML parts).");
                    return new(recoveredOutput.Segments, "partial",
                        string.Join(" ", recoveredOutput.Problems.Order()),
                        JsonSerializer.Serialize(new
                        {
                            title,
                            sourceRevision = Identity(options),
                            segments = recoveredOutput.Segments.Count,
                            sourceUnits = recoveredUnits,
                            recoveredDamagedArchive = true,
                            nativeVisualEligible = extension == "pptx",
                            visualCoverage = extension == "pptx" ? "not-rendered; text/tables/notes only" : "not-applicable"
                        }));
                }
            }
            if (output.Secret) return new([], "skipped", "Content holds a private key or NUL characters.");
            return new(output.Segments, output.Partial ? "partial" : output.Segments.Count == 0 ? "skipped" : "done",
                output.Partial ? string.Join(" ", output.Problems.Order()) : output.Segments.Count == 0 ? "No searchable Office text." : null,
                JsonSerializer.Serialize(new
                {
                    title,
                    sourceRevision = Identity(options),
                    segments = output.Segments.Count,
                    sourceUnits,
                    nativeVisualEligible = extension == "pptx",
                    visualCoverage = extension == "pptx" ? "not-rendered; text/tables/notes only" : "not-applicable"
                }));
        }
        finally
        {
            buffered?.Dispose();
        }
    }

    private sealed record RelEntry(string Id, string Type, string Target, string ResolvedTarget);

    private static int? ReadSinglePassPackage(
        Stream stream,
        string extension,
        DocumentExtractionOptions options,
        Collector output,
        CancellationToken token)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > 10000) throw PolicyRejection("Office package exceeds 10000 entries.");

        long declaredExpanded = 0, declaredMedia = 0, nodes = 0;
        var names = new HashSet<string>(StringComparer.Ordinal);
        var controlEntries = new List<ZipArchiveEntry>();
        var otherEntries = new List<ZipArchiveEntry>();
        var entriesByPath = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);

        static bool IsMediaEntry(string fullName) =>
            fullName.StartsWith("word/media/", StringComparison.OrdinalIgnoreCase)
            || fullName.StartsWith("xl/media/", StringComparison.OrdinalIgnoreCase)
            || fullName.StartsWith("ppt/media/", StringComparison.OrdinalIgnoreCase)
            || fullName.StartsWith("word/embeddings/", StringComparison.OrdinalIgnoreCase)
            || fullName.StartsWith("xl/embeddings/", StringComparison.OrdinalIgnoreCase)
            || fullName.StartsWith("ppt/embeddings/", StringComparison.OrdinalIgnoreCase);

        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Length < 0) throw PolicyRejection("Office package has negative entry length.");
            if (IsMediaEntry(entry.FullName))
            {
                if (entry.Length > ZipBombCheckBytes && (entry.CompressedLength == 0 || entry.Length > entry.CompressedLength * 100L))
                    throw PolicyRejection("Office package media entry exceeds safe decompression ratio.");
                declaredMedia = checked(declaredMedia + entry.Length);
                if (declaredMedia > MaxMediaExpandedBytes)
                    throw PolicyRejection("Office package media exceeds 512 MiB expanded.");
            }
            else
            {
                if (entry.Length > ZipBombCheckBytes && (entry.CompressedLength == 0 || entry.Length > entry.CompressedLength * 250L))
                    throw PolicyRejection("Office XML part exceeds safe decompression ratio.");
                declaredExpanded = checked(declaredExpanded + entry.Length);
            }
            if (declaredExpanded > MaxPackageBytes || !names.Add(entry.FullName) || entry.FullName.Length > 1024
                || entry.FullName.Split('/').Contains("..") || entry.FullName.Contains('\\') || entry.FullName.StartsWith('/'))
                throw PolicyRejection("Office package has ambiguous entries or exceeds 512 MiB expanded.");
            if (entry.FullName.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase))
                throw PolicyRejection("Macro-bearing packages are not supported.");

            if (!entry.FullName.EndsWith('/'))
                entriesByPath.TryAdd(UnescapePath(entry.FullName), entry);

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
        long[] mediaBudget = [MaxMediaExpandedBytes];
        var xmlTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var xmlExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".xml", ".rels" };
        var xmlOverrideTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nonXmlOverrideTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nonXmlDefaultExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var relsByOwner = new Dictionary<string, List<RelEntry>>(StringComparer.OrdinalIgnoreCase);

        bool ReadNext(XmlReader reader)
        {
            if (!reader.Read()) return false;
            if (reader.Depth > 128)
                throw new InvalidDataException("Office XML node/depth limit exceeded.");
            if (++nodes > MaxPackageXmlNodes)
            {
                if (output.Segments.Count > 0)
                    throw new OfficeNodeLimitReachedException();
                throw new InvalidDataException("Office XML node/depth limit exceeded.");
            }
            if ((nodes & 1023) == 0) token.ThrowIfCancellationRequested();
            return true;
        }

        void ParseControlXml(ZipArchiveEntry entry)
        {
            if (entry.Length > MaxXmlPartBytes) throw new InvalidDataException("Office XML part exceeds 64 MiB.");
            using var bounded = new BoundedReadStream(entry.Open(), MaxXmlPartBytes, packageBudget);
            using var scrubbed = new XmlControlScrubStream(bounded);
            using var reader = XmlReader.Create(scrubbed, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxXmlPartBytes,
                CheckCharacters = false
            });

            bool isContentTypes = entry.FullName.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase);
            bool isRels = entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase);
            string relOwner = isRels ? GetRelOwnerPath(entry.FullName) : string.Empty;
            List<RelEntry>? ownerRels = null;
            if (isRels && !relsByOwner.TryGetValue(relOwner, out ownerRels))
            {
                ownerRels = [];
                relsByOwner[relOwner] = ownerRels;
            }

            while (ReadNext(reader))
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (isContentTypes)
                {
                    var contentType = reader.GetAttribute("ContentType");
                    if (reader.LocalName == "Override" && reader.GetAttribute("PartName") is { Length: > 0 } partName)
                    {
                        var normalized = UnescapePath(partName).TrimStart('/');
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
                    var relType = reader.GetAttribute("Type") ?? string.Empty;
                    var rid = reader.GetAttribute("Id") ?? string.Empty;
                    if (!string.Equals(targetMode, "External", StringComparison.OrdinalIgnoreCase)
                        && reader.GetAttribute("Target") is { Length: > 0 } target)
                    {
                        if (!IsKnownBinaryRelationshipType(relType))
                        {
                            var resolved = ResolvePartTarget(entry.FullName, target);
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
                            ownerRels!.Add(new RelEntry(rid, relType, target, resolved));
                        }
                        else
                        {
                            ownerRels!.Add(new RelEntry(rid, relType, target, ResolvePartTarget(entry.FullName, target)));
                        }
                    }
                }
            }
        }

        // Process [Content_Types].xml first so Override ContentTypes inform .rels target classification.
        foreach (var entry in controlEntries.OrderByDescending(e => e.FullName.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase)))
        {
            token.ThrowIfCancellationRequested();
            ParseControlXml(entry);
        }

        var parsedEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ParseXmlWithGuard(ZipArchiveEntry entry, Action<XmlReader, Func<XmlReader, bool>> parseAction)
        {
            if (entry.Length > MaxXmlPartBytes) throw new InvalidDataException("Office XML part exceeds 64 MiB.");
            parsedEntries.Add(entry.FullName);
            using var bounded = new BoundedReadStream(entry.Open(), MaxXmlPartBytes, packageBudget);
            using var scrubbed = new XmlControlScrubStream(bounded);
            using var reader = XmlReader.Create(scrubbed, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxXmlPartBytes,
                CheckCharacters = false
            });
            parseAction(reader, ReadNext);
        }

        void ParseXmlLenient(ZipArchiveEntry entry, Action resetState, Action<XmlReader, Func<XmlReader, bool>> parseAction)
        {
            try
            {
                ParseXmlWithGuard(entry, parseAction);
            }
            catch (XmlException ex) when (!IsDtdXmlException(ex))
            {
                resetState();
                var sanitized = ReadSanitizedZipXml(entry, packageBudget);
                using var strReader = new StringReader(sanitized);
                using var reader = XmlReader.Create(strReader, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = MaxXmlPartBytes,
                    CheckCharacters = true
                });
                parseAction(reader, ReadNext);
            }
        }

        bool IsPackageXmlPart(ZipArchiveEntry entry)
        {
            var entryName = UnescapePath(entry.FullName);
            var ext = Path.GetExtension(entryName);
            return xmlExtensions.Contains(ext) || xmlTargets.Contains(entry.FullName) || xmlTargets.Contains(entryName);
        }

        bool hasMissingDanglingRel = false;
        foreach (var relList in relsByOwner.Values)
        {
            foreach (var r in relList)
            {
                if (!r.Type.EndsWith("/slide", StringComparison.OrdinalIgnoreCase)
                    && !r.Type.EndsWith("/worksheet", StringComparison.OrdinalIgnoreCase)
                    && !r.Type.EndsWith("/notesSlide", StringComparison.OrdinalIgnoreCase)
                    && !r.Type.EndsWith("/header", StringComparison.OrdinalIgnoreCase)
                    && !r.Type.EndsWith("/footer", StringComparison.OrdinalIgnoreCase)
                    && !r.Type.EndsWith("/comments", StringComparison.OrdinalIgnoreCase)
                    && !entriesByPath.ContainsKey(r.ResolvedTarget))
                {
                    hasMissingDanglingRel = true;
                    break;
                }
            }
            if (hasMissingDanglingRel) break;
        }
        if (hasMissingDanglingRel)
            output.Omit("Office package had missing or invalid optional parts; extracted directly from archive.");

        int? sourceUnits = null;
        bool nodeLimitReached = false;
        try
        {
            sourceUnits = extension switch
            {
                "docx" => ExtractDocx(entriesByPath, relsByOwner, IsPackageXmlPart, ParseXmlLenient, options, output),
                "pptx" => ExtractPptx(entriesByPath, relsByOwner, IsPackageXmlPart, ParseXmlLenient, output),
                "xlsx" => ExtractXlsx(entriesByPath, relsByOwner, IsPackageXmlPart, ParseXmlLenient, output),
                _ => throw new ArgumentException("Unsupported Office package.", nameof(extension))
            };
        }
        catch (OfficeNodeLimitReachedException)
        {
            nodeLimitReached = true;
            output.Omit("Office XML node limit reached; remaining content was not indexed.");
        }

        if (nodeLimitReached)
            return sourceUnits;

        // Guard any remaining unvisited XML parts and drain media/binary parts within strict budgets.
        var drainBuffer = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            foreach (var entry in otherEntries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.FullName.EndsWith('/')) continue;
                if (parsedEntries.Contains(entry.FullName)) continue;

                var entryName = UnescapePath(entry.FullName);
                if (entryName.Split('/').Contains(".."))
                    throw PolicyRejection("Office package entry contains traversal sequence.");

                if (IsMediaEntry(entryName) && !IsPackageXmlPart(entry))
                {
                    using var boundedMedia = new BoundedReadStream(entry.Open(), MaxMediaExpandedBytes, mediaBudget);
                    while (boundedMedia.Read(drainBuffer, 0, drainBuffer.Length) > 0)
                        token.ThrowIfCancellationRequested();
                    continue;
                }

                if (IsPackageXmlPart(entry))
                {
                    if (entry.Length == 0) continue;
                    if (entryName.StartsWith("xl/pivotCache/", StringComparison.OrdinalIgnoreCase))
                    {
                        using var boundedPivot = new BoundedReadStream(entry.Open(), MaxXmlPartBytes, packageBudget);
                        bool checkedHeader = false;
                        int read;
                        while ((read = boundedPivot.Read(drainBuffer, 0, drainBuffer.Length)) > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!checkedHeader)
                            {
                                checkedHeader = true;
                                var headText = Encoding.ASCII.GetString(drainBuffer, 0, Math.Min(read, 4096));
                                if (headText.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase))
                                    throw new XmlException("DTD is prohibited in Office XML.");
                            }
                        }
                        continue;
                    }
                    try
                    {
                        ParseXmlWithGuard(entry, static (reader, readNext) =>
                        {
                            while (readNext(reader)) { }
                        });
                    }
                    catch (OfficeNodeLimitReachedException)
                    {
                        output.Omit("Office XML node limit reached; remaining auxiliary parts were skipped.");
                        break;
                    }
                }
                else
                {
                    using var bounded = new BoundedReadStream(entry.Open(), MaxPackageBytes, packageBudget);
                    while (bounded.Read(drainBuffer, 0, drainBuffer.Length) > 0)
                        token.ThrowIfCancellationRequested();
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(drainBuffer);
        }

        return sourceUnits;
    }

    private delegate void LenientXmlParser(ZipArchiveEntry entry, Action resetState, Action<XmlReader, Func<XmlReader, bool>> parseAction);

    private static string UnescapePath(string raw)
    {
        if (!raw.Contains('%', StringComparison.Ordinal)) return raw.Replace('\\', '/');
        try { return Uri.UnescapeDataString(raw).Replace('\\', '/'); }
        catch (UriFormatException ex) { throw new InvalidDataException("Malformed URI escape in Office package path.", ex); }
    }

    private static string ResolvePartTarget(string relsFullName, string target)
    {
        var relNorm = relsFullName.Replace('\\', '/');
        target = UnescapePath(target);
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
                if (stack.Count == 0) throw PolicyRejection("Office relationship target escapes package root.");
                stack.Pop();
                continue;
            }
            stack.Push(seg);
        }
        return string.Join('/', stack.Reverse());
    }

    private static string GetRelOwnerPath(string relsFullName)
    {
        var norm = UnescapePath(relsFullName);
        if (norm.Equals("_rels/.rels", StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        int relsIdx = norm.LastIndexOf("/_rels/", StringComparison.OrdinalIgnoreCase);
        if (relsIdx >= 0)
        {
            string dir = norm[..(relsIdx + 1)];
            string file = norm[(relsIdx + 7)..];
            if (file.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
                file = file[..^5];
            return dir + file;
        }
        if (norm.StartsWith("_rels/", StringComparison.OrdinalIgnoreCase) && norm.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
            return norm[6..^5];
        return string.Empty;
    }

    private static bool IsXmlContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return false;
        int semi = contentType.IndexOf(';');
        ReadOnlySpan<char> mediaType = (semi >= 0 ? contentType.AsSpan(0, semi) : contentType.AsSpan()).Trim();
        if (mediaType.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase)) return false;
        return mediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("text/xml", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+xml", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("/vmlDrawing", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsKnownBinaryRelationshipType(string? relType) =>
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

    private static bool IsDtdXmlException(Exception ex) =>
        ex is XmlException xmlEx && xmlEx.Message.Contains("DTD", StringComparison.OrdinalIgnoreCase);

    private static string? FindRelTarget(
        Dictionary<string, List<RelEntry>> relsByOwner,
        string ownerPath,
        string typeSuffix)
    {
        if (!relsByOwner.TryGetValue(ownerPath, out var list)) return null;
        foreach (var r in list)
            if (r.Type.EndsWith(typeSuffix, StringComparison.OrdinalIgnoreCase))
                return r.ResolvedTarget;
        return null;
    }

    private static string ReadSanitizedZipXml(ZipArchiveEntry entry, long[] packageBudget)
    {
        using var stream = new BoundedReadStream(entry.Open(), MaxXmlPartBytes, packageBudget);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return SanitizeXml(reader.ReadToEnd());
    }

    // ==================== DOCX STREAMING EXTRACTOR ====================

    private sealed record WordParagraphItem(int Number, bool IsTableRow, string Text, IReadOnlyList<SearchField>? Fields);

    private enum WordTagKind : byte { Other, DelOrMoveFrom, Table, TableRow, TableCell, Paragraph, TextRun }

    private sealed class WordParaFrame(int number, bool deleted)
    {
        internal int Number => number;
        internal bool Deleted => deleted;
        internal StringBuilder Text { get; } = new();
    }

    private sealed class WordRowFrame
    {
        internal int? FirstParaNumber;
        internal bool HasNonDeletedPara;
        internal List<string> Cells { get; } = [];
    }

    private sealed class WordTableFrame
    {
        internal string[]? Headers;
        internal WordRowFrame? CurrentRow;
    }

    private static int? ExtractDocx(
        Dictionary<string, ZipArchiveEntry> entries,
        Dictionary<string, List<RelEntry>> relsByOwner,
        Func<ZipArchiveEntry, bool> isXmlPart,
        LenientXmlParser parseXml,
        DocumentExtractionOptions options,
        Collector output)
    {
        var mainTarget = FindRelTarget(relsByOwner, string.Empty, "/officeDocument");
        ZipArchiveEntry? docEntry = null;
        bool fallbackMode = mainTarget is null || !entries.TryGetValue(mainTarget, out docEntry) || !isXmlPart(docEntry);
        if (fallbackMode)
        {
            if (!entries.TryGetValue("word/document.xml", out docEntry))
                throw new InvalidDataException("DOCX has no main document part.");
            mainTarget = "word/document.xml";
        }

        List<WordParagraphItem> bodyItems = [];
        bool hasBody = false;
        parseXml(docEntry!, () => { bodyItems.Clear(); hasBody = false; }, (reader, readNext) =>
        {
            bodyItems = ParseWordItems(reader, readNext, requireBody: true, out hasBody);
        });
        if (!hasBody)
            throw new InvalidDataException("DOCX has no body.");
        EmitWordItems(bodyItems, "body", output);

        if (options.IncludeWordHeadersFooters)
        {
            var headerTargets = new List<(string PartUri, ZipArchiveEntry Entry)>();
            var footerTargets = new List<(string PartUri, ZipArchiveEntry Entry)>();
            if (relsByOwner.TryGetValue(mainTarget!, out var mainRels))
            {
                foreach (var rel in mainRels)
                {
                    if (rel.Type.EndsWith("/header", StringComparison.OrdinalIgnoreCase))
                    {
                        if (entries.TryGetValue(rel.ResolvedTarget, out var hEntry))
                            headerTargets.Add(("/" + rel.ResolvedTarget.TrimStart('/'), hEntry));
                        else
                            output.Omit("DOCX contained an unreadable header, footer, or comment part; body text indexed.");
                    }
                    else if (rel.Type.EndsWith("/footer", StringComparison.OrdinalIgnoreCase))
                    {
                        if (entries.TryGetValue(rel.ResolvedTarget, out var fEntry))
                            footerTargets.Add(("/" + rel.ResolvedTarget.TrimStart('/'), fEntry));
                        else
                            output.Omit("DOCX contained an unreadable header, footer, or comment part; body text indexed.");
                    }
                }
            }
            else
            {
                foreach (var e in entries.Values)
                {
                    var name = Path.GetFileName(e.FullName);
                    if (!e.FullName.StartsWith("word/", StringComparison.OrdinalIgnoreCase) || !e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (name.StartsWith("header", StringComparison.OrdinalIgnoreCase))
                        headerTargets.Add(("/" + e.FullName.TrimStart('/'), e));
                    else if (name.StartsWith("footer", StringComparison.OrdinalIgnoreCase))
                        footerTargets.Add(("/" + e.FullName.TrimStart('/'), e));
                }
            }

            foreach (var (uri, entry) in headerTargets.OrderBy(t => t.PartUri, StringComparer.Ordinal))
            {
                output.Check();
                try
                {
                    List<WordParagraphItem> partItems = [];
                    parseXml(entry, () => partItems.Clear(), (reader, readNext) =>
                    {
                        partItems = ParseWordItems(reader, readNext, requireBody: false, out _);
                    });
                    EmitWordItems(partItems, uri, output);
                }
                catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException && !IsDtdXmlException(ex))
                {
                    output.Omit("DOCX contained an unreadable header, footer, or comment part; body text indexed.");
                }
            }
            foreach (var (uri, entry) in footerTargets.OrderBy(t => t.PartUri, StringComparer.Ordinal))
            {
                output.Check();
                try
                {
                    List<WordParagraphItem> partItems = [];
                    parseXml(entry, () => partItems.Clear(), (reader, readNext) =>
                    {
                        partItems = ParseWordItems(reader, readNext, requireBody: false, out _);
                    });
                    EmitWordItems(partItems, uri, output);
                }
                catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException && !IsDtdXmlException(ex))
                {
                    output.Omit("DOCX contained an unreadable header, footer, or comment part; body text indexed.");
                }
            }
        }

        if (options.IncludeWordComments)
        {
            var commentsTarget = FindRelTarget(relsByOwner, mainTarget!, "/comments");
            if (commentsTarget is null && fallbackMode && entries.ContainsKey("word/comments.xml"))
                commentsTarget = "word/comments.xml";
            if (commentsTarget is not null && entries.TryGetValue(commentsTarget, out var commentsEntry))
            {
                try
                {
                    var commentsList = new List<(string Id, List<WordParagraphItem> Items)>();
                    parseXml(commentsEntry, () => commentsList.Clear(), (reader, readNext) =>
                    {
                        commentsList = ParseWordComments(reader, readNext, fallbackMode);
                    });
                    foreach (var (cid, citems) in commentsList)
                        EmitWordItems(citems, "comment:" + cid, output);
                }
                catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException && !IsDtdXmlException(ex))
                {
                    output.Omit("DOCX contained an unreadable header, footer, or comment part; body text indexed.");
                }
            }
        }

        if (fallbackMode)
            output.Omit("Office package had missing or invalid optional parts; extracted directly from archive.");
        return null;
    }

    private static List<WordParagraphItem> ParseWordItems(
        XmlReader reader,
        Func<XmlReader, bool> readNext,
        bool requireBody,
        out bool foundBody)
    {
        foundBody = !requireBody;
        int paraNumber = 0;
        int delDepth = 0;
        int textRunDepth = 0;
        int targetBodyDepth = requireBody ? -1 : 0;
        var items = new List<WordParagraphItem>();
        var tagStack = new Stack<WordTagKind>(32);
        var paraStack = new Stack<WordParaFrame>(4);
        var tableStack = new Stack<WordTableFrame>(4);
        var cellParaStack = new Stack<List<string>>(4);

        while (readNext(reader))
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                string local = reader.LocalName;
                if (requireBody && targetBodyDepth < 0)
                {
                    if (local == "body")
                    {
                        foundBody = true;
                        if (reader.IsEmptyElement) return items;
                        targetBodyDepth = reader.Depth;
                        tagStack.Push(WordTagKind.Other);
                    }
                    else if (!reader.IsEmptyElement)
                    {
                        tagStack.Push(WordTagKind.Other);
                    }
                    continue;
                }

                if (reader.IsEmptyElement)
                {
                    if (local == "p")
                    {
                        paraNumber++;
                        if (delDepth == 0 && cellParaStack.Count > 0 && tableStack.Peek().CurrentRow is { } curRow)
                        {
                            curRow.FirstParaNumber ??= paraNumber;
                            curRow.HasNonDeletedPara = true;
                            cellParaStack.Peek().Add(string.Empty);
                        }
                    }
                    else if (local is "tab" or "br" or "cr" && paraStack.Count > 0 && delDepth == 0)
                    {
                        string ch = local == "tab" ? "\t" : "\n";
                        foreach (var pf in paraStack)
                            pf.Text.Append(ch);
                    }
                    continue;
                }

                var kind = local switch
                {
                    "del" or "moveFrom" => WordTagKind.DelOrMoveFrom,
                    "tbl" => WordTagKind.Table,
                    "tr" => WordTagKind.TableRow,
                    "tc" => WordTagKind.TableCell,
                    "p" => WordTagKind.Paragraph,
                    "t" => WordTagKind.TextRun,
                    _ => WordTagKind.Other
                };
                tagStack.Push(kind);

                switch (kind)
                {
                    case WordTagKind.DelOrMoveFrom:
                        delDepth++;
                        break;
                    case WordTagKind.Table:
                        tableStack.Push(new WordTableFrame());
                        break;
                    case WordTagKind.TableRow:
                        if (tableStack.Count > 0) tableStack.Peek().CurrentRow = new WordRowFrame();
                        break;
                    case WordTagKind.TableCell:
                        if (tableStack.Count > 0 && tableStack.Peek().CurrentRow is not null)
                            cellParaStack.Push([]);
                        break;
                    case WordTagKind.Paragraph:
                        paraNumber++;
                        paraStack.Push(new WordParaFrame(paraNumber, delDepth > 0));
                        break;
                    case WordTagKind.TextRun:
                        textRunDepth++;
                        break;
                }
            }
            else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.CDATA)
            {
                if (targetBodyDepth >= 0 && textRunDepth > 0 && delDepth == 0 && paraStack.Count > 0)
                {
                    string val = reader.Value;
                    foreach (var pf in paraStack)
                        pf.Text.Append(val);
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                if (tagStack.Count == 0) continue;
                var kind = tagStack.Pop();
                if (requireBody && targetBodyDepth >= 0 && reader.Depth == targetBodyDepth)
                    return items;

                switch (kind)
                {
                    case WordTagKind.DelOrMoveFrom:
                        delDepth--;
                        break;
                    case WordTagKind.TextRun:
                        textRunDepth--;
                        break;
                    case WordTagKind.Paragraph:
                    {
                        var pf = paraStack.Pop();
                        if (pf.Deleted) break;
                        string paraText = pf.Text.ToString().Trim();
                        if (tableStack.Count > 0 && tableStack.Peek().CurrentRow is { } row && cellParaStack.Count > 0)
                        {
                            row.FirstParaNumber ??= pf.Number;
                            row.HasNonDeletedPara = true;
                            cellParaStack.Peek().Add(paraText);
                        }
                        else if (!string.IsNullOrWhiteSpace(paraText))
                        {
                            items.Add(new WordParagraphItem(pf.Number, false, paraText, null));
                        }
                        break;
                    }
                    case WordTagKind.TableCell:
                    {
                        if (cellParaStack.Count > 0 && tableStack.Count > 0 && tableStack.Peek().CurrentRow is { } row)
                        {
                            var paras = cellParaStack.Pop();
                            row.Cells.Add(paras.Count == 0 ? string.Empty : paras.Count == 1 ? paras[0] : string.Join("\n", paras));
                        }
                        break;
                    }
                    case WordTagKind.TableRow:
                    {
                        if (tableStack.Count > 0 && tableStack.Peek().CurrentRow is { } row)
                        {
                            var tbl = tableStack.Peek();
                            tbl.Headers ??= row.Cells.ToArray();
                            if (row.HasNonDeletedPara && row.FirstParaNumber is int firstNum)
                            {
                                var (text, fields) = RowContext(tbl.Headers, row.Cells.ToArray());
                                if (!string.IsNullOrWhiteSpace(text))
                                    items.Add(new WordParagraphItem(firstNum, true, text, fields));
                            }
                            tbl.CurrentRow = null;
                        }
                        break;
                    }
                    case WordTagKind.Table:
                        if (tableStack.Count > 0) tableStack.Pop();
                        break;
                }
            }
        }
        return items;
    }

    private static List<(string Id, List<WordParagraphItem> Items)> ParseWordComments(
        XmlReader reader,
        Func<XmlReader, bool> readNext,
        bool allowFallbackId)
    {
        var result = new List<(string Id, List<WordParagraphItem> Items)>();
        var commentStack = new Stack<int>();
        string? activeId = null;
        int commentDepth = -1;
        int paraNumber = 0, delDepth = 0, textRunDepth = 0;
        var items = new List<WordParagraphItem>();
        var tagStack = new Stack<WordTagKind>(32);
        var paraStack = new Stack<WordParaFrame>(4);
        var tableStack = new Stack<WordTableFrame>(4);
        var cellParaStack = new Stack<List<string>>(4);

        void ResetComment()
        {
            paraNumber = 0; delDepth = 0; textRunDepth = 0;
            items = []; tagStack.Clear(); paraStack.Clear(); tableStack.Clear(); cellParaStack.Clear();
        }

        while (readNext(reader))
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                string local = reader.LocalName;
                if (commentDepth < 0)
                {
                    if (local == "comment")
                    {
                        var cid = reader.GetAttribute("id", "http://schemas.openxmlformats.org/wordprocessingml/2006/main")
                            ?? reader.GetAttribute("id");
                        if (cid is null)
                        {
                            if (!allowFallbackId) throw new InvalidDataException("DOCX comment has no id.");
                            cid = "0";
                        }
                        if (reader.IsEmptyElement)
                        {
                            result.Add((cid, []));
                        }
                        else
                        {
                            activeId = cid;
                            commentDepth = reader.Depth;
                            ResetComment();
                        }
                    }
                    continue;
                }

                if (reader.IsEmptyElement)
                {
                    if (local == "p")
                    {
                        paraNumber++;
                        if (delDepth == 0 && cellParaStack.Count > 0 && tableStack.Peek().CurrentRow is { } curRow)
                        {
                            curRow.FirstParaNumber ??= paraNumber;
                            curRow.HasNonDeletedPara = true;
                            cellParaStack.Peek().Add(string.Empty);
                        }
                    }
                    else if (local is "tab" or "br" or "cr" && paraStack.Count > 0 && delDepth == 0)
                    {
                        string ch = local == "tab" ? "\t" : "\n";
                        foreach (var pf in paraStack) pf.Text.Append(ch);
                    }
                    continue;
                }

                var kind = local switch
                {
                    "del" or "moveFrom" => WordTagKind.DelOrMoveFrom,
                    "tbl" => WordTagKind.Table,
                    "tr" => WordTagKind.TableRow,
                    "tc" => WordTagKind.TableCell,
                    "p" => WordTagKind.Paragraph,
                    "t" => WordTagKind.TextRun,
                    _ => WordTagKind.Other
                };
                tagStack.Push(kind);
                switch (kind)
                {
                    case WordTagKind.DelOrMoveFrom: delDepth++; break;
                    case WordTagKind.Table: tableStack.Push(new WordTableFrame()); break;
                    case WordTagKind.TableRow: if (tableStack.Count > 0) tableStack.Peek().CurrentRow = new WordRowFrame(); break;
                    case WordTagKind.TableCell: if (tableStack.Count > 0 && tableStack.Peek().CurrentRow is not null) cellParaStack.Push([]); break;
                    case WordTagKind.Paragraph: paraNumber++; paraStack.Push(new WordParaFrame(paraNumber, delDepth > 0)); break;
                    case WordTagKind.TextRun: textRunDepth++; break;
                }
            }
            else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.CDATA)
            {
                if (commentDepth >= 0 && textRunDepth > 0 && delDepth == 0 && paraStack.Count > 0)
                {
                    string val = reader.Value;
                    foreach (var pf in paraStack) pf.Text.Append(val);
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                if (commentDepth >= 0 && reader.Depth == commentDepth && reader.LocalName == "comment")
                {
                    result.Add((activeId!, items));
                    activeId = null;
                    commentDepth = -1;
                    ResetComment();
                    continue;
                }
                if (tagStack.Count == 0) continue;
                var kind = tagStack.Pop();
                switch (kind)
                {
                    case WordTagKind.DelOrMoveFrom: delDepth--; break;
                    case WordTagKind.TextRun: textRunDepth--; break;
                    case WordTagKind.Paragraph:
                    {
                        var pf = paraStack.Pop();
                        if (pf.Deleted) break;
                        string paraText = pf.Text.ToString().Trim();
                        if (tableStack.Count > 0 && tableStack.Peek().CurrentRow is { } row && cellParaStack.Count > 0)
                        {
                            row.FirstParaNumber ??= pf.Number;
                            row.HasNonDeletedPara = true;
                            cellParaStack.Peek().Add(paraText);
                        }
                        else if (!string.IsNullOrWhiteSpace(paraText))
                        {
                            items.Add(new WordParagraphItem(pf.Number, false, paraText, null));
                        }
                        break;
                    }
                    case WordTagKind.TableCell:
                        if (cellParaStack.Count > 0 && tableStack.Count > 0 && tableStack.Peek().CurrentRow is { } cRow)
                        {
                            var paras = cellParaStack.Pop();
                            cRow.Cells.Add(paras.Count == 0 ? string.Empty : paras.Count == 1 ? paras[0] : string.Join("\n", paras));
                        }
                        break;
                    case WordTagKind.TableRow:
                        if (tableStack.Count > 0 && tableStack.Peek().CurrentRow is { } rRow)
                        {
                            var tbl = tableStack.Peek();
                            tbl.Headers ??= rRow.Cells.ToArray();
                            if (rRow.HasNonDeletedPara && rRow.FirstParaNumber is int firstNum)
                            {
                                var (text, fields) = RowContext(tbl.Headers, rRow.Cells.ToArray());
                                if (!string.IsNullOrWhiteSpace(text))
                                    items.Add(new WordParagraphItem(firstNum, true, text, fields));
                            }
                            tbl.CurrentRow = null;
                        }
                        break;
                    case WordTagKind.Table:
                        if (tableStack.Count > 0) tableStack.Pop();
                        break;
                }
            }
        }
        return result;
    }

    private static void EmitWordItems(List<WordParagraphItem> items, string part, Collector output)
    {
        const int CoalesceThresholdParagraphs = 16;
        const int CoalescedChunkChars = 1200;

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

    // ==================== PPTX STREAMING EXTRACTOR ====================

    private static int? ExtractPptx(
        Dictionary<string, ZipArchiveEntry> entries,
        Dictionary<string, List<RelEntry>> relsByOwner,
        Func<ZipArchiveEntry, bool> isXmlPart,
        LenientXmlParser parseXml,
        Collector output)
    {
        var presTarget = FindRelTarget(relsByOwner, string.Empty, "/officeDocument");
        ZipArchiveEntry? presEntry = null;
        bool fallbackMode = presTarget is null || !entries.TryGetValue(presTarget, out presEntry) || !isXmlPart(presEntry);

        var slideEntries = new List<(string Path, ZipArchiveEntry? Entry)>();
        if (!fallbackMode)
        {
            var relIds = new List<string>();
            bool foundSldIdLst = false;
            try
            {
                parseXml(presEntry!, () => { relIds.Clear(); foundSldIdLst = false; }, (reader, readNext) =>
                {
                    while (readNext(reader))
                    {
                        if (reader.NodeType != XmlNodeType.Element) continue;
                        if (reader.LocalName == "sldIdLst") foundSldIdLst = true;
                        else if (foundSldIdLst && reader.LocalName == "sldId")
                            relIds.Add(reader.GetAttribute("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships")
                                ?? reader.GetAttribute("r:id") ?? string.Empty);
                    }
                });
                if (!foundSldIdLst) fallbackMode = true;
                else
                {
                    relsByOwner.TryGetValue(presTarget!, out var presRels);
                    var byId = presRels?.ToDictionary(r => r.Id, r => r, StringComparer.Ordinal)
                        ?? new Dictionary<string, RelEntry>(StringComparer.Ordinal);
                    foreach (var rid in relIds)
                    {
                        if (rid.Length > 0 && byId.TryGetValue(rid, out var rel) && entries.TryGetValue(rel.ResolvedTarget, out var sEntry))
                            slideEntries.Add((rel.ResolvedTarget, sEntry));
                        else
                            slideEntries.Add((string.Empty, null));
                    }
                }
            }
            catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException && !IsDtdXmlException(ex))
            {
                fallbackMode = true;
            }
        }

        if (fallbackMode)
        {
            static int SlideSortKey(string fullName)
            {
                var match = SlideXmlRegex().Match(Path.GetFileName(fullName));
                return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int num) ? num : int.MaxValue;
            }

            slideEntries.Clear();
            foreach (var entry in entries.Values
                .Where(e => e.FullName.StartsWith("ppt/slides/", StringComparison.OrdinalIgnoreCase)
                    && !e.FullName.StartsWith("ppt/slides/_rels/", StringComparison.OrdinalIgnoreCase)
                    && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => SlideSortKey(e.FullName))
                .ThenBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
            {
                slideEntries.Add((UnescapePath(entry.FullName), entry));
            }
            if (slideEntries.Count == 0)
                throw new InvalidDataException("PPTX has no presentation slides.");
        }

        int parsedSlides = 0;
        for (int i = 0; i < slideEntries.Count; i++)
        {
            output.Check();
            if (output.Full) break;
            int number = i + 1;
            var (slidePath, slideEntry) = slideEntries[i];
            if (slideEntry is null)
            {
                output.Omit("PPTX referenced a missing or corrupt slide part; remaining slides indexed.");
                continue;
            }

            List<string> shapeTexts = [];
            List<List<List<string>>> tables = [];
            try
            {
                parseXml(slideEntry, () => { shapeTexts.Clear(); tables.Clear(); }, (reader, readNext) =>
                {
                    ParseSlideXml(reader, readNext, shapeTexts, tables);
                });
                parsedSlides++;
            }
            catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException && !IsDtdXmlException(ex))
            {
                output.Omit("PPTX referenced a missing or corrupt slide part; remaining slides indexed.");
                continue;
            }

            EmitSlide(shapeTexts, tables, number, output);

            var notesPath = FindRelTarget(relsByOwner, slidePath, "/notesSlide")
                ?? (fallbackMode ? $"ppt/notesSlides/notesSlide{number}.xml" : null);
            if (notesPath is not null && entries.TryGetValue(notesPath, out var notesEntry))
            {
                try
                {
                    List<string> noteShapes = [];
                    parseXml(notesEntry, () => noteShapes.Clear(), (reader, readNext) =>
                    {
                        ParseNotesXml(reader, readNext, noteShapes);
                    });
                    EmitNotes(noteShapes, number, output);
                }
                catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException && !IsDtdXmlException(ex))
                {
                    output.Omit("PPTX contained an unreadable notes slide part; slide body indexed.");
                }
            }
        }

        if (fallbackMode)
        {
            if (parsedSlides == 0) throw new InvalidDataException("PPTX contained no readable slides.");
            output.Omit("Office package had missing or invalid optional parts; extracted directly from archive.");
        }
        return slideEntries.Count;
    }

    private static void ParseSlideXml(
        XmlReader reader,
        Func<XmlReader, bool> readNext,
        List<string> shapeTexts,
        List<List<List<string>>> tables)
    {
        int spDepth = -1;
        string? phType = null;
        var shapeParas = new List<string>();
        StringBuilder? currentPara = null;
        int aTextDepth = 0;

        int tblDepth = -1;
        List<List<string>>? currentTable = null;
        List<string>? currentRow = null;
        List<string>? cellParas = null;

        while (readNext(reader))
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                string local = reader.LocalName;
                if (spDepth < 0 && local == "sp" && !reader.IsEmptyElement)
                {
                    spDepth = reader.Depth;
                    phType = null;
                    shapeParas.Clear();
                    currentPara = null;
                    aTextDepth = 0;
                    continue;
                }
                if (spDepth >= 0)
                {
                    if (local == "ph") phType ??= reader.GetAttribute("type");
                    else if (local == "p" && currentPara is null)
                    {
                        if (reader.IsEmptyElement) shapeParas.Add(string.Empty);
                        else currentPara = new StringBuilder();
                    }
                    else if (local == "t" && currentPara is not null && !reader.IsEmptyElement) aTextDepth++;
                    continue;
                }

                if (tblDepth < 0 && local == "tbl" && !reader.IsEmptyElement)
                {
                    tblDepth = reader.Depth;
                    currentTable = [];
                    currentRow = null;
                    cellParas = null;
                    currentPara = null;
                    aTextDepth = 0;
                    continue;
                }
                if (tblDepth >= 0)
                {
                    if (local == "tr" && !reader.IsEmptyElement) currentRow = [];
                    else if (local == "tc" && currentRow is not null && !reader.IsEmptyElement) cellParas = [];
                    else if (local == "p" && cellParas is not null && currentPara is null)
                    {
                        if (reader.IsEmptyElement) cellParas.Add(string.Empty);
                        else currentPara = new StringBuilder();
                    }
                    else if (local == "t" && currentPara is not null && !reader.IsEmptyElement) aTextDepth++;
                }
            }
            else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.CDATA)
            {
                if (aTextDepth > 0 && currentPara is not null)
                    currentPara.Append(reader.Value);
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                string local = reader.LocalName;
                if (spDepth >= 0)
                {
                    if (local == "t" && aTextDepth > 0) aTextDepth--;
                    else if (local == "p" && currentPara is not null)
                    {
                        shapeParas.Add(currentPara.ToString());
                        currentPara = null;
                        aTextDepth = 0;
                    }
                    else if (local == "sp" && reader.Depth == spDepth)
                    {
                        var text = string.Join("\n", shapeParas).Trim();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            if (phType is "title" or "ctrTitle") text = "Title: " + text;
                            shapeTexts.Add(text);
                        }
                        spDepth = -1;
                        shapeParas.Clear();
                        currentPara = null;
                        aTextDepth = 0;
                    }
                }
                else if (tblDepth >= 0)
                {
                    if (local == "t" && aTextDepth > 0) aTextDepth--;
                    else if (local == "p" && currentPara is not null && cellParas is not null)
                    {
                        cellParas.Add(currentPara.ToString());
                        currentPara = null;
                        aTextDepth = 0;
                    }
                    else if (local == "tc" && cellParas is not null && currentRow is not null)
                    {
                        currentRow.Add(string.Join("\n", cellParas).Trim());
                        cellParas = null;
                    }
                    else if (local == "tr" && currentRow is not null && currentTable is not null)
                    {
                        currentTable.Add(currentRow);
                        currentRow = null;
                    }
                    else if (local == "tbl" && reader.Depth == tblDepth)
                    {
                        if (currentTable is { Count: > 0 }) tables.Add(currentTable);
                        tblDepth = -1;
                        currentTable = null;
                        currentRow = null;
                        cellParas = null;
                        currentPara = null;
                        aTextDepth = 0;
                    }
                }
            }
        }
    }

    private static void ParseNotesXml(XmlReader reader, Func<XmlReader, bool> readNext, List<string> noteShapes)
    {
        int spDepth = -1;
        string? phType = null;
        var shapeParas = new List<string>();
        StringBuilder? currentPara = null;
        int aTextDepth = 0;

        while (readNext(reader))
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                string local = reader.LocalName;
                if (spDepth < 0 && local == "sp" && !reader.IsEmptyElement)
                {
                    spDepth = reader.Depth;
                    phType = null;
                    shapeParas.Clear();
                    currentPara = null;
                    aTextDepth = 0;
                }
                else if (spDepth >= 0)
                {
                    if (local == "ph") phType ??= reader.GetAttribute("type");
                    else if (local == "p" && currentPara is null)
                    {
                        if (reader.IsEmptyElement) shapeParas.Add(string.Empty);
                        else currentPara = new StringBuilder();
                    }
                    else if (local == "t" && currentPara is not null && !reader.IsEmptyElement) aTextDepth++;
                }
            }
            else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.CDATA)
            {
                if (aTextDepth > 0 && currentPara is not null)
                    currentPara.Append(reader.Value);
            }
            else if (reader.NodeType == XmlNodeType.EndElement && spDepth >= 0)
            {
                string local = reader.LocalName;
                if (local == "t" && aTextDepth > 0) aTextDepth--;
                else if (local == "p" && currentPara is not null)
                {
                    shapeParas.Add(currentPara.ToString());
                    currentPara = null;
                    aTextDepth = 0;
                }
                else if (local == "sp" && reader.Depth == spDepth)
                {
                    if (phType is not ("sldNum" or "hdr" or "ftr" or "dt" or "sldImg"))
                    {
                        var text = string.Join("\n", shapeParas).Trim();
                        if (!string.IsNullOrWhiteSpace(text)) noteShapes.Add(text);
                    }
                    spDepth = -1;
                    shapeParas.Clear();
                    currentPara = null;
                    aTextDepth = 0;
                }
            }
        }
    }

    private static void EmitSlide(List<string> shapeTexts, List<List<List<string>>> tables, int number, Collector output)
    {
        var location = new SourceLocation("slide", Page: number);
        var bodyBuffer = new StringBuilder();
        void FlushSlideBody()
        {
            if (bodyBuffer.Length > 0)
            {
                output.Add(bodyBuffer.ToString(), new(location), "page", number);
                bodyBuffer.Clear();
            }
        }
        void AppendSlideBody(string chunk)
        {
            if (bodyBuffer.Length > 0 && bodyBuffer.Length + 1 + chunk.Length > 1200)
                FlushSlideBody();
            if (bodyBuffer.Length > 0) bodyBuffer.Append('\n');
            bodyBuffer.Append(chunk);
        }

        foreach (var text in shapeTexts)
            AppendSlideBody(text);
        FlushSlideBody();

        foreach (var table in tables)
        {
            var headers = table.Count > 0 ? table[0].ToArray() : [];
            foreach (var row in table)
            {
                var (text, fields) = RowContext(headers, row.ToArray());
                if (string.IsNullOrWhiteSpace(text)) continue;
                if (fields.Count > 0)
                {
                    FlushSlideBody();
                    output.Add(text, new(location, "body", fields), "page", number);
                }
                else
                {
                    AppendSlideBody(text);
                }
            }
        }
        FlushSlideBody();
    }

    private static void EmitNotes(List<string> noteShapes, int number, Collector output)
    {
        var location = new SourceLocation("slide", Page: number);
        var notesBuffer = new StringBuilder();
        void FlushSlideNotes()
        {
            if (notesBuffer.Length > 0)
            {
                output.Add(notesBuffer.ToString(), new(location, "notes"), "page", number);
                notesBuffer.Clear();
            }
        }
        foreach (var noteText in noteShapes)
        {
            if (notesBuffer.Length > 0 && notesBuffer.Length + 1 + noteText.Length > 1200)
                FlushSlideNotes();
            if (notesBuffer.Length > 0) notesBuffer.Append('\n');
            notesBuffer.Append(noteText);
        }
        FlushSlideNotes();
    }

    // ==================== XLSX STREAMING EXTRACTOR ====================

    private static int? ExtractXlsx(
        Dictionary<string, ZipArchiveEntry> entries,
        Dictionary<string, List<RelEntry>> relsByOwner,
        Func<ZipArchiveEntry, bool> isXmlPart,
        LenientXmlParser parseXml,
        Collector output)
    {
        var wbTarget = FindRelTarget(relsByOwner, string.Empty, "/officeDocument");
        ZipArchiveEntry? wbEntry = null;
        bool fallbackMode = wbTarget is null || !entries.TryGetValue(wbTarget, out wbEntry) || !isXmlPart(wbEntry);
        string effectiveWbPath = fallbackMode ? "xl/workbook.xml" : wbTarget!;

        var sstPath = FindRelTarget(relsByOwner, effectiveWbPath, "/sharedStrings")
            ?? (entries.ContainsKey("xl/sharedStrings.xml") ? "xl/sharedStrings.xml" : null);
        string[] strings = [];
        if (sstPath is not null && entries.TryGetValue(sstPath, out var sstEntry))
        {
            var sstList = new List<string>();
            try
            {
                parseXml(sstEntry, () => sstList.Clear(), (reader, readNext) =>
                {
                    int siDepth = -1;
                    var siText = new StringBuilder();
                    while (readNext(reader))
                    {
                        if (reader.NodeType == XmlNodeType.Element)
                        {
                            if (siDepth < 0 && reader.LocalName == "si")
                            {
                                if (reader.IsEmptyElement)
                                {
                                    if (sstList.Count >= 1_000_000)
                                    {
                                        output.Omit("XLSX shared string table exceeded 1,000,000 entries; later shared strings were omitted.");
                                        break;
                                    }
                                    sstList.Add(string.Empty);
                                }
                                else
                                {
                                    siDepth = reader.Depth;
                                    siText.Clear();
                                }
                            }
                        }
                        else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.CDATA)
                        {
                            if (siDepth >= 0) siText.Append(reader.Value);
                        }
                        else if (reader.NodeType == XmlNodeType.EndElement && siDepth >= 0 && reader.Depth == siDepth && reader.LocalName == "si")
                        {
                            if (sstList.Count >= 1_000_000)
                            {
                                output.Omit("XLSX shared string table exceeded 1,000,000 entries; later shared strings were omitted.");
                                siDepth = -1;
                                break;
                            }
                            sstList.Add(siText.ToString());
                            siDepth = -1;
                        }
                    }
                });
                strings = [.. sstList];
            }
            catch (InvalidDataException) { throw; }
            catch (Exception ex) when (ex is XmlException or InvalidOperationException && !IsDtdXmlException(ex))
            {
                output.Omit("XLSX shared string table was unreadable; cell text may be incomplete.");
            }
        }

        uint[]? cellFormatNumFmtIds = null;
        Dictionary<uint, string>? customNumFormats = null;
        var stylesPath = FindRelTarget(relsByOwner, effectiveWbPath, "/styles")
            ?? (entries.ContainsKey("xl/styles.xml") ? "xl/styles.xml" : null);
        if (stylesPath is not null && entries.TryGetValue(stylesPath, out var stylesEntry))
        {
            try
            {
                var fmtIds = new List<uint>();
                var customMap = new Dictionary<uint, string>();
                parseXml(stylesEntry, () => { fmtIds.Clear(); customMap.Clear(); }, (reader, readNext) =>
                {
                    int cellXfsDepth = -1, numFmtsDepth = -1;
                    while (readNext(reader))
                    {
                        if (reader.NodeType == XmlNodeType.Element)
                        {
                            string local = reader.LocalName;
                            if (cellXfsDepth < 0 && local == "cellXfs" && !reader.IsEmptyElement) cellXfsDepth = reader.Depth;
                            else if (numFmtsDepth < 0 && local == "numFmts" && !reader.IsEmptyElement) numFmtsDepth = reader.Depth;
                            else if (cellXfsDepth >= 0 && local == "xf" && reader.Depth == cellXfsDepth + 1)
                            {
                                var numFmtStr = reader.GetAttribute("numFmtId");
                                uint fid = uint.TryParse(numFmtStr, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
                                fmtIds.Add(fid);
                            }
                            else if (numFmtsDepth >= 0 && local == "numFmt" && reader.Depth == numFmtsDepth + 1)
                            {
                                if (uint.TryParse(reader.GetAttribute("numFmtId"), NumberStyles.None, CultureInfo.InvariantCulture, out var fmtId)
                                    && reader.GetAttribute("formatCode") is { } code && !customMap.ContainsKey(fmtId))
                                {
                                    customMap[fmtId] = code;
                                }
                            }
                        }
                        else if (reader.NodeType == XmlNodeType.EndElement)
                        {
                            if (cellXfsDepth >= 0 && reader.Depth == cellXfsDepth && reader.LocalName == "cellXfs") cellXfsDepth = -1;
                            if (numFmtsDepth >= 0 && reader.Depth == numFmtsDepth && reader.LocalName == "numFmts") numFmtsDepth = -1;
                        }
                    }
                });
                if (fmtIds.Count > 0) cellFormatNumFmtIds = [.. fmtIds];
                if (customMap.Count > 0) customNumFormats = customMap;
            }
            catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException && !IsDtdXmlException(ex))
            {
            }
        }

        bool date1904 = false;
        var sheetTargets = new List<(string? Name, ZipArchiveEntry? Entry, string? SkipOmitMessage)>();
        if (!fallbackMode)
        {
            var sheetsMeta = new List<(string? Name, string? State, string? RelId)>();
            try
            {
                parseXml(wbEntry!, () => { date1904 = false; sheetsMeta.Clear(); }, (reader, readNext) =>
                {
                    while (readNext(reader))
                    {
                        if (reader.NodeType != XmlNodeType.Element) continue;
                        if (reader.LocalName == "workbookPr")
                        {
                            var d1904 = reader.GetAttribute("date1904");
                            date1904 = d1904 is "1" or "true";
                        }
                        else if (reader.LocalName == "sheet")
                        {
                            var name = reader.GetAttribute("name");
                            var state = reader.GetAttribute("state");
                            var rid = reader.GetAttribute("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships")
                                ?? reader.GetAttribute("r:id");
                            sheetsMeta.Add((name, state, rid));
                        }
                    }
                });

                relsByOwner.TryGetValue(effectiveWbPath, out var wbRels);
                var byId = wbRels?.ToDictionary(r => r.Id, r => r, StringComparer.Ordinal)
                    ?? new Dictionary<string, RelEntry>(StringComparer.Ordinal);
                foreach (var (name, state, rid) in sheetsMeta)
                {
                    if (state is "hidden" or "veryHidden")
                    {
                        output.Omit("Hidden worksheets were not indexed.");
                        continue;
                    }
                    if (rid is null)
                    {
                        sheetTargets.Add((null, null, "XLSX contained a worksheet with missing relationship id; remaining sheets indexed."));
                        continue;
                    }
                    if (!byId.TryGetValue(rid, out var rel))
                    {
                        sheetTargets.Add((null, null, "XLSX referenced a missing or corrupt worksheet part; remaining sheets indexed."));
                        continue;
                    }
                    if (!rel.Type.EndsWith("/worksheet", StringComparison.OrdinalIgnoreCase))
                    {
                        sheetTargets.Add((null, null, "XLSX contained a non-worksheet sheet relationship; remaining sheets indexed."));
                        continue;
                    }
                    if (!entries.TryGetValue(rel.ResolvedTarget, out var sheetEntry))
                    {
                        sheetTargets.Add((null, null, "XLSX referenced a missing or corrupt worksheet part; remaining sheets indexed."));
                        continue;
                    }
                    if (name is null) throw new InvalidDataException("XLSX sheet has no name.");
                    sheetTargets.Add((name, sheetEntry, null));
                }
            }
            catch (InvalidDataException ex) when (ex.Message == "XLSX sheet has no name.") { throw; }
            catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException && !IsDtdXmlException(ex))
            {
                fallbackMode = true;
                sheetTargets.Clear();
            }
        }

        if (fallbackMode)
        {
            static int SheetSortKey(string fullName)
            {
                var match = SheetXmlRegex().Match(Path.GetFileName(fullName));
                return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int num) ? num : int.MaxValue;
            }
            foreach (var entry in entries.Values
                .Where(e => e.FullName.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase)
                    && !e.FullName.StartsWith("xl/worksheets/_rels/", StringComparison.OrdinalIgnoreCase)
                    && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => SheetSortKey(e.FullName))
                .ThenBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
            {
                sheetTargets.Add((Path.GetFileNameWithoutExtension(entry.FullName), entry, null));
            }
            if (sheetTargets.Count == 0)
                throw new InvalidDataException("XLSX workbook has no worksheets.");
        }

        int parsedSheets = 0;
        foreach (var (sheetName, sheetEntry, skipOmitMessage) in sheetTargets)
        {
            output.Check();
            if (output.Full) break;
            if (skipOmitMessage is not null)
            {
                output.Omit(skipOmitMessage);
                continue;
            }
            if (sheetEntry is null)
            {
                output.Omit("XLSX referenced a missing or corrupt worksheet part; remaining sheets indexed.");
                continue;
            }

            if (fallbackMode)
            {
                try
                {
                    ParseAndEmitWorksheet(sheetEntry, sheetName ?? "Sheet", parseXml, cellFormatNumFmtIds, customNumFormats, strings, date1904, output);
                    parsedSheets++;
                }
                catch (XmlException ex) when (!IsDtdXmlException(ex))
                {
                    output.Omit("XLSX referenced a missing or corrupt worksheet part; remaining sheets indexed.");
                }
            }
            else
            {
                ParseAndEmitWorksheet(sheetEntry, sheetName!, parseXml, cellFormatNumFmtIds, customNumFormats, strings, date1904, output);
                parsedSheets++;
            }
        }

        if (fallbackMode)
        {
            if (parsedSheets == 0) throw new InvalidDataException("XLSX contained no readable worksheets.");
            output.Omit("Office package had missing or invalid optional parts; extracted directly from archive.");
        }
        return null;
    }

    private static void ParseAndEmitWorksheet(
        ZipArchiveEntry sheetEntry,
        string name,
        LenientXmlParser parseXml,
        uint[]? cellFormatNumFmtIds,
        Dictionary<uint, string>? customNumFormats,
        string[] strings,
        bool date1904,
        Collector output)
    {
        var parsedRows = new List<(int RowIndex, bool Hidden, List<(int Col, string Text, bool FormulaNoCache, bool HasFormula)> Cells)>();
        bool sawWorksheet = false;

        parseXml(sheetEntry, () => { parsedRows.Clear(); sawWorksheet = false; }, (reader, readNext) =>
        {
            int inferredRow = 0;
            int rowDepth = -1;
            int currentRowIndex = 0;
            int currentDeclaredRowIndex = 0;
            bool currentRowHidden = false;
            int currentCol = 0;
            HashSet<int> seenCols = [];
            List<(int Col, string Text, bool FormulaNoCache, bool HasFormula)>? rowCells = null;

            int cellDepth = -1;
            string? cellRef = null, cellType = null, cellStyleStr = null;
            bool cellHasFormula = false, cellHasValue = false;
            var rawSb = new StringBuilder();
            var inlineSb = new StringBuilder();
            int inVDepth = -1, inIsDepth = -1;

            void FinishCell()
            {
                int col;
                if (cellRef is not null)
                {
                    if (!TryParseCellRef(cellRef.AsSpan(), currentRowIndex, out col)
                        && (currentDeclaredRowIndex == currentRowIndex || !TryParseCellRef(cellRef.AsSpan(), currentDeclaredRowIndex, out col)))
                        throw new InvalidDataException("XLSX cell reference disagrees with its row.");
                    currentCol = col;
                }
                else
                {
                    currentCol++;
                    col = currentCol;
                }
                if (col > 16384 || !seenCols.Add(col))
                    throw new InvalidDataException("Invalid/duplicate XLSX column.");

                if (cellHasFormula && !cellHasValue)
                {
                    rowCells!.Add((col, string.Empty, true, true));
                    return;
                }

                uint styleIdx = uint.TryParse(cellStyleStr, NumberStyles.None, CultureInfo.InvariantCulture, out var st) ? st : 0;
                string value = FormatCellText(
                    cellType,
                    styleIdx,
                    cellHasValue ? rawSb.ToString() : string.Empty,
                    inlineSb.ToString(),
                    cellFormatNumFmtIds,
                    customNumFormats,
                    strings,
                    date1904,
                    out string? omitReason);
                if (omitReason is not null)
                    rowCells!.Add((col, value, false, cellHasFormula)); // Handle serial60 / invalid range / cache notice outside buffer reset
                else if (value.Length > 0 || cellHasFormula)
                    rowCells!.Add((col, value, false, cellHasFormula));
            }

            while (readNext(reader))
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    string local = reader.LocalName;
                    if (!sawWorksheet && local == "worksheet") sawWorksheet = true;
                    if (rowDepth < 0 && local == "row")
                    {
                        var rAttr = reader.GetAttribute("r");
                        int declaredRowIndex = rAttr is not null
                            ? checked((int)uint.Parse(rAttr, NumberStyles.None, CultureInfo.InvariantCulture))
                            : checked(inferredRow + 1);
                        int rowIndex = declaredRowIndex;
                        if (rowIndex <= inferredRow)
                        {
                            output.Omit("Worksheet contained duplicate or out-of-order row indices; sequential fallback indices were used.");
                            rowIndex = checked(inferredRow + 1);
                        }
                        inferredRow = rowIndex;
                        if (rowIndex is < 1 or > 1048576) throw new InvalidDataException("Invalid XLSX row index.");

                        var hiddenAttr = reader.GetAttribute("hidden");
                        bool hidden = hiddenAttr is "1" or "true";
                        if (reader.IsEmptyElement)
                        {
                            if (hidden) parsedRows.Add((rowIndex, true, []));
                        }
                        else
                        {
                            rowDepth = reader.Depth;
                            currentRowIndex = rowIndex;
                            currentDeclaredRowIndex = declaredRowIndex;
                            currentRowHidden = hidden;
                            currentCol = 0;
                            seenCols.Clear();
                            rowCells = [];
                        }
                        continue;
                    }
                    if (rowDepth >= 0 && cellDepth < 0 && local == "c")
                    {
                        cellRef = reader.GetAttribute("r");
                        cellType = reader.GetAttribute("t");
                        cellStyleStr = reader.GetAttribute("s");
                        cellHasFormula = false;
                        cellHasValue = false;
                        rawSb.Clear();
                        inlineSb.Clear();
                        inVDepth = -1;
                        inIsDepth = -1;
                        if (reader.IsEmptyElement)
                        {
                            FinishCell();
                        }
                        else
                        {
                            cellDepth = reader.Depth;
                        }
                        continue;
                    }
                    if (cellDepth >= 0)
                    {
                        if (local == "f") cellHasFormula = true;
                        else if (local == "v")
                        {
                            cellHasValue = true;
                            if (!reader.IsEmptyElement) inVDepth = reader.Depth;
                        }
                        else if (local == "is" && !reader.IsEmptyElement)
                        {
                            inIsDepth = reader.Depth;
                        }
                    }
                }
                else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.CDATA)
                {
                    if (inVDepth >= 0) rawSb.Append(reader.Value);
                    else if (inIsDepth >= 0) inlineSb.Append(reader.Value);
                }
                else if (reader.NodeType == XmlNodeType.EndElement)
                {
                    string local = reader.LocalName;
                    if (cellDepth >= 0)
                    {
                        if (inVDepth >= 0 && reader.Depth == inVDepth && local == "v") inVDepth = -1;
                        else if (inIsDepth >= 0 && reader.Depth == inIsDepth && local == "is") inIsDepth = -1;
                        else if (reader.Depth == cellDepth && local == "c")
                        {
                            FinishCell();
                            cellDepth = -1;
                        }
                    }
                    else if (rowDepth >= 0 && reader.Depth == rowDepth && local == "row")
                    {
                        parsedRows.Add((currentRowIndex, currentRowHidden, rowCells!));
                        rowDepth = -1;
                        rowCells = null;
                    }
                }
            }
        });

        if (!sawWorksheet)
            throw new InvalidDataException("XLSX worksheet has no XML root.");

        // Emit rows in exact original Collector contract.
        Dictionary<int, string> headers = [];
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

        foreach (var (rowIndex, hidden, rawCells) in parsedRows)
        {
            output.Check();
            if (output.Full) break;
            if (hidden) { output.Omit("Hidden rows were not indexed."); continue; }

            var cells = new SortedDictionary<int, string>();
            foreach (var (col, val, formulaNoCache, hasFormula) in rawCells)
            {
                if (formulaNoCache) { output.Omit("Formula has no cached value; formulas were not evaluated."); continue; }
                if (hasFormula) output.Omit("Formula values are saved caches, not recalculated.");
                if (val == "__OOB_SST__") { output.Omit("XLSX contained an out-of-range shared-string index; cell omitted."); continue; }
                if (val.StartsWith("__SERIAL60__:", StringComparison.Ordinal))
                {
                    output.Omit("Excel serial60 is a nonexistent calendar date; raw cache retained.");
                    var rawVal = val["__SERIAL60__:".Length..];
                    if (rawVal.Length > 0) cells[col] = rawVal;
                    continue;
                }
                if (val.StartsWith("__BADDATE__:", StringComparison.Ordinal))
                {
                    output.Omit("Invalid Excel date cache retained as raw value.");
                    var rawVal = val["__BADDATE__:".Length..];
                    if (rawVal.Length > 0) cells[col] = rawVal;
                    continue;
                }
                if (val.Length != 0) cells[col] = val;
            }
            if (cells.Count == 0) continue;
            if (headers.Count == 0 && cells.Values.Any(value => DocumentSearchQuery.HeaderField(value) is not null))
                headers = new(cells);
            var labels = cells.Keys.Select(c => headers.GetValueOrDefault(c, ColumnName(c))).ToArray();
            var (text, fields) = RowContext(labels, cells.Values.ToArray());
            int firstCol = cells.Keys.First();
            int lastCol = cells.Keys.Last();
            if (fieldedRowsEmitted < MaxIndividualFieldedRowsPerSheet && (fields.Count > 0 || DocumentSearchQuery.FieldsFromText(text).Count > 0))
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

    private static string FormatCellText(
        string? dataType,
        uint style,
        string raw,
        string inlineStr,
        uint[]? cellFormatNumFmtIds,
        Dictionary<uint, string>? customNumFormats,
        string[] strings,
        bool date1904,
        out string? omitToken)
    {
        omitToken = null;
        if (dataType == "s")
        {
            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index < 0 || index >= strings.Length)
            {
                omitToken = "__OOB_SST__";
                return "__OOB_SST__";
            }
            return strings[index];
        }
        if (dataType == "inlineStr") return inlineStr;
        if (dataType == "b") return raw switch { "0" => "false", "1" => "true", _ => throw new InvalidDataException("Invalid XLSX Boolean.") };
        if (dataType is not null && dataType != "n") return raw;
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number)) return raw;
        uint formatId = cellFormatNumFmtIds is not null && style < (uint)cellFormatNumFmtIds.Length
            ? cellFormatNumFmtIds[(int)style]
            : 0;
        var custom = customNumFormats is not null && customNumFormats.TryGetValue(formatId, out var code) ? code : "";
        if (ZeroPadFormatRegex().IsMatch(custom) && number >= 0 && number == Math.Truncate(number))
            return number.ToString(custom, CultureInfo.InvariantCulture);
        var unquoted = FormatQuoteBracketEscapeRegex().Replace(custom, "");
        bool calendar = formatId is >= 14 and <= 22 || CalendarFormatRegex().IsMatch(unquoted);
        if (!calendar) return raw;
        if (!date1904 && number >= 60 && number < 61)
        {
            omitToken = "serial60";
            return "__SERIAL60__:" + raw;
        }
        try
        {
            return DateTime.FromOADate(number + (date1904 ? 1462 : number is >= 1 and < 60 ? 1 : 0))
                .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        catch (ArgumentException)
        {
            omitToken = "baddate";
            return "__BADDATE__:" + raw;
        }
    }

    [GeneratedRegex(@"[\x01-\x08\x0B\x0C\x0E-\x1F]|&#(?:x0*(?:[1-8BbCcEeFf]|1[0-9A-Fa-f])|0*(?:[1-8]|1[124-9]|2[0-9]|3[01]));", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex InvalidXmlControlOrCharRefRegex();
    [GeneratedRegex(@"^slide(\d+)\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SlideXmlRegex();
    [GeneratedRegex(@"^sheet(\d+)\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SheetXmlRegex();
    [GeneratedRegex(@"^0{2,20}$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ZeroPadFormatRegex();
    [GeneratedRegex("\"[^\"]*\"|\\[[^\\]]*\\]|\\\\.", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex FormatQuoteBracketEscapeRegex();
    [GeneratedRegex(@"y{2,4}|d{2,4}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CalendarFormatRegex();
    private static readonly Regex InvalidXmlControlOrCharRef = InvalidXmlControlOrCharRefRegex();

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

    private static bool TryParseCellRef(ReadOnlySpan<char> reference, int expectedRow, out int column)
    {
        column = 0;
        int i = 0;
        while (i < reference.Length && reference[i] is >= 'A' and <= 'Z')
        {
            if (i >= 3) return false;
            column = column * 26 + (reference[i] - 'A' + 1);
            i++;
        }
        if (i == 0 || i == reference.Length || reference.Length - i > 7) return false;
        if (reference[i] is < '1' or > '9') return false;
        int row = 0;
        for (; i < reference.Length; i++)
        {
            char c = reference[i];
            if (c is < '0' or > '9') return false;
            row = row * 10 + (c - '0');
        }
        return row == expectedRow;
    }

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
            var name = DocumentSearchQuery.HeaderField(label);
            if (name is not null && values[i].Length <= 256) fields.Add(new(name, values[i]));
        }
        return (string.Join(" | ", text), fields);
    }

    private static bool TryRecoverDamagedZipPackage(
        Stream sourceStream,
        string extension,
        out MemoryStream? repairedZip,
        out int recoveredXmlCount,
        CancellationToken token)
    {
        repairedZip = null;
        recoveredXmlCount = 0;

        const long MaxRecoverySourceBytes = 256L << 20;
        const int MaxRecoveredPartBytes = 32 << 20;
        const long MaxTotalRecoveredBytes = 128L << 20;
        if (sourceStream.Length <= 30 || sourceStream.Length > MaxRecoverySourceBytes)
            return false;

        int sourceLen = checked((int)sourceStream.Length);
        byte[] raw = GC.AllocateUninitializedArray<byte>(sourceLen);
        int readTotal = 0;
        while (readTotal < sourceLen)
        {
            token.ThrowIfCancellationRequested();
            int n = sourceStream.Read(raw, readTotal, sourceLen - readTotal);
            if (n <= 0) break;
            readTotal += n;
        }
        if (readTotal <= 30) return false;

        ReadOnlySpan<byte> lfhSig = [0x50, 0x4B, 0x03, 0x04];
        var recoveredParts = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        long totalRecoveredBytes = 0;
        long totalDecompressedAttemptBytes = 0;
        const long MaxTotalDecompressedAttemptBytes = 64L << 20;
        const int MaxRecoveryAttempts = 256;
        int recoveryAttempts = 0;
        int headersVisited = 0;
        int searchPos = 0;

        while (searchPos + 30 <= readTotal && headersVisited < 10_000)
        {
            token.ThrowIfCancellationRequested();
            int rel = raw.AsSpan(searchPos, readTotal - searchPos).IndexOf(lfhSig);
            if (rel < 0) break;
            int idx = searchPos + rel;
            searchPos = idx + 4;
            if (idx + 30 > readTotal) break;

            headersVisited++;
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(idx + 6, 2));
            ushort method = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(idx + 8, 2));
            uint compSize = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(idx + 18, 4));
            ushort fnLen = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(idx + 26, 2));
            ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(idx + 28, 2));

            int fnStart = idx + 30;
            int dataStart = fnStart + fnLen + extraLen;
            if (fnLen is 0 or > 512 || dataStart > readTotal) continue;

            string entryName;
            try { entryName = Encoding.UTF8.GetString(raw, fnStart, fnLen); }
            catch { continue; }

            if (entryName.EndsWith('/') || entryName.Length > 1024
                || entryName.Split('/').Contains("..") || entryName.Contains('\\') || entryName.StartsWith('/')
                || entryName.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (recoveredParts.ContainsKey(entryName) || !IsRecoverableOfficeXmlPath(entryName))
                continue;
            if (method is not 0 and not 8 || (flags & 0x0001) != 0) // Skip encrypted or unsupported compression
                continue;

            int compressedSliceLen;
            bool hasDeclaredSize = compSize > 0 && (flags & 0x0008) == 0;
            if (hasDeclaredSize)
            {
                if (compSize > MaxRecoverySourceBytes || dataStart + (long)compSize > readTotal)
                {
                    if (method != 8) continue;
                    compressedSliceLen = Math.Min(readTotal - dataStart, MaxRecoveredPartBytes);
                }
                else
                {
                    compressedSliceLen = (int)compSize;
                }
            }
            else
            {
                if (method != 8) continue;
                compressedSliceLen = Math.Min(readTotal - dataStart, MaxRecoveredPartBytes);
            }
            if (compressedSliceLen <= 0) continue;

            if (++recoveryAttempts > MaxRecoveryAttempts)
                break;
            byte[]? xmlBytes = TryDecompressXmlEntry(raw, dataStart, compressedSliceLen, method, MaxRecoveredPartBytes, token);
            if (xmlBytes is null || xmlBytes.Length == 0)
                continue;
            totalDecompressedAttemptBytes += xmlBytes.Length;
            if (totalDecompressedAttemptBytes > MaxTotalDecompressedAttemptBytes)
                break;
            if (!IsWellFormedRecoverableXml(xmlBytes, token))
                continue;
            if (totalRecoveredBytes + xmlBytes.Length > MaxTotalRecoveredBytes)
                break;

            recoveredParts[entryName] = xmlBytes;
            totalRecoveredBytes += xmlBytes.Length;
        }

        int contentCount = recoveredParts.Keys.Count(IsContentXmlPart);
        if (contentCount == 0)
            return false;

        recoveredXmlCount = recoveredParts.Count;
        SynthesizeMissingControlParts(extension, recoveredParts);

        var ms = new MemoryStream();
        using (var outZip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var kv in recoveredParts.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var entry = outZip.CreateEntry(kv.Key, CompressionLevel.NoCompression);
                using var es = entry.Open();
                es.Write(kv.Value, 0, kv.Value.Length);
            }
        }
        ms.Position = 0;
        repairedZip = ms;
        return true;
    }

    private static bool IsRecoverableOfficeXmlPath(string entryName)
    {
        if (entryName.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase)
            || entryName.Equals("_rels/.rels", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!entryName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
            && !entryName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
            return false;
        return entryName.StartsWith("word/", StringComparison.OrdinalIgnoreCase)
            || entryName.StartsWith("ppt/slides/", StringComparison.OrdinalIgnoreCase)
            || entryName.StartsWith("ppt/notesSlides/", StringComparison.OrdinalIgnoreCase)
            || entryName.Equals("ppt/presentation.xml", StringComparison.OrdinalIgnoreCase)
            || entryName.Equals("ppt/_rels/presentation.xml.rels", StringComparison.OrdinalIgnoreCase)
            || entryName.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase)
            || entryName.Equals("xl/workbook.xml", StringComparison.OrdinalIgnoreCase)
            || entryName.Equals("xl/_rels/workbook.xml.rels", StringComparison.OrdinalIgnoreCase)
            || entryName.Equals("xl/sharedStrings.xml", StringComparison.OrdinalIgnoreCase)
            || entryName.Equals("xl/styles.xml", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsContentXmlPart(string entryName) =>
        entryName.Equals("word/document.xml", StringComparison.OrdinalIgnoreCase)
        || entryName.Equals("word/header1.xml", StringComparison.OrdinalIgnoreCase)
        || (entryName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && entryName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
        || (entryName.StartsWith("ppt/notesSlides/notesSlide", StringComparison.OrdinalIgnoreCase) && entryName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
        || (entryName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && entryName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
        || entryName.Equals("xl/sharedStrings.xml", StringComparison.OrdinalIgnoreCase);

    private static byte[]? TryDecompressXmlEntry(
        byte[] source,
        int offset,
        int sliceLen,
        ushort method,
        int maxOutputBytes,
        CancellationToken token)
    {
        if (method == 0)
        {
            if (sliceLen > maxOutputBytes) return null;
            var copy = new byte[sliceLen];
            Buffer.BlockCopy(source, offset, copy, 0, sliceLen);
            return copy;
        }

        try
        {
            using var inMs = new MemoryStream(source, offset, sliceLen, writable: false);
            using var deflate = new DeflateStream(inMs, CompressionMode.Decompress, leaveOpen: true);
            using var outMs = new MemoryStream();
            var buf = ArrayPool<byte>.Shared.Rent(16384);
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    int read = deflate.Read(buf, 0, buf.Length);
                    if (read <= 0) break;
                    if (outMs.Length + read > maxOutputBytes) return null;
                    outMs.Write(buf, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
            return outMs.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or EndOfStreamException)
        {
            return null;
        }
    }

    private static bool IsWellFormedRecoverableXml(byte[] xmlBytes, CancellationToken token)
    {
        try
        {
            using var ms = new MemoryStream(xmlBytes, writable: false);
            using var scrubbed = new XmlControlScrubStream(ms);
            using var reader = XmlReader.Create(scrubbed, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxXmlPartBytes,
                CheckCharacters = false
            });
            int elems = 0;
            int nodes = 0;
            const int MaxRecoverableNodes = 500_000;
            while (reader.Read())
            {
                if ((++nodes & 1023) == 0) token.ThrowIfCancellationRequested();
                if (nodes > MaxRecoverableNodes) return false;
                if (reader.Depth > 128) return false;
                if (reader.NodeType == XmlNodeType.Element) elems++;
            }
            return elems > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException or DecoderFallbackException)
        {
            return false;
        }
    }

    private static void SynthesizeMissingControlParts(string extension, Dictionary<string, byte[]> parts)
    {
        if (!parts.ContainsKey("[Content_Types].xml"))
        {
            parts["[Content_Types].xml"] = Encoding.UTF8.GetBytes(
                """<?xml version="1.0" encoding="UTF-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/></Types>""");
        }

        string mainTarget = extension switch
        {
            "docx" => "word/document.xml",
            "pptx" => "ppt/presentation.xml",
            "xlsx" => "xl/workbook.xml",
            _ => string.Empty
        };

        if (!string.IsNullOrEmpty(mainTarget) && !parts.ContainsKey("_rels/.rels"))
        {
            parts["_rels/.rels"] = Encoding.UTF8.GetBytes(
                $"""<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="{mainTarget}"/></Relationships>""");
        }

        if (extension == "pptx")
        {
            var slideKeys = parts.Keys
                .Where(k => k.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && k.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .Select(k => (Key: k, Num: SlideXmlRegex().Match(Path.GetFileName(k)) is { Success: true } m && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : int.MaxValue))
                .OrderBy(x => x.Num).ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (!parts.ContainsKey("ppt/presentation.xml") || !parts.ContainsKey("ppt/_rels/presentation.xml.rels"))
            {
                var presSb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8"?><p:presentation xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><p:sldIdLst>""");
                var relsSb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""");
                for (int i = 0; i < slideKeys.Count; i++)
                {
                    string rid = $"rId{i + 1}";
                    uint sldId = (uint)(256 + i);
                    string target = System.Security.SecurityElement.Escape(
                        slideKeys[i].Key.StartsWith("ppt/", StringComparison.OrdinalIgnoreCase)
                            ? slideKeys[i].Key[4..]
                            : "/" + slideKeys[i].Key) ?? string.Empty;
                    presSb.Append($"""<p:sldId id="{sldId}" r:id="{rid}"/>""");
                    relsSb.Append($"""<Relationship Id="{rid}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide" Target="{target}"/>""");
                }
                presSb.Append("</p:sldIdLst></p:presentation>");
                relsSb.Append("</Relationships>");
                parts.TryAdd("ppt/presentation.xml", Encoding.UTF8.GetBytes(presSb.ToString()));
                parts.TryAdd("ppt/_rels/presentation.xml.rels", Encoding.UTF8.GetBytes(relsSb.ToString()));
            }

            foreach (var s in slideKeys)
            {
                if (s.Num == int.MaxValue) continue;
                string notesPath = $"ppt/notesSlides/notesSlide{s.Num}.xml";
                string slideRels = $"ppt/slides/_rels/slide{s.Num}.xml.rels";
                if (parts.ContainsKey(notesPath) && !parts.ContainsKey(slideRels))
                {
                    parts[slideRels] = Encoding.UTF8.GetBytes(
                        $"""<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/notesSlide" Target="../notesSlides/notesSlide{s.Num}.xml"/></Relationships>""");
                }
            }
        }
        else if (extension == "xlsx")
        {
            if (!parts.ContainsKey("xl/workbook.xml") || !parts.ContainsKey("xl/_rels/workbook.xml.rels"))
            {
                var sheetKeys = parts.Keys
                    .Where(k => k.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && k.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                    .Select(k => (Key: k, Num: SheetXmlRegex().Match(Path.GetFileName(k)) is { Success: true } m && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : int.MaxValue))
                    .OrderBy(x => x.Num).ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var wbSb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>""");
                var relsSb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""");
                for (int i = 0; i < sheetKeys.Count; i++)
                {
                    string rid = $"rId{i + 1}";
                    string target = System.Security.SecurityElement.Escape(
                        sheetKeys[i].Key.StartsWith("xl/", StringComparison.OrdinalIgnoreCase)
                            ? sheetKeys[i].Key[3..]
                            : "/" + sheetKeys[i].Key) ?? string.Empty;
                    wbSb.Append($"""<sheet name="Sheet{i + 1}" sheetId="{i + 1}" r:id="{rid}"/>""");
                    relsSb.Append($"""<Relationship Id="{rid}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="{target}"/>""");
                }
                wbSb.Append("</sheets></workbook>");
                relsSb.Append("</Relationships>");
                parts.TryAdd("xl/workbook.xml", Encoding.UTF8.GetBytes(wbSb.ToString()));
                parts.TryAdd("xl/_rels/workbook.xml.rels", Encoding.UTF8.GetBytes(relsSb.ToString()));
            }
        }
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
