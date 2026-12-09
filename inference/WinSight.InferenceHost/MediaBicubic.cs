using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace WinSight.InferenceHost;

internal sealed record MediaRgb(byte[] Data, int Width, int Height);

// Catmull-Rom numerical contract consulted from
// libvips 8.18.7 (24ad4d042940e6bf99a68871ba886ca8847c9c82): 64 phases, Q12
// coefficients, two rounded separable passes, black extension, integer-corner affine mapping.
// This is not WIC's cubic interpolation. See docs/media-attribution.md for the open distribution review.
internal static class MediaBicubic
{
    private static readonly int[,] Coefficients = CreateCoefficients();

    internal static MediaRgb Resize(MediaRgb source, int width, int height)
    {
        if (source.Width == width && source.Height == height) return source;
        var result = new byte[checked(width * height * 3)];
        double ax = (double)width / source.Width, ay = (double)height / source.Height;
        double determinant = ax * ay;
        double stepX = ay / determinant, stepY = ax / determinant;

        int srcW = source.Width;
        int srcH = source.Height;
        byte[] srcData = source.Data;

        // Precompute exact horizontal coordinates & Catmull-Rom phases (preserving sequential sx IEEE-754 accumulation).
        var ixArr = ArrayPool<int>.Shared.Rent(width);
        var phaseXArr = ArrayPool<int>.Shared.Rent(width);
        int rowStride = checked(width * 3);
        var horizBuf = ArrayPool<int>.Shared.Rent(checked(srcH * rowStride));

        try
        {
            double sx = 2;
            for (int x = 0; x < width; ++x, sx += stepX)
            {
                ixArr[x] = (int)sx - 2;
                phaseXArr[x] = (((int)(sx * 128) & 127) + 1) >> 1;
            }

            // Pass 1: Horizontal 4-tap Q12 filter into intermediate [srcH, width, 3] buffer.
            void ComputeHorizRow(int yy)
            {
                int srcRowBase = yy * srcW;
                int dstRowBase = yy * rowStride;
                for (int x = 0; x < width; ++x)
                {
                    int ix = ixArr[x];
                    int px = phaseXArr[x];
                    int w0 = Coefficients[px, 0];
                    int w1 = Coefficients[px, 1];
                    int w2 = Coefficients[px, 2];
                    int w3 = Coefficients[px, 3];
                    int dstIdx = dstRowBase + x * 3;

                    if (ix >= 1 && ix + 2 < srcW)
                    {
                        int p = (srcRowBase + ix - 1) * 3;
                        horizBuf[dstIdx]     = (w0 * srcData[p]     + w1 * srcData[p + 3] + w2 * srcData[p + 6] + w3 * srcData[p + 9]  + 2048) >> 12;
                        horizBuf[dstIdx + 1] = (w0 * srcData[p + 1] + w1 * srcData[p + 4] + w2 * srcData[p + 7] + w3 * srcData[p + 10] + 2048) >> 12;
                        horizBuf[dstIdx + 2] = (w0 * srcData[p + 2] + w1 * srcData[p + 5] + w2 * srcData[p + 8] + w3 * srcData[p + 11] + 2048) >> 12;
                    }
                    else
                    {
                        for (int c = 0; c < 3; ++c)
                        {
                            int rowSum = 0;
                            for (int kx = 0; kx < 4; ++kx)
                            {
                                int xx = ix + kx - 1;
                                if ((uint)xx < (uint)srcW)
                                    rowSum += Coefficients[px, kx] * srcData[(srcRowBase + xx) * 3 + c];
                            }
                            horizBuf[dstIdx + c] = (rowSum + 2048) >> 12;
                        }
                    }
                }
            }

            if ((long)srcH * width >= 65_536)
                Parallel.For(0, srcH, ComputeHorizRow);
            else
                for (int yy = 0; yy < srcH; ++yy) ComputeHorizRow(yy);

            // Pass 2: Vertical 4-tap Q12 filter with Avx2/Vector<int> SIMD and parallel row dispatch.
            int vecLen = Vector<int>.Count;
            var v2048 = new Vector<int>(2048);
            var vZero = Vector<int>.Zero;
            var v255 = new Vector<int>(255);
            var avx2048 = Vector256.Create(2048);
            var permMask = Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7);
            bool useAvx2 = Avx2.IsSupported;

            void ComputeVertRow(int y)
            {
                double sy = y * stepY + 2;
                int iy = (int)sy - 2;
                int phaseY = (((int)(sy * 128) & 127) + 1) >> 1;
                int dstBase = y * rowStride;

                int wy0 = Coefficients[phaseY, 0];
                int wy1 = Coefficients[phaseY, 1];
                int wy2 = Coefficients[phaseY, 2];
                int wy3 = Coefficients[phaseY, 3];
                int y0 = iy - 1;
                int y1 = iy;
                int y2 = iy + 1;
                int y3 = iy + 2;

                if (y0 >= 0 && y3 < srcH)
                {
                    int o0 = y0 * rowStride;
                    int o1 = y1 * rowStride;
                    int o2 = y2 * rowStride;
                    int o3 = y3 * rowStride;
                    int i = 0;

                    if (useAvx2)
                    {
                        var aw0 = Vector256.Create(wy0);
                        var aw1 = Vector256.Create(wy1);
                        var aw2 = Vector256.Create(wy2);
                        var aw3 = Vector256.Create(wy3);
                        ref int hRef = ref MemoryMarshal.GetArrayDataReference(horizBuf);
                        ref byte rRef = ref MemoryMarshal.GetArrayDataReference(result);

                        for (; i + 32 <= rowStride; i += 32)
                        {
                            nuint p0 = (nuint)(o0 + i);
                            nuint p1 = (nuint)(o1 + i);
                            nuint p2 = (nuint)(o2 + i);
                            nuint p3 = (nuint)(o3 + i);

                            var s0 = Avx2.ShiftRightArithmetic(
                                Vector256.LoadUnsafe(ref hRef, p0) * aw0
                              + Vector256.LoadUnsafe(ref hRef, p1) * aw1
                              + Vector256.LoadUnsafe(ref hRef, p2) * aw2
                              + Vector256.LoadUnsafe(ref hRef, p3) * aw3 + avx2048, 12);
                            var s1 = Avx2.ShiftRightArithmetic(
                                Vector256.LoadUnsafe(ref hRef, p0 + 8) * aw0
                              + Vector256.LoadUnsafe(ref hRef, p1 + 8) * aw1
                              + Vector256.LoadUnsafe(ref hRef, p2 + 8) * aw2
                              + Vector256.LoadUnsafe(ref hRef, p3 + 8) * aw3 + avx2048, 12);
                            var s2 = Avx2.ShiftRightArithmetic(
                                Vector256.LoadUnsafe(ref hRef, p0 + 16) * aw0
                              + Vector256.LoadUnsafe(ref hRef, p1 + 16) * aw1
                              + Vector256.LoadUnsafe(ref hRef, p2 + 16) * aw2
                              + Vector256.LoadUnsafe(ref hRef, p3 + 16) * aw3 + avx2048, 12);
                            var s3 = Avx2.ShiftRightArithmetic(
                                Vector256.LoadUnsafe(ref hRef, p0 + 24) * aw0
                              + Vector256.LoadUnsafe(ref hRef, p1 + 24) * aw1
                              + Vector256.LoadUnsafe(ref hRef, p2 + 24) * aw2
                              + Vector256.LoadUnsafe(ref hRef, p3 + 24) * aw3 + avx2048, 12);

                            var packed01 = Avx2.PackSignedSaturate(s0, s1);
                            var packed23 = Avx2.PackSignedSaturate(s2, s3);
                            var packedBytes = Avx2.PackUnsignedSaturate(packed01, packed23);
                            var linear = Avx2.PermuteVar8x32(packedBytes.AsInt32(), permMask).AsByte();
                            linear.StoreUnsafe(ref rRef, (nuint)(dstBase + i));
                        }
                    }

                    var vw0 = new Vector<int>(wy0);
                    var vw1 = new Vector<int>(wy1);
                    var vw2 = new Vector<int>(wy2);
                    var vw3 = new Vector<int>(wy3);
                    for (; i + vecLen <= rowStride; i += vecLen)
                    {
                        var sum = new Vector<int>(horizBuf, o0 + i) * vw0
                                + new Vector<int>(horizBuf, o1 + i) * vw1
                                + new Vector<int>(horizBuf, o2 + i) * vw2
                                + new Vector<int>(horizBuf, o3 + i) * vw3
                                + v2048;
                        var shifted = Vector.ShiftRightArithmetic(sum, 12);
                        var clamped = Vector.Min(Vector.Max(shifted, vZero), v255);
                        for (int k = 0; k < vecLen; ++k)
                            result[dstBase + i + k] = (byte)clamped[k];
                    }
                    for (; i < rowStride; ++i)
                    {
                        int colSum = wy0 * horizBuf[o0 + i] + wy1 * horizBuf[o1 + i] + wy2 * horizBuf[o2 + i] + wy3 * horizBuf[o3 + i];
                        result[dstBase + i] = (byte)Math.Clamp((colSum + 2048) >> 12, 0, 255);
                    }
                }
                else
                {
                    for (int i = 0; i < rowStride; ++i)
                    {
                        int colSum = 0;
                        if ((uint)y0 < (uint)srcH) colSum += wy0 * horizBuf[y0 * rowStride + i];
                        if ((uint)y1 < (uint)srcH) colSum += wy1 * horizBuf[y1 * rowStride + i];
                        if ((uint)y2 < (uint)srcH) colSum += wy2 * horizBuf[y2 * rowStride + i];
                        if ((uint)y3 < (uint)srcH) colSum += wy3 * horizBuf[y3 * rowStride + i];
                        result[dstBase + i] = (byte)Math.Clamp((colSum + 2048) >> 12, 0, 255);
                    }
                }
            }

            if ((long)height * width >= 65_536)
                Parallel.For(0, height, ComputeVertRow);
            else
                for (int y = 0; y < height; ++y) ComputeVertRow(y);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(ixArr);
            ArrayPool<int>.Shared.Return(phaseXArr);
            ArrayPool<int>.Shared.Return(horizBuf);
        }

        return new MediaRgb(result, width, height);
    }

    private static int[,] CreateCoefficients()
    {
        var result = new int[65, 4];
        for (int phase = 0; phase <= 64; ++phase)
        {
            double t = phase / 64.0, t2 = t * t, t3 = t2 * t;
            result[phase, 0] = (int)(4096 * (-0.5 * t + t2 - 0.5 * t3));
            result[phase, 1] = (int)(4096 * (1 - 2.5 * t2 + 1.5 * t3));
            result[phase, 2] = (int)(4096 * (0.5 * t + 2 * t2 - 1.5 * t3));
            result[phase, 3] = (int)(4096 * (-0.5 * t2 + 0.5 * t3));
        }
        return result;
    }
}
