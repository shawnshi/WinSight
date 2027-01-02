using System.Buffers.Binary;
using System.IO.Compression;

namespace WinSight.Infrastructure.Media;

internal static class NativeMediaFrameHash
{
    internal static ulong Read(FileStream stream, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Span<byte> header = stackalloc byte[29];
        stream.Position = 0;
        stream.ReadExactly(header);
        var width = checked((int)BinaryPrimitives.ReadUInt32BigEndian(header[16..20]));
        var height = checked((int)BinaryPrimitives.ReadUInt32BigEndian(header[20..24]));
        stream.Position = 0;
        // Single-pass validation + average hash eliminates duplicate PNG/zlib decoding.
        return NativeMediaPng.ValidateAndAverageHash(stream, width, height, NativeMediaSamplingPolicy.MaxEdge, token);
    }

    internal static void Unfilter(Span<byte> row, ReadOnlySpan<byte> previous, int channels, int filter)
    {
        if (filter is < 0 or > 4 || previous.Length != row.Length || channels is not (3 or 4))
            throw new InvalidDataException("Invalid PNG filter parameters.");
        for (var i = 0; i < row.Length; i++)
        {
            var a = i < channels ? 0 : row[i - channels];
            var b = previous[i];
            var c = i < channels ? 0 : previous[i - channels];
            var predictor = filter switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, 4 => Paeth(a, b, c), _ => 0 };
            row[i] = unchecked((byte)(row[i] + predictor));
        }
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
