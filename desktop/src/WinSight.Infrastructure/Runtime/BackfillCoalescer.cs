using System.Text;
using WinSight.Core;
using WinSight.Infrastructure.Extraction;

namespace WinSight.Infrastructure.Runtime;

internal static class BackfillCoalescer
{
    internal const int MegaFileSegmentThreshold = 16;
    internal const int ArchiveFileSegmentThreshold = 4;
    internal const int StandardShortCellMaxChars = 220;
    internal const int StandardShortCellGroupLimit = 24;
    internal const int MegaCellsGroupLimit = 64;
    internal const int MegaChunkGroupLimit = 24;
    internal const int MegaPageGroupLimit = 8;
    internal const int ArchiveCellsGroupLimit = 128;
    internal const int ArchiveChunkGroupLimit = 64;
    internal const int ArchivePageGroupLimit = 32;

    internal const int StandardCjkBodyBudget = 320;
    internal const int StandardLatinBodyBudget = 680;
    internal const int ArchiveCjkBodyBudget = 220;
    internal const int ArchiveLatinBodyBudget = 440;

    internal static bool IsArchivePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var parts = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length - 1; i++)
        {
            string seg = parts[i];
            if (seg.Contains("归档", StringComparison.Ordinal) || seg.Contains("archive", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool IsCjkHeavy(ReadOnlySpan<char> text)
    {
        int sampled = 0;
        int cjk = 0;
        for (int i = 0; i < text.Length && sampled < 256; i++)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c)) continue;
            sampled++;
            if (c >= '\u2E80') cjk++;
        }
        return sampled > 0 && cjk * 5 >= sampled;
    }

    internal static int ResolveGroupLimit(string kind, int excerptLength, int filePendingCountInBatch, bool isArchive)
    {
        if (isArchive && filePendingCountInBatch >= ArchiveFileSegmentThreshold)
        {
            return kind switch
            {
                "cells" => ArchiveCellsGroupLimit,
                "chunk" or "lines" => ArchiveChunkGroupLimit,
                "page" => ArchivePageGroupLimit,
                _ => 1
            };
        }

        if (filePendingCountInBatch >= MegaFileSegmentThreshold)
        {
            return kind switch
            {
                "cells" => MegaCellsGroupLimit,
                "chunk" or "lines" => MegaChunkGroupLimit,
                "page" => MegaPageGroupLimit,
                _ => 1
            };
        }

        if (string.Equals(kind, "cells", StringComparison.Ordinal) && excerptLength <= StandardShortCellMaxChars)
            return StandardShortCellGroupLimit;

        return 1;
    }

    internal static string BuildRepresentativeBody(
        IReadOnlyList<PendingEmbeddingSegment> batch,
        int start,
        int count,
        bool isArchive,
        int contextTagOverhead = 0)
    {
        bool cjk = IsCjkHeavy(batch[start].Excerpt);
        if (!cjk && count > 1 && batch[start].Excerpt.Length < 48)
            cjk = IsCjkHeavy(batch[start + 1].Excerpt);

        int baseBudget = isArchive
            ? (cjk ? ArchiveCjkBodyBudget : ArchiveLatinBodyBudget)
            : (cjk ? StandardCjkBodyBudget : StandardLatinBodyBudget);
        int bodyBudget = contextTagOverhead > 0
            ? Math.Max(64, baseBudget - contextTagOverhead)
            : baseBudget;

        if (count <= 1)
            return TrimToBudget(batch[start].Excerpt.AsSpan().Trim(), bodyBudget);

        var sb = new StringBuilder(Math.Min(bodyBudget, 256));
        string? prevLine = null;
        bool allFit = true;
        for (int k = 0; k < count; k++)
        {
            string trimmed = batch[start + k].Excerpt.Trim();
            if (trimmed.Length == 0 || string.Equals(trimmed, prevLine, StringComparison.Ordinal))
                continue;
            int needed = (sb.Length > 0 ? 1 : 0) + trimmed.Length;
            if (sb.Length + needed > bodyBudget)
            {
                allFit = false;
                break;
            }
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(trimmed);
            prevLine = trimmed;
        }
        if (allFit && sb.Length > 0)
            return sb.ToString();

        // Stratified 4-anchor digest across head, middle, and tail so large blocks stay represented within 1 inference window.
        Span<int> rawOffsets = [0, count / 3, (2 * count) / 3, count - 1];
        var anchorTexts = new List<string>(4);
        var seenOffsets = new HashSet<int>();
        var seenTexts = new HashSet<string>(StringComparer.Ordinal);
        foreach (int rel in rawOffsets)
        {
            if (!seenOffsets.Add(rel)) continue;
            string trimmed = batch[start + rel].Excerpt.Trim();
            if (trimmed.Length == 0 || !seenTexts.Add(trimmed)) continue;
            anchorTexts.Add(trimmed);
        }

        if (anchorTexts.Count == 0)
            return TrimToBudget(batch[start].Excerpt.AsSpan().Trim(), bodyBudget);
        if (anchorTexts.Count == 1)
            return TrimToBudget(anchorTexts[0].AsSpan(), bodyBudget);

        int perAnchor = Math.Max(40, (bodyBudget - (anchorTexts.Count - 1)) / anchorTexts.Count);
        sb.Clear();
        for (int a = 0; a < anchorTexts.Count; a++)
        {
            string slice = TrimToBudget(anchorTexts[a].AsSpan(), perAnchor);
            if (slice.Length == 0) continue;
            int needed = (sb.Length > 0 ? 1 : 0) + slice.Length;
            if (sb.Length + needed > bodyBudget)
            {
                int rem = bodyBudget - sb.Length - (sb.Length > 0 ? 1 : 0);
                if (rem <= 0) break;
                slice = TrimToBudget(slice.AsSpan(), rem);
            }
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(slice);
        }
        return sb.Length > 0 ? sb.ToString() : TrimToBudget(batch[start].Excerpt.AsSpan().Trim(), bodyBudget);
    }

    internal static List<(string Prompt, PendingEmbeddingSegment[] Segments)> BuildGroups(IReadOnlyList<PendingEmbeddingSegment> segments)
    {
        var groups = new List<(string Prompt, PendingEmbeddingSegment[] Segments)>(segments.Count);
        if (segments.Count == 0) return groups;

        var fileCounts = new Dictionary<long, int>();
        for (int i = 0; i < segments.Count; i++)
        {
            long fid = segments[i].FileId;
            fileCounts[fid] = fileCounts.TryGetValue(fid, out int existing) ? existing + 1 : 1;
        }

        int idx = 0;
        while (idx < segments.Count)
        {
            var first = segments[idx];
            bool isArchive = IsArchivePath(first.Path);
            int limit = ResolveGroupLimit(first.Kind, first.Excerpt.Length, fileCounts[first.FileId], isArchive);
            bool standardCellMode = !isArchive
                && fileCounts[first.FileId] < MegaFileSegmentThreshold
                && string.Equals(first.Kind, "cells", StringComparison.Ordinal);

            int j = idx + 1;
            while (j < segments.Count && (j - idx) < limit)
            {
                var next = segments[j];
                if (next.FileId != first.FileId || !string.Equals(next.Kind, first.Kind, StringComparison.Ordinal))
                    break;
                if (standardCellMode && next.Excerpt.Length > StandardShortCellMaxChars)
                    break;
                j++;
            }

            int groupCount = j - idx;
            var batchSlice = new PendingEmbeddingSegment[groupCount];
            for (int k = 0; k < groupCount; k++)
                batchSlice[k] = segments[idx + k];

            string contextTag = FilePolicy.BuildStructuralContextTag(first.Title, first.Excerpt, first.Path, null);
            int tagOverhead = contextTag.Length > 0 ? contextTag.Length + 3 : 0;
            string body = BuildRepresentativeBody(segments, idx, groupCount, isArchive, tagOverhead);
            string prompt = FilePolicy.FormatContextualEmbeddingPrompt(first.Title, body, first.Kind, first.Path, null, maxNonPageChars: null);
            groups.Add((prompt, batchSlice));
            idx = j;
        }

        // Length-sort groups so each IPC batch clusters into 1-2 adjacent DirectML sequence-length buckets while keeping query preemption bounded.
        groups.Sort(static (a, b) => a.Prompt.Length.CompareTo(b.Prompt.Length));
        return groups;
    }

    private static string TrimToBudget(ReadOnlySpan<char> text, int budget)
    {
        if (budget <= 0 || text.IsEmpty) return string.Empty;
        if (text.Length <= budget) return text.ToString();
        int cut = budget;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return cut > 0 ? text[..cut].ToString() : string.Empty;
    }
}
