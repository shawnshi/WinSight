using System.Text.Json;
using System.Text.Json.Nodes;
using WinSight.Core;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Media;
using WinSight.Infrastructure.Search;
using WinSight.Shared;

namespace WinSight.Infrastructure.Indexing;

internal sealed class NativeDocumentEmbeddingException(Exception cause) : IOException("PDF page embedding dependency failed; run stopped.", cause);

internal sealed class NativeDocumentPages(NativeMediaProcessClient? client)
{
    internal const int MaxPages = 32;
    internal const int MaxEdge = 1600;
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
            && root.TryGetProperty("native_document_visual_pages", out var visual) && visual.GetInt32() == MaxPages
            && root.TryGetProperty("native_document_coverage_complete", out var complete) && complete.ValueKind == JsonValueKind.False;
    }
    internal async Task<ExtractionResult> AppendAsync(string path, string title, ExtractionResult textResult,
        IEmbeddingService? embeddings, EmbeddingInfo? info, CancellationToken caller)
    {
        if (textResult.Info is null) throw new InvalidDataException("PDF text metadata is missing.");
        var metadata = JsonNode.Parse(textResult.Info)!.AsObject();
        int pages = metadata["pages"]?.GetValue<int>() ?? throw new InvalidDataException("PDF text page count is missing.");
        if (pages <= 0) throw new InvalidDataException("PDF page count is invalid.");
        if (textResult.Segments.Any(s => s.Excerpt?.Contains("PRIVATE KEY-----", StringComparison.Ordinal) == true))
            return new([], "skipped", "PDF text contains private-key material; content was not indexed.");
        var rasterPages = metadata["raster_pages"]?.AsArray().Select(p => p!.GetValue<int>()).ToHashSet() ?? [];
        bool textLimited = metadata["text_limits_reached"]?.GetValue<bool>() == true;
        var segments = textResult.Segments.ToList();
        var problems = new List<string>();
        bool transientFailure = false;
        int visualPages = 0, ocrPages = 0;
        if (client is null || embeddings is null || info is null || !info.Capabilities.Contains("image", StringComparer.OrdinalIgnoreCase))
            problems.Add("Native PDF visual/OCR coverage unavailable: helper or image embedding capability missing.");
        else
        {
            const int PageBatchSize = 4;
            const int TextEmbedBatchSize = 32;
            long currentChars = segments.Sum(s => (long)(s.Excerpt?.Length ?? 0));
            var pendingPages = new List<(NativePdfPageLease Page, int Number, SourceLocation Location, SearchField[] PageFields, IReadOnlyList<OcrTextRegion> Regions, List<IndexSegment> OcrChunks)>(PageBatchSize);

            async Task FlushBatchAsync(CancellationToken batchToken)
            {
                if (pendingPages.Count == 0) return;
                try
                {
                    var visualInputs = pendingPages.Select(p => new EmbeddingInput("image", p.Page.ArtifactPath, 280)).ToArray();
                    var visualResults = await EmbedBatchAsync(visualInputs, pendingPages, embeddings, batchToken).ConfigureAwait(false);
                    for (int i = 0; i < pendingPages.Count; i++)
                    {
                        var p = pendingPages[i];
                        var vec = TryExtractValidVector(visualResults, i);
                        if (vec is not null)
                        {
                            if (segments.Count < ContentExtractor.MaxSegments)
                            {
                                segments.Add(new IndexSegment("page", "image", p.Number, p.Number, null, vec,
                                    Source: new(p.Location, "page-visual", p.PageFields, p.Regions)));
                                visualPages++;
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
                            for (int offset = 0; offset < ocrToCommit.Count; offset += TextEmbedBatchSize)
                            {
                                int take = Math.Min(TextEmbedBatchSize, ocrToCommit.Count - offset);
                                var textInputs = new EmbeddingInput[take];
                                for (int k = 0; k < take; k++)
                                    textInputs[k] = new("text", $"title: {title} | text: {ocrToCommit[offset + k].Chunk.Excerpt}");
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
                        }
                    }
                }
                finally
                {
                    foreach (var item in pendingPages)
                    {
                        try { await item.Page.DisposeAsync().ConfigureAwait(false); } catch { }
                    }
                    pendingPages.Clear();
                }
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
            deadline.CancelAfter(TimeSpan.FromSeconds(180));
            var token = deadline.Token;
            int targetPages = Math.Min(pages, MaxPages);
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
                    string stage = "render";
                    NativePdfPageLease? page = null;
                    bool queued = false;
                    try
                    {
                        page = await client.RenderPdfPageAsync(new(path, number, MaxEdge), token).ConfigureAwait(false);
                        if (page.PageCount != pages) throw new InvalidDataException("PDF parsers disagree on page count.");
                        var location = new SourceLocation("pdf-page", Page: number);
                        var body = textResult.Segments.Where(s => s.Source?.Location.Type == "pdf-page" && s.Source.Location.Page == number).ToArray();
                        string bodyText = string.Join("\n", body.Select(s => s.Excerpt));
                        var fields = body.SelectMany(s => s.Source?.Fields ?? []).Distinct().ToList();
                        IReadOnlyList<OcrTextRegion> regions = [];
                        string ocrText = "";
                        bool needOcr = bodyText.Length < 200 || rasterPages.Contains(number);
                        if (needOcr)
                        {
                            stage = "OCR";
                            var inspection = await client.InspectImageAsync(page.ArtifactPath, token).ConfigureAwait(false);
                            regions = inspection.OcrRegions;
                            ocrText = NativeImageExtraction.NormalizeOcrText(inspection.OcrText);
                            if (inspection.State != "done") { problems.Add($"Page{number}: OCR coverage partial."); transientFailure = true; }
                            ocrPages++;
                            fields.AddRange(DocumentSearchQuery.FieldsFromText(ocrText));
                            if (ocrText.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
                            {
                                await page.DisposeAsync().ConfigureAwait(false);
                                page = null;
                                return new([], "skipped", "PDF OCR contains private-key material; content was not indexed.");
                            }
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

                        pendingPages.Add((page, number, location, pageFields, regions, ocrChunks));
                        queued = true;
                        page = null;

                        if (pendingPages.Count >= PageBatchSize || number == targetPages)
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
                    try { await item.Page.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                pendingPages.Clear();
            }
        }
        if (pages > MaxPages) problems.Add($"PDF visual/OCR page coverage limited to first{MaxPages} pages; extractable text may cover later pages.");
        if (textLimited) problems.Add("PDF text extraction limit reached.");
        bool completeVisual = visualPages == pages;
        bool stablePolicy = pages > MaxPages && visualPages == MaxPages && !transientFailure && !textLimited && problems.Count == 1;
        metadata["native_document_revision"] = Revision;
        metadata["native_document_visual_pages"] = visualPages;
        metadata["native_document_ocr_pages"] = ocrPages;
        metadata["native_document_policy_limited"] = stablePolicy;
        metadata["native_document_coverage_complete"] = completeVisual && problems.Count == 0;
        return new(segments, completeVisual && problems.Count == 0 ? "done" : "partial", problems.Count == 0 ? null : string.Join(" ", problems.Distinct()), metadata.ToJsonString());
    }
    private static async Task<IReadOnlyList<EmbeddingResult>> EmbedBatchAsync(
        EmbeddingInput[] inputs,
        IReadOnlyList<(NativePdfPageLease Page, int Number, SourceLocation Location, SearchField[] PageFields, IReadOnlyList<OcrTextRegion> Regions, List<IndexSegment> OcrChunks)> batch,
        IEmbeddingService embeddings,
        CancellationToken token)
    {
        IReadOnlyList<EmbeddingResult> results;
        try { results = await embeddings.EmbedAsync(inputs, token).ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
        {
            // A dependency exception does not prove the consumer has released its image path.
            foreach (var item in batch)
                item.Page.Retain();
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
