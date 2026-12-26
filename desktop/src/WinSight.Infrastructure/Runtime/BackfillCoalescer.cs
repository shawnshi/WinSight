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

    internal static int ResolveGroupLimit(string kind, int excerptLength, int filePendingCountInBatch, bool isArchive) => 1;

    internal static string BuildRepresentativeBody(
        IReadOnlyList<PendingEmbeddingSegment> batch,
        int start,
        int count,
        bool isArchive,
        int contextTagOverhead = 0)
    {
        bool cjk = IsCjkHeavy(batch[start].Excerpt);
        int baseBudget = isArchive
            ? (cjk ? ArchiveCjkBodyBudget : ArchiveLatinBodyBudget)
            : (cjk ? StandardCjkBodyBudget : StandardLatinBodyBudget);
        int bodyBudget = contextTagOverhead > 0
            ? Math.Max(64, baseBudget - contextTagOverhead)
            : baseBudget;
        return TrimToBudget(batch[start].Excerpt.AsSpan().Trim(), bodyBudget);
    }

    internal static List<(string Prompt, PendingEmbeddingSegment[] Segments)> BuildGroups(IReadOnlyList<PendingEmbeddingSegment> segments)
    {
        // Anti-smearing design: never collapse distinct segments into a single truncated representative vector.
        // Only deduplicate segments that yield an identical formatted prompt (exact text/context reuse),
        // preserving faithful per-segment embeddings and clustering by length for efficient GPU/NPU batching.
        var groups = new List<(string Prompt, PendingEmbeddingSegment[] Segments)>(segments.Count);
        if (segments.Count == 0) return groups;

        var byPrompt = new Dictionary<string, List<PendingEmbeddingSegment>>(segments.Count, StringComparer.Ordinal);
        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            bool isArchive = IsArchivePath(seg.Path);
            string contextTag = FilePolicy.BuildStructuralContextTag(seg.Title, seg.Excerpt, seg.Path, null);
            int tagOverhead = contextTag.Length > 0 ? contextTag.Length + 3 : 0;
            bool cjk = IsCjkHeavy(seg.Excerpt);
            int baseBudget = isArchive
                ? (cjk ? ArchiveCjkBodyBudget : ArchiveLatinBodyBudget)
                : (cjk ? StandardCjkBodyBudget : StandardLatinBodyBudget);
            int bodyBudget = tagOverhead > 0 ? Math.Max(64, baseBudget - tagOverhead) : baseBudget;
            string body = TrimToBudget(seg.Excerpt.AsSpan().Trim(), bodyBudget);
            string prompt = FilePolicy.FormatContextualEmbeddingPrompt(seg.Title, body, seg.Kind, seg.Path, null, maxNonPageChars: null);
            if (!byPrompt.TryGetValue(prompt, out var bucket))
                byPrompt[prompt] = bucket = [];
            bucket.Add(seg);
        }

        foreach (var kv in byPrompt)
            groups.Add((kv.Key, kv.Value.ToArray()));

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
