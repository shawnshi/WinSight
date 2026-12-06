namespace WinSight.InferenceHost;

internal static class TextWindowing
{
    internal const int PrefixKeep = 16;
    internal const int WindowSeqLen = 256;
    internal const int BodyCap = WindowSeqLen - PrefixKeep;
    internal const int Stride = 192;

    [ThreadStatic] private static long[]? tlsPaddedIds32;
    [ThreadStatic] private static long[]? tlsMask32;
    [ThreadStatic] private static long[]? tlsPaddedIds256;
    [ThreadStatic] private static long[]? tlsMask256;

    internal static float[] RunStaticWindow(
        long[] ids,
        int dimension,
        Func<long[], long[], float[]> run256,
        Func<long[], long[], float[]>? run32 = null)
    {
        if (ids.Length <= 32 && run32 is not null)
        {
            const int seqLen = 32;
            var paddedIds = tlsPaddedIds32 ??= new long[seqLen];
            var mask = tlsMask32 ??= new long[seqLen];
            int count = ids.Length;
            Array.Copy(ids, paddedIds, count);
            Array.Clear(paddedIds, count, seqLen - count);
            Array.Fill(mask, 1L, 0, count);
            Array.Clear(mask, count, seqLen - count);
            return NormalizeInPlace(run32(paddedIds, mask));
        }

        var winIds = tlsPaddedIds256 ??= new long[WindowSeqLen];
        var winMask = tlsMask256 ??= new long[WindowSeqLen];

        if (ids.Length <= WindowSeqLen)
        {
            int count = ids.Length;
            Array.Copy(ids, winIds, count);
            Array.Clear(winIds, count, WindowSeqLen - count);
            Array.Fill(winMask, 1L, 0, count);
            Array.Clear(winMask, count, WindowSeqLen - count);
            return NormalizeInPlace(run256(winIds, winMask));
        }

        var accum = new float[dimension];

        // Window 0: ids[0..256]
        Array.Copy(ids, 0, winIds, 0, WindowSeqLen);
        Array.Fill(winMask, 1L, 0, WindowSeqLen);
        var firstVec = NormalizeInPlace(run256(winIds, winMask));
        for (int i = 0; i < dimension; i++) accum[i] += firstVec[i] * WindowSeqLen;

        // Overlapping sliding windows preserving prompt prefix so tail chunks retain full semantic context.
        for (int offset = Stride; offset < ids.Length; offset += Stride)
        {
            Array.Copy(ids, 0, winIds, 0, PrefixKeep);
            int take = Math.Min(ids.Length - offset, BodyCap);
            Array.Copy(ids, offset, winIds, PrefixKeep, take);
            int validCount = PrefixKeep + take;
            if (validCount < WindowSeqLen) Array.Clear(winIds, validCount, WindowSeqLen - validCount);
            Array.Fill(winMask, 1L, 0, validCount);
            if (validCount < WindowSeqLen) Array.Clear(winMask, validCount, WindowSeqLen - validCount);

            var winVec = NormalizeInPlace(run256(winIds, winMask));
            float weight = validCount;
            for (int i = 0; i < dimension; i++) accum[i] += winVec[i] * weight;

            if (ids.Length - offset <= BodyCap) break;
        }

        return NormalizeInPlace(accum);
    }

    internal readonly record struct WindowSlice(long[] Ids, long[] Mask, int ValidCount, float Weight);

    internal static List<WindowSlice> ExtractWindows(long[] ids)
    {
        var windows = new List<WindowSlice>(ids.Length <= WindowSeqLen ? 1 : ((ids.Length - PrefixKeep + Stride - 1) / Stride) + 1);
        if (ids.Length <= WindowSeqLen)
        {
            var winIds = new long[WindowSeqLen];
            var winMask = new long[WindowSeqLen];
            int count = ids.Length;
            Array.Copy(ids, winIds, count);
            Array.Fill(winMask, 1L, 0, count);
            windows.Add(new WindowSlice(winIds, winMask, count, count));
            return windows;
        }

        var firstIds = new long[WindowSeqLen];
        var firstMask = new long[WindowSeqLen];
        Array.Copy(ids, 0, firstIds, 0, WindowSeqLen);
        Array.Fill(firstMask, 1L, 0, WindowSeqLen);
        windows.Add(new WindowSlice(firstIds, firstMask, WindowSeqLen, WindowSeqLen));

        for (int offset = Stride; offset < ids.Length; offset += Stride)
        {
            var winIds = new long[WindowSeqLen];
            var winMask = new long[WindowSeqLen];
            Array.Copy(ids, 0, winIds, 0, PrefixKeep);
            int take = Math.Min(ids.Length - offset, BodyCap);
            Array.Copy(ids, offset, winIds, PrefixKeep, take);
            int validCount = PrefixKeep + take;
            Array.Fill(winMask, 1L, 0, validCount);
            windows.Add(new WindowSlice(winIds, winMask, validCount, validCount));
            if (ids.Length - offset <= BodyCap) break;
        }

        return windows;
    }

    internal static float[] NormalizeInPlace(float[] vec)
    {
        double sum = 0;
        for (int i = 0; i < vec.Length; i++) sum += (double)vec[i] * vec[i];
        if (!double.IsFinite(sum) || sum <= 1e-24)
            throw new InvalidDataException("Cannot L2-normalize a zero or non-finite embedding vector.");
        float inv = (float)(1.0 / Math.Sqrt(sum));
        for (int i = 0; i < vec.Length; i++) vec[i] *= inv;
        return vec;
    }
}
