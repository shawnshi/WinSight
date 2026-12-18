using System.Text.Json;
using System.Text.Json.Nodes;
using WinSight.Core;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Media;
using WinSight.Infrastructure.Search;
using WinSight.Shared;

namespace WinSight.Infrastructure.Indexing;

internal sealed class NativeDocumentEmbeddingException(Exception cause) : IOException("PDF page embedding dependency failed; run stopped.", cause);

internal sealed class NativeDocumentPages
{
    private readonly NativeMediaProcessClient? client;
    private readonly IIndexRepository? repository;
    private readonly bool scanOnlyVisualMode;
    private readonly bool pdfPigFallbackOnly;
    internal const int MinNativeTextCharsPerPage = 80;
    internal const int MaxSmartVisualPages = 4;
    internal const int MaxPages = 32;
    internal const int MaxEdge = 1600;

    internal bool IsFallbackOnly => pdfPigFallbackOnly;

    internal NativeDocumentPages(NativeMediaProcessClient? client) : this(client, scanOnlyVisualMode: false, pdfPigFallbackOnly: false, repository: null) { }

    internal NativeDocumentPages(NativeMediaProcessClient? client, bool scanOnlyVisualMode, bool pdfPigFallbackOnly = false, IIndexRepository? repository = null)
    {
        this.client = client;
        this.scanOnlyVisualMode = scanOnlyVisualMode;
        this.pdfPigFallbackOnly = pdfPigFallbackOnly;
        this.repository = repository;
    }

    internal static bool NeedsPdfPigFallback(string? info)
    {
        if (string.IsNullOrWhiteSpace(info)) return false;
        try
        {
            using var doc = JsonDocument.Parse(info);
            return doc.RootElement.TryGetProperty("pdfpig_fallback", out var value) && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static string Revision => $"pdf-page-visual-ocr-v1:{OcrIdentity.ExtractionRevision}:pages{MaxPages}:edge{MaxEdge}";
    internal static bool IsCurrent(string? info)
    {
        if (info is null) return false;
        using var doc = JsonDocument.Parse(info);
        return doc.RootElement.TryGetProperty("native_document_revision", out var value) && value.GetString() == Revision;
    }
    internal static bool IsStablePolicyPartial(string? info)
    {
        if (!IsCurrent(info)) return false;
        using var doc = JsonDocument.Parse(info!);
        var root = doc.RootElement;
        return root.TryGetProperty("native_document_policy_limited", out var value) && value.ValueKind == JsonValueKind.True
            && root.TryGetProperty("pages", out var pages) && pages.GetInt32() > MaxPages
            && ((root.TryGetProperty("native_document_visual_pages", out var visual) && visual.GetInt32() == MaxPages)
                || (root.TryGetProperty("native_document_handled_pages", out var handled) && handled.GetInt32() == MaxPages))
            && root.TryGetProperty("native_document_coverage_complete", out var complete) && complete.ValueKind == JsonValueKind.False;
    }
    internal Task<ExtractionResult> AppendAsync(string path, string title, ExtractionResult textResult,
        IEmbeddingService? embeddings, EmbeddingInfo? info, CancellationToken caller) =>
        AppendAsync(path, title, textResult, embeddings, info, caller, sourceSha256: null, bypassCacheRead: false);

    internal async Task<ExtractionResult> AppendAsync(string path, string title, ExtractionResult textResult,
        IEmbeddingService? embeddings, EmbeddingInfo? info, CancellationToken caller,
        byte[]? sourceSha256, bool bypassCacheRead)
    {
        if (textResult.Info is null) throw new InvalidDataException("PDF text metadata is missing.");
        var metadata = JsonNode.Parse(textResult.Info)!.AsObject();
        int pages = metadata["pages"]?.GetValue<int>() ?? throw new InvalidDataException("PDF text page count is missing.");
        if (pages <= 0) throw new InvalidDataException("PDF page count is invalid.");
        if (textResult.Segments.Any(s => s.Excerpt?.Contains("PRIVATE KEY-----", StringComparison.Ordinal) == true))
            return new([], "skipped", "PDF text contains private-key material; content was not indexed.");
        var rasterPages = metadata["raster_pages"]?.AsArray().Select(p => p!.GetValue<int>()).ToHashSet() ?? [];
        bool pdfPigFallback = metadata["pdfpig_fallback"]?.GetValue<bool>() == true;
        if (pdfPigFallbackOnly && !pdfPigFallback)
            return textResult;
        bool textLimited = metadata["text_limits_reached"]?.GetValue<bool>() == true;
        bool textSampledForBackfill = textResult.Detail is { } textDetail
            && (textDetail.Contains(FilePolicy.SampledInlineBackfillDetail, StringComparison.Ordinal)
                || textDetail.Contains(FilePolicy.Legacy16SampledInlineBackfillDetail, StringComparison.Ordinal)
                || textDetail.Contains(FilePolicy.LegacySampledInlineBackfillDetail, StringComparison.Ordinal));
        var segments = textResult.Segments.ToList();
        var pageBodyLength = new Dictionary<int, int>();
        foreach (var seg in segments)
        {
            if (seg.Source?.Location.Type == "pdf-page" && seg.Source.Location.Page is int pg)
                pageBodyLength[pg] = pageBodyLength.GetValueOrDefault(pg) + (seg.Excerpt?.Length ?? 0);
        }

        int targetPages = Math.Min(pages, MaxPages);
        bool anyPageNeedsRender = !scanOnlyVisualMode || Enumerable.Range(1, targetPages).Any(p => pageBodyLength.GetValueOrDefault(p) < MinNativeTextCharsPerPage);
        var problems = new List<string>();
        bool transientFailure = false;
        bool visualCapSkipped = false;
        bool ocrSampledForBackfill = false;
        int visualPages = 0, ocrPages = 0, handledPages = 0;

        if (!anyPageNeedsRender)
        {
            handledPages = targetPages;
        }
        else if (client is null || embeddings is null || info is null || !info.Capabilities.Contains("image", StringComparer.OrdinalIgnoreCase))
        {
            problems.Add("Native PDF visual/OCR coverage unavailable: helper or image embedding capability missing.");
        }
        else
        {
            const int PageBatchSize = 4;
            const int TextEmbedBatchSize = 32;
            long currentChars = segments.Sum(s => (long)(s.Excerpt?.Length ?? 0));
            int smartVisualQueued = 0;
            int remainingOcrEmbedBudget = scanOnlyVisualMode ? FilePolicy.InlineEmbeddingCap : int.MaxValue;
            var pendingPages = new List<(NativePdfPageLease? Page, int Number, SourceLocation Location, SearchField[] PageFields, IReadOnlyList<OcrTextRegion> Regions, List<IndexSegment> OcrChunks, bool NeedVisual)>(PageBatchSize);

            async Task FlushBatchAsync(CancellationToken batchToken)
            {
                if (pendingPages.Count == 0) return;
                try
                {
                    var visualBatch = pendingPages.Where(p => p.NeedVisual && p.Page is not null).ToList();
                    if (visualBatch.Count > 0)
                    {
                        var visualInputs = visualBatch.Select(p => new EmbeddingInput("image", p.Page!.ArtifactPath, 280)).ToArray();
                        var visualResults = await EmbedBatchAsync(visualInputs, visualBatch, embeddings, batchToken).ConfigureAwait(false);
                        for (int i = 0; i < visualBatch.Count; i++)
                        {
                            var p = visualBatch[i];
                            var vec = TryExtractValidVector(visualResults, i);
                            if (vec is not null)
                            {
                                if (segments.Count < ContentExtractor.MaxSegments)
                                {
                                    segments.Add(new IndexSegment("page", "image", p.Number, p.Number, null, vec,
                                        Source: new(p.Location, "page-visual", p.PageFields, p.Regions)));
                                    visualPages++;
                                    handledPages++;
                                }
                                else
                                {
                                    problems.Add("PDF combined segment bound reached.");
                                }
                            }
                            else
                            {
                                problems.Add($"Page{p.Number}: visual embedding failed.");
                                transientFailure = true;
                            }
                        }
                    }

                    var ocrToCommit = new List<(int Number, SourceLocation Location, SearchField[] PageFields, IReadOnlyList<OcrTextRegion> Regions, IndexSegment Chunk)>();
                    bool boundReached = false;
                    foreach (var p in pendingPages)
                    {
                        if (boundReached) break;
                        foreach (var chunk in p.OcrChunks)
                        {
                            int len = chunk.Excerpt?.Length ?? 0;
                            if (segments.Count + ocrToCommit.Count >= ContentExtractor.MaxSegments || currentChars + len > ContentExtractor.MaxCharacters)
                            {
                                problems.Add("PDF combined text/segment bound reached.");
                                boundReached = true;
                                break;
                            }
                            currentChars += len;
                            ocrToCommit.Add((p.Number, p.Location, p.PageFields, p.Regions, chunk));
                        }
                    }

                    if (ocrToCommit.Count > 0)
                    {
                        bool canEmbedText = info.Capabilities.Contains("text", StringComparer.OrdinalIgnoreCase);
                        if (!canEmbedText)
                        {
                            foreach (var entry in ocrToCommit)
                            {
                                problems.Add($"Page{entry.Number}: OCR text embedding failed.");
                                transientFailure = true;
                                segments.Add(entry.Chunk with
                                {
                                    Location = entry.Number,
                                    LocationEnd = entry.Number,
                                    Vector = null,
                                    Source = new(entry.Location, "ocr", entry.PageFields, entry.Regions)
                                });
                            }
                        }
                        else
                        {
                            int embedCount = Math.Min(ocrToCommit.Count, remainingOcrEmbedBudget);
                            for (int offset = 0; offset < embedCount; offset += TextEmbedBatchSize)
                            {
                                int take = Math.Min(TextEmbedBatchSize, embedCount - offset);
                                var textInputs = new EmbeddingInput[take];
                                for (int k = 0; k < take; k++)
                                {
                                    var entry = ocrToCommit[offset + k];
                                    var prompt = FilePolicy.FormatContextualEmbeddingPrompt(
                                        title,
                                        entry.Chunk.Excerpt ?? string.Empty,
                                        "page",
                                        path,
                                        new(entry.Location, "ocr", entry.PageFields, entry.Regions),
                                        maxNonPageChars: null);
                                    textInputs[k] = new("text", prompt);
                                }
                                var textResults = await EmbedBatchAsync(textInputs, pendingPages, embeddings, batchToken).ConfigureAwait(false);
                                for (int k = 0; k < take; k++)
                                {
                                    var entry = ocrToCommit[offset + k];
                                    var vec = TryExtractValidVector(textResults, k);
                                    if (vec is null)
                                    {
                                        problems.Add($"Page{entry.Number}: OCR text embedding failed.");
                                        transientFailure = true;
                                    }
                                    segments.Add(entry.Chunk with
                                    {
                                        Location = entry.Number,
                                        LocationEnd = entry.Number,
                                        Vector = vec,
                                        Source = new(entry.Location, "ocr", entry.PageFields, entry.Regions)
                                    });
                                }
                            }
                            remainingOcrEmbedBudget -= embedCount;

                            if (embedCount < ocrToCommit.Count)
                            {
                                ocrSampledForBackfill = true;
                                for (int k = embedCount; k < ocrToCommit.Count; k++)
                                {
                                    var entry = ocrToCommit[k];
                                    segments.Add(entry.Chunk with
                                    {
                                        Location = entry.Number,
                                        LocationEnd = entry.Number,
                                        Vector = null,
                                        Source = new(entry.Location, "ocr", entry.PageFields, entry.Regions)
                                    });
                                }
                            }
                        }
                    }
                }
                finally
                {
                    foreach (var item in pendingPages)
                    {
                        if (item.Page is not null)
                        {
                            try { await item.Page.DisposeAsync().ConfigureAwait(false); } catch { }
                        }
                    }
                    pendingPages.Clear();
                }
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
            deadline.CancelAfter(TimeSpan.FromSeconds(180));
            var token = deadline.Token;
            bool useOcrCache = !pdfPigFallback && repository is not null and not System.Reflection.DispatchProxy;
            IReadOnlyDictionary<int, CachedOcrPage>? ocrCacheHits = null;
            List<CachedOcrPage>? newOcrCacheEntries = null;
            if (useOcrCache)
            {
                try
                {
                    if (sourceSha256 is null)
                    {
                        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
                        if (fs.Length is > 0 and <= 256L * 1024 * 1024)
                            sourceSha256 = await System.Security.Cryptography.SHA256.HashDataAsync(fs, token).ConfigureAwait(false);
                    }
                    if (!bypassCacheRead && sourceSha256 is { Length: 32 })
                        ocrCacheHits = await repository!.ReadOcrCacheAsync(sourceSha256, OcrIdentity.ModelProfile, Enumerable.Range(1, targetPages).ToArray(), token).ConfigureAwait(false);
                    newOcrCacheEntries = [];
                }
                catch (OperationCanceledException) when (caller.IsCancellationRequested) { throw; }
                catch (Exception) when (sourceSha256 is null)
                {
                    useOcrCache = false;
                }
            }
            var prefetchedOcr = new Dictionary<int, (NativePdfOcrPageResult? Result, Exception? Error)>();
            async Task PrefetchOcrWaveAsync(int startPage, int endPage)
            {
                int waveLimit = Math.Min(4, NativeMediaProcessClient.ResolveWarmConcurrency());
                if (waveLimit <= 1 || endPage < startPage) return;
                var toFetch = new List<(int Page, string SavePngMode)>();
                int estVisual = smartVisualQueued;
                for (int p = startPage; p <= endPage; p++)
                {
                    if (prefetchedOcr.ContainsKey(p)) continue;
                    var pBody = textResult.Segments.Where(s => s.Source?.Location.Type == "pdf-page" && s.Source.Location.Page == p).ToArray();
                    int bodyLen = pBody.Sum(s => s.Excerpt?.Length ?? 0);
                    if (scanOnlyVisualMode && bodyLen >= MinNativeTextCharsPerPage) continue;
                    bool needOcrP = scanOnlyVisualMode || bodyLen < 200 || rasterPages.Contains(p);
                    if (!needOcrP || (ocrCacheHits is not null && ocrCacheHits.ContainsKey(p))) continue;
                    string mode = !scanOnlyVisualMode ? "always" : (estVisual < MaxSmartVisualPages ? "short_text" : "never");
                    if (mode == "short_text") estVisual++;
                    toFetch.Add((p, mode));
                    if (toFetch.Count >= waveLimit) break;
                }
                if (toFetch.Count <= 1) return;
                var results = await Task.WhenAll(toFetch.Select(async item =>
                {
                    try
                    {
                        var r = await client.OcrPdfPageAsync(new(path, item.Page, MaxEdge), item.SavePngMode, token).ConfigureAwait(false);
                        return (item.Page, Result: (NativePdfOcrPageResult?)r, Error: (Exception?)null);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                    {
                        return (item.Page, Result: (NativePdfOcrPageResult?)null, Error: ex);
                    }
                })).ConfigureAwait(false);
                foreach (var res in results)
                    prefetchedOcr[res.Page] = (res.Result, res.Error);
            }

            try
            {
                for (int number = 1; number <= targetPages; number++)
                {
                    if (segments.Count + pendingPages.Count >= ContentExtractor.MaxSegments)
                    {
                        problems.Add("PDF combined segment bound reached.");
                        await FlushBatchAsync(token).ConfigureAwait(false);
                        break;
                    }
                    caller.ThrowIfCancellationRequested();
                    if (!pdfPigFallback || number > 1)
                        await PrefetchOcrWaveAsync(number, targetPages).ConfigureAwait(false);
                    var location = new SourceLocation("pdf-page", Page: number);
                    var body = textResult.Segments.Where(s => s.Source?.Location.Type == "pdf-page" && s.Source.Location.Page == number).ToArray();
                    string bodyText = string.Join("\n", body.Select(s => s.Excerpt));

                    if (scanOnlyVisualMode && bodyText.Length >= MinNativeTextCharsPerPage)
                    {
                        handledPages++;
                        if (number == targetPages && pendingPages.Count > 0)
                            await FlushBatchAsync(token).ConfigureAwait(false);
                        continue;
                    }

                    string stage = "render";
                    NativePdfPageLease? page = null;
                    bool queued = false;
                    try
                    {
                        var fields = body.SelectMany(s => s.Source?.Fields ?? []).Distinct().ToList();
                        IReadOnlyList<OcrTextRegion> regions = [];
                        string ocrText = "";
                        bool needOcr = scanOnlyVisualMode || bodyText.Length < 200 || rasterPages.Contains(number);

                        if (needOcr && ocrCacheHits is not null && ocrCacheHits.TryGetValue(number, out var cachedPage))
                        {
                            regions = cachedPage.Regions;
                            ocrText = NativeImageExtraction.NormalizeOcrText(cachedPage.Text);
                            if (cachedPage.Truncated) { problems.Add($"Page{number}: OCR coverage partial."); transientFailure = true; }
                            ocrPages++;
                            fields.AddRange(DocumentSearchQuery.FieldsFromText(ocrText));
                            if (ocrText.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
                                return new([], "skipped", "PDF OCR contains private-key material; content was not indexed.");

                            bool needVisualOnHit = !scanOnlyVisualMode || (ocrText.Length < MinNativeTextCharsPerPage && smartVisualQueued < MaxSmartVisualPages);
                            if (needVisualOnHit)
                            {
                                page = await client.RenderPdfPageAsync(new(path, number, MaxEdge), token).ConfigureAwait(false);
                                if (page.PageCount != pages) throw new InvalidDataException("PDF parsers disagree on page count.");
                            }
                        }
                        else if (needOcr)
                        {
                            stage = "OCR";
                            NativePdfOcrPageResult ocrRes;
                            if (prefetchedOcr.Remove(number, out var prefetched))
                            {
                                if (prefetched.Error is not null)
                                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(prefetched.Error).Throw();
                                ocrRes = prefetched.Result!;
                            }
                            else
                            {
                                string savePngMode = !scanOnlyVisualMode
                                    ? "always"
                                    : (smartVisualQueued < MaxSmartVisualPages ? "short_text" : "never");
                                ocrRes = await client.OcrPdfPageAsync(new(path, number, MaxEdge), savePngMode, token).ConfigureAwait(false);
                            }
                            page = ocrRes.PageLease;
                            if (pdfPigFallback && number == 1 && ocrRes.PageCount > 0)
                            {
                                pages = ocrRes.PageCount;
                                targetPages = Math.Min(pages, MaxPages);
                                metadata["pages"] = pages;
                            }
                            if (ocrRes.PageCount != pages) throw new InvalidDataException("PDF parsers disagree on page count.");
                            regions = ocrRes.OcrRegions;
                            ocrText = NativeImageExtraction.NormalizeOcrText(ocrRes.OcrText);
                            fields.AddRange(DocumentSearchQuery.FieldsFromText(ocrText));
                            if (ocrText.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
                            {
                                newOcrCacheEntries?.Clear();
                                if (page is not null) { await page.DisposeAsync().ConfigureAwait(false); page = null; }
                                return new([], "skipped", "PDF OCR contains private-key material; content was not indexed.");
                            }
                            bool truncated = ocrRes.OcrTruncated || ocrRes.OcrRegionsTruncated;
                            if (truncated) { problems.Add($"Page{number}: OCR coverage partial."); transientFailure = true; }
                            ocrPages++;
                            newOcrCacheEntries?.Add(new CachedOcrPage(number, ocrRes.OcrText, regions, truncated));
                        }
                        else
                        {
                            page = await client.RenderPdfPageAsync(new(path, number, MaxEdge), token).ConfigureAwait(false);
                            if (pdfPigFallback && number == 1 && page.PageCount > 0)
                            {
                                pages = page.PageCount;
                                targetPages = Math.Min(pages, MaxPages);
                                metadata["pages"] = pages;
                            }
                            if (page.PageCount != pages) throw new InvalidDataException("PDF parsers disagree on page count.");
                        }

                        var pageFields = fields.Distinct().Take(64).ToArray();
                        if (fields.Distinct().Count() > 64) problems.Add($"Page{number}: structured field limit reached.");
                        for (int index = 0; index < textResult.Segments.Count; index++)
                            if (segments[index].Source?.Location.Type == "pdf-page" && segments[index].Source!.Location.Page == number)
                                segments[index] = segments[index] with { Source = segments[index].Source! with { Fields = pageFields, Regions = regions } };

                        List<IndexSegment> ocrChunks = [];
                        if (ocrText.Length != 0)
                        {
                            var (chunks, cut) = ContentExtractor.Chunks(ocrText, token);
                            if (cut) problems.Add($"Page{number}: OCR chunk coverage partial.");
                            ocrChunks = chunks;
                        }

                        bool needVisual = !scanOnlyVisualMode || (ocrText.Length < MinNativeTextCharsPerPage && smartVisualQueued < MaxSmartVisualPages);
                        if (needVisual && page is not null)
                        {
                            smartVisualQueued++;
                            pendingPages.Add((page, number, location, pageFields, regions, ocrChunks, true));
                            queued = true;
                            page = null;
                        }
                        else
                        {
                            if (page is not null) { await page.DisposeAsync().ConfigureAwait(false); page = null; }
                            if (ocrChunks.Count == 0 && pageBodyLength.GetValueOrDefault(number) < MinNativeTextCharsPerPage)
                            {
                                visualCapSkipped = true;
                            }
                            else
                            {
                                handledPages++;
                                if (ocrChunks.Count > 0)
                                    pendingPages.Add((null, number, location, pageFields, regions, ocrChunks, false));
                            }
                        }

                        if (pendingPages.Count(p => p.NeedVisual) >= PageBatchSize || pendingPages.Count >= 8 || number == targetPages)
                        {
                            stage = "embedding";
                            await FlushBatchAsync(token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (caller.IsCancellationRequested) { throw; }
                    catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                    {
                        if (pendingPages.Count > 0)
                        {
                            try { await FlushBatchAsync(caller).ConfigureAwait(false); }
                            catch (NativeDocumentEmbeddingException) { throw; }
                            catch { }
                        }
                        problems.Add("PDF page coverage hit the shared180s budget.");
                        transientFailure = true;
                        break;
                    }
                    catch (NativeDocumentEmbeddingException) { throw; }
                    catch (Exception error) when (error is IOException or InvalidDataException or JsonException or ArgumentException or NotSupportedException)
                    {
                        if (pdfPigFallback && number == 1 && segments.Count == 0 && pendingPages.Count == 0)
                            throw new InvalidDataException("Corrupted PDF: unreadable by both PdfPig and Windows PDFium.", error);
                        if (pendingPages.Count > 0)
                        {
                            try { await FlushBatchAsync(token).ConfigureAwait(false); }
                            catch (NativeDocumentEmbeddingException) { throw; }
                            catch { }
                        }
                        problems.Add($"Page{number}: {stage} failed ({Category(error)}).");
                        transientFailure = true;
                        break;
                    }
                    finally
                    {
                        if (!queued && page is not null)
                        {
                            try { await page.DisposeAsync().ConfigureAwait(false); } catch { }
                        }
                    }
                }
            }
            finally
            {
                foreach (var item in pendingPages)
                {
                    if (item.Page is not null)
                    {
                        try { await item.Page.DisposeAsync().ConfigureAwait(false); } catch { }
                    }
                }
                pendingPages.Clear();
                foreach (var entry in prefetchedOcr.Values)
                {
                    if (entry.Result is not null)
                    {
                        try { await entry.Result.DisposeAsync().ConfigureAwait(false); } catch { }
                    }
                }
                prefetchedOcr.Clear();
                if (useOcrCache && newOcrCacheEntries is { Count: > 0 } && sourceSha256 is { Length: 32 })
                {
                    try { await repository!.UpsertOcrCacheAsync(sourceSha256, OcrIdentity.ModelProfile, newOcrCacheEntries, caller).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (caller.IsCancellationRequested) { throw; }
                    catch (Exception) { }
                }
            }
        }
        bool completeCoverage;
        bool stablePolicy;
        if (scanOnlyVisualMode)
        {
            bool hasUncoveredLaterPages = pages > MaxPages
                && Enumerable.Range(MaxPages + 1, pages - MaxPages).Any(p => pageBodyLength.GetValueOrDefault(p) < MinNativeTextCharsPerPage);
            if (hasUncoveredLaterPages) problems.Add($"PDF visual/OCR page coverage limited to first{MaxPages} pages; extractable text may cover later pages.");
            if (visualCapSkipped) problems.Add($"PDF visual page coverage limited to {MaxSmartVisualPages} visual pages.");
            if (textLimited) problems.Add("PDF text extraction limit reached.");
            if (textSampledForBackfill || ocrSampledForBackfill) problems.Add(FilePolicy.SampledInlineBackfillDetail);
            completeCoverage = handledPages >= targetPages && !hasUncoveredLaterPages && !visualCapSkipped && !transientFailure;
            stablePolicy = (hasUncoveredLaterPages || visualCapSkipped) && !transientFailure && !textLimited && problems.Count == 1;
        }
        else
        {
            if (pages > MaxPages) problems.Add($"PDF visual/OCR page coverage limited to first{MaxPages} pages; extractable text may cover later pages.");
            if (textLimited) problems.Add("PDF text extraction limit reached.");
            if (textSampledForBackfill) problems.Add(FilePolicy.SampledInlineBackfillDetail);
            completeCoverage = visualPages == pages;
            stablePolicy = pages > MaxPages && visualPages == MaxPages && !transientFailure && !textLimited && problems.Count == 1;
        }
        metadata["native_document_revision"] = Revision;
        metadata["native_document_visual_pages"] = visualPages;
        metadata["native_document_ocr_pages"] = ocrPages;
        metadata["native_document_handled_pages"] = handledPages;
        metadata["native_document_policy_limited"] = stablePolicy;
        metadata["native_document_coverage_complete"] = completeCoverage && problems.Count == 0;
        return new(segments, completeCoverage && problems.Count == 0 ? "done" : "partial", problems.Count == 0 ? null : string.Join(" ", problems.Distinct()), metadata.ToJsonString());
    }
    private static async Task<IReadOnlyList<EmbeddingResult>> EmbedBatchAsync(
        EmbeddingInput[] inputs,
        IReadOnlyList<(NativePdfPageLease? Page, int Number, SourceLocation Location, SearchField[] PageFields, IReadOnlyList<OcrTextRegion> Regions, List<IndexSegment> OcrChunks, bool NeedVisual)> batch,
        IEmbeddingService embeddings,
        CancellationToken token)
    {
        IReadOnlyList<EmbeddingResult> results;
        try { results = await embeddings.EmbedAsync(inputs, token).ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
        {
            // A dependency exception does not prove the consumer has released its image path.
            foreach (var item in batch)
                item.Page?.Retain();
            if (error is OperationCanceledException) throw;
            throw new NativeDocumentEmbeddingException(error);
        }
        token.ThrowIfCancellationRequested();
        return results;
    }

    private static float[]? TryExtractValidVector(IReadOnlyList<EmbeddingResult> results, int index)
    {
        if (index < 0 || index >= results.Count || results[index].Error is not null || results[index].Vector is not { } vector)
            return null;
        try { VectorContract.Validate(vector); return vector; }
        catch (InvalidDataException) { return null; }
    }
    private static string Category(Exception error) => error switch
    { InvalidDataException => "invalid-data", IOException => "io", JsonException => "protocol", ArgumentException => "argument", NotSupportedException => "unsupported", _ => "other" };
}
