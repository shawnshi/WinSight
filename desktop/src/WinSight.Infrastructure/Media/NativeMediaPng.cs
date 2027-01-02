using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace WinSight.Infrastructure.Media;

internal static class NativeMediaPng
{
    internal static void Validate(FileStream stream, int width, int height, int maxEdge, CancellationToken cancellationToken) =>
        _ = ValidateCore(stream, width, height, maxEdge, 1024, cancellationToken, computeAverageHash: false);

    internal static void ValidateDocumentPage(FileStream stream, int width, int height, int maxEdge, CancellationToken cancellationToken) =>
        _ = ValidateCore(stream, width, height, maxEdge, 2600, cancellationToken, computeAverageHash: false);

    internal static ulong ValidateAndAverageHash(FileStream stream, int width, int height, int maxEdge, CancellationToken cancellationToken) =>
        ValidateCore(stream, width, height, maxEdge, 1024, cancellationToken, computeAverageHash: true);

    private static ulong ValidateCore(FileStream stream, int width, int height, int maxEdge, int allowedEdge, CancellationToken cancellationToken, bool computeAverageHash)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maxEdge < 64 || maxEdge > allowedEdge || width < 1 || height < 1 || width > maxEdge || height > maxEdge ||
            stream.Length < 33 || stream.Length > maxEdge * (long)maxEdge * 8 + 65536)
            throw new InvalidDataException("N1 PNG size is outside the bounded artifact contract.");
        int totalLen = checked((int)stream.Length);
        byte[] png = ArrayPool<byte>.Shared.Rent(totalLen);
        try
        {
            for (var start = 0; start < totalLen; start += 65536)
            {
                cancellationToken.ThrowIfCancellationRequested();
                stream.ReadExactly(png.AsSpan(start, Math.Min(65536, totalLen - start)));
            }
            if (!png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                throw new InvalidDataException("N1 artifact is not a PNG.");
            MemoryStream? compressed = null;
            int singleIdatOffset = -1;
            int singleIdatLength = 0;
            var channels = 0;
            var interlace = 0;
            var dataSeen = false;
            var dataClosed = false;
            var paletteSeen = false;
            var transparencySeen = false;
            var endSeen = false;
            try
            {
                for (var offset = 8; offset < totalLen;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (totalLen - offset < 12) throw new InvalidDataException("Truncated N1 PNG chunk.");
                    var length = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset, 4));
                    if (length > totalLen - offset - 12) throw new InvalidDataException("Truncated N1 PNG chunk payload.");
                    var type = png.AsSpan(offset + 4, 4);
                    foreach (var value in type)
                        if (value is not (>= (byte)'A' and <= (byte)'Z') and not (>= (byte)'a' and <= (byte)'z'))
                            throw new InvalidDataException("Invalid N1 PNG chunk type.");
                    if ((type[2] & 32) != 0) throw new InvalidDataException("Reserved N1 PNG chunk type bit.");
                    var data = png.AsSpan(offset + 8, (int)length);
                    if (Crc32(png.AsSpan(offset + 4, (int)length + 4), cancellationToken) !=
                        BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset + 8 + (int)length, 4)))
                        throw new InvalidDataException("N1 PNG chunk CRC mismatch.");
                    var id = BinaryPrimitives.ReadUInt32BigEndian(type);
                    if (offset == 8 && id != 0x49484452) throw new InvalidDataException("N1 PNG must begin with IHDR.");
                    if (dataSeen && id != 0x49444154) dataClosed = true;
                    switch (id)
                    {
                        case 0x49484452: // IHDR
                            if (offset != 8 || data.Length != 13 ||
                                BinaryPrimitives.ReadUInt32BigEndian(data[..4]) != width ||
                                BinaryPrimitives.ReadUInt32BigEndian(data[4..8]) != height ||
                                data[8] != 8 || data[9] is not (2 or 6) || data[10] != 0 || data[11] != 0 || data[12] > 1)
                                throw new InvalidDataException("N1 PNG header does not match the frame response.");
                            channels = data[9] == 2 ? 3 : 4;
                            interlace = data[12];
                            break;
                        case 0x504c5445: // PLTE is optional for truecolour, but must precede image data/tRNS.
                            if (paletteSeen || dataSeen || transparencySeen || data.Length is < 3 or > 768 || data.Length % 3 != 0)
                                throw new InvalidDataException("Invalid N1 PNG palette order or size.");
                            paletteSeen = true;
                            break;
                        case 0x74524e53: // tRNS
                            if (transparencySeen || dataSeen || channels != 3 || data.Length != 6 ||
                                data[0] != 0 || data[2] != 0 || data[4] != 0)
                                throw new InvalidDataException("Invalid N1 PNG transparency.");
                            transparencySeen = true;
                            break;
                        case 0x49444154: // IDAT
                            if (dataClosed) throw new InvalidDataException("N1 PNG image data must be consecutive.");
                            dataSeen = true;
                            if (compressed is null && singleIdatOffset < 0)
                            {
                                singleIdatOffset = offset + 8;
                                singleIdatLength = (int)length;
                            }
                            else
                            {
                                if (compressed is null)
                                {
                                    compressed = new MemoryStream(Math.Max(singleIdatLength + (int)length, 4096));
                                    if (singleIdatLength > 0)
                                        compressed.Write(png.AsSpan(singleIdatOffset, singleIdatLength));
                                }
                                compressed.Write(data);
                            }
                            break;
                        case 0x49454e44: // IEND
                            var totalCompressedLength = compressed is not null ? compressed.Length : singleIdatLength;
                            if (!dataSeen || totalCompressedLength == 0 || data.Length != 0 || offset + 12 != totalLen)
                                throw new InvalidDataException("Invalid N1 PNG termination.");
                            endSeen = true;
                            break;
                        default:
                            if ((type[0] & 32) == 0) throw new InvalidDataException("Unknown critical N1 PNG chunk.");
                            break;
                    }
                    offset += (int)length + 12;
                }
                if (!endSeen) throw new InvalidDataException("N1 PNG is missing IEND.");
                byte[] zlibBytes = compressed is not null ? compressed.GetBuffer() : png;
                int zlibOffset = compressed is not null ? 0 : singleIdatOffset;
                int zlibLength = compressed is not null ? checked((int)compressed.Length) : singleIdatLength;
                return ValidateScanlines(zlibBytes, zlibOffset, zlibLength, width, height, channels, interlace, cancellationToken, computeAverageHash);
            }
            finally
            {
                compressed?.Dispose();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(png);
        }
    }

    private static readonly uint[] Crc32Table8 = BuildCrc32Table8();

    private static uint[] BuildCrc32Table8()
    {
        var table = new uint[8 * 256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
                c = (c & 1) != 0 ? 0xedb88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        for (int t = 1; t < 8; t++)
        {
            int prevOff = (t - 1) * 256;
            int curOff = t * 256;
            for (int i = 0; i < 256; i++)
            {
                uint prev = table[prevOff + i];
                table[curOff + i] = (prev >> 8) ^ table[prev & 0xff];
            }
        }
        return table;
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes, CancellationToken cancellationToken)
    {
        uint crc = uint.MaxValue;
        var table = Crc32Table8;
        for (int offset = 0; offset < bytes.Length; offset += 4096)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = bytes.Slice(offset, Math.Min(4096, bytes.Length - offset));
            int i = 0;
            while (i <= chunk.Length - 8)
            {
                uint one = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(i, 4)) ^ crc;
                uint two = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(i + 4, 4));
                crc = table[7 * 256 + (one & 0xff)]
                    ^ table[6 * 256 + ((one >> 8) & 0xff)]
                    ^ table[5 * 256 + ((one >> 16) & 0xff)]
                    ^ table[4 * 256 + (one >> 24)]
                    ^ table[3 * 256 + (two & 0xff)]
                    ^ table[2 * 256 + ((two >> 8) & 0xff)]
                    ^ table[1 * 256 + ((two >> 16) & 0xff)]
                    ^ table[two >> 24];
                i += 8;
            }
            for (; i < chunk.Length; i++)
                crc = table[(crc ^ chunk[i]) & 0xff] ^ (crc >> 8);
        }
        return ~crc;
    }

    private static readonly Vector256<sbyte> Adler32ByteWeights = Vector256.Create(
        32, 31, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17,
        16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void UpdateAdler32(ReadOnlySpan<byte> data, ref uint a, ref uint b, ref int nmaxRemaining)
    {
        int pos = 0;
        bool useAvx2 = Avx2.IsSupported;
        while (pos < data.Length)
        {
            int take = Math.Min(data.Length - pos, nmaxRemaining);
            var slice = data.Slice(pos, take);
            int i = 0;
            if (useAvx2 && slice.Length >= 32)
            {
                var vAccA = Vector256<int>.Zero;
                var vSumAccA = Vector256<int>.Zero;
                var vWeighted = Vector256<int>.Zero;
                var vWeights = Adler32ByteWeights;
                ref byte baseRef = ref MemoryMarshal.GetReference(slice);
                int limit = slice.Length - 31;
                for (; i < limit; i += 32)
                {
                    var v = Vector256.LoadUnsafe(ref baseRef, (nuint)i);
                    vSumAccA = Avx2.Add(vSumAccA, vAccA);
                    var sad = Avx2.SumAbsoluteDifferences(v, Vector256<byte>.Zero).AsInt32();
                    vAccA = Avx2.Add(vAccA, sad);
                    var prod16 = Avx2.MultiplyAddAdjacent(v, vWeights);
                    var prod32 = Avx2.MultiplyAddAdjacent(prod16, Vector256<short>.One);
                    vWeighted = Avx2.Add(vWeighted, prod32);
                }

                uint deltaA = (uint)Vector256.Sum(vAccA);
                uint sumPrevA = (uint)Vector256.Sum(vSumAccA);
                uint weightedSum = (uint)Vector256.Sum(vWeighted);
                b += (uint)i * a + sumPrevA * 32u + weightedSum;
                a += deltaA;
            }
            for (; i <= slice.Length - 8; i += 8)
            {
                uint d0 = slice[i], d1 = slice[i + 1], d2 = slice[i + 2], d3 = slice[i + 3];
                uint d4 = slice[i + 4], d5 = slice[i + 5], d6 = slice[i + 6], d7 = slice[i + 7];
                b += a * 8 + d0 * 8 + d1 * 7 + d2 * 6 + d3 * 5 + d4 * 4 + d5 * 3 + d6 * 2 + d7;
                a += d0 + d1 + d2 + d3 + d4 + d5 + d6 + d7;
            }
            for (; i < slice.Length; i++)
            {
                a += slice[i];
                b += a;
            }
            pos += take;
            nmaxRemaining -= take;
            if (nmaxRemaining == 0)
            {
                a %= 65521;
                b %= 65521;
                nmaxRemaining = 5552;
            }
        }
    }

    private static ulong ValidateScanlines(byte[] compressed, int startOffset, int length, int width, int height, int channels, int interlace,
        CancellationToken cancellationToken, bool computeAverageHash)
    {
        if (length < 6 || (compressed[startOffset] & 15) != 8 || (compressed[startOffset] >> 4) > 7 ||
            ((compressed[startOffset] << 8) | compressed[startOffset + 1]) % 31 != 0 || (compressed[startOffset + 1] & 32) != 0)
            throw new InvalidDataException("Invalid N1 PNG zlib header.");
        using var input = new ExactZlibInput(compressed, startOffset, length, cancellationToken);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress, leaveOpen: true);
        byte[] outBuf = ArrayPool<byte>.Shared.Rent(65536);
        byte[]? pixels = computeAverageHash ? new byte[checked(width * height * channels)] : null;
        try
        {
            int bufPos = 0, bufLen = 0;
            uint a = 1, b = 0;
            int nmaxRemaining = 5552;

            bool Refill()
            {
                cancellationToken.ThrowIfCancellationRequested();
                bufPos = 0;
                bufLen = zlib.Read(outBuf, 0, outBuf.Length);
                if (bufLen <= 0) return false;
                UpdateAdler32(outBuf.AsSpan(0, bufLen), ref a, ref b, ref nmaxRemaining);
                return true;
            }

            // Adam7 includes seven independently filtered passes; empty passes have no filter byte.
            ReadOnlySpan<int> x = [0, 4, 0, 2, 0, 1, 0], y = [0, 0, 4, 0, 2, 0, 1];
            ReadOnlySpan<int> dx = [8, 8, 4, 4, 2, 2, 1], dy = [8, 8, 8, 4, 4, 2, 2];
            for (var pass = 0; pass < (interlace == 0 ? 1 : 7); pass++)
            {
                var w = interlace == 0 ? width : (width - x[pass] + dx[pass] - 1) / dx[pass];
                var h = interlace == 0 ? height : (height - y[pass] + dy[pass] - 1) / dy[pass];
                if (w <= 0 || h <= 0) continue;
                int rowPayload = checked(w * channels);
                byte[]? prevRow = pixels is not null ? new byte[rowPayload] : null;
                byte[]? curRow = pixels is not null ? new byte[rowPayload] : null;
                for (var line = 0; line < h; line++)
                {
                    if ((line & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
                    if (bufPos >= bufLen && !Refill())
                        throw new InvalidDataException("Invalid N1 PNG scanline filter or truncated image data.");
                    byte filter = outBuf[bufPos++];
                    if (filter > 4)
                        throw new InvalidDataException("Invalid N1 PNG scanline filter or truncated image data.");
                    int remaining = rowPayload;
                    int dstPos = 0;
                    while (remaining > 0)
                    {
                        if (bufPos >= bufLen && !Refill())
                            throw new InvalidDataException("Truncated N1 PNG scanline.");
                        int take = Math.Min(remaining, bufLen - bufPos);
                        if (curRow is not null)
                        {
                            Buffer.BlockCopy(outBuf, bufPos, curRow, dstPos, take);
                            dstPos += take;
                        }
                        bufPos += take;
                        remaining -= take;
                    }
                    if (pixels is not null && curRow is not null && prevRow is not null)
                    {
                        NativeMediaFrameHash.Unfilter(curRow, prevRow, channels, filter);
                        int yOff = y[pass] + line * dy[pass];
                        for (var px = 0; px < w; px++)
                            curRow.AsSpan(px * channels, channels).CopyTo(pixels.AsSpan((yOff * width + x[pass] + px * dx[pass]) * channels, channels));
                        (prevRow, curRow) = (curRow, prevRow);
                    }
                }
            }
            if (bufPos < bufLen)
                throw new InvalidDataException("N1 PNG image data contains trailing decompressed bytes.");
            a %= 65521;
            b %= 65521;
            if (zlib.ReadByte() != -1 || input.BytesRead != length ||
                BinaryPrimitives.ReadUInt32BigEndian(compressed.AsSpan(startOffset + length - 4, 4)) != (b << 16 | a))
                throw new InvalidDataException("N1 PNG image data has an invalid checksum, extent or zlib termination.");
            return pixels is not null ? NativeMediaSamplingPolicy.AverageHash(pixels, width, height, channels) : 0UL;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(outBuf);
        }
    }

    // .NET inflate can read ahead or return EOF on truncated input. Bulk-feeding up to the 5-byte tail
    // and then metering 1 byte at a time catches both truncation and trailing bytes in a single pass.
    private sealed class ExactZlibInput(byte[] bytes, int startOffset, int length, CancellationToken cancellationToken) : Stream
    {
        private readonly int tailStart = Math.Max(0, length - 5);
        internal int BytesRead { get; private set; }
        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            cancellationToken.ThrowIfCancellationRequested();
            if (BytesRead == length) throw new InvalidDataException("Truncated N1 PNG zlib stream.");
            int count = BytesRead < tailStart
                ? Math.Min(buffer.Length, tailStart - BytesRead)
                : 1;
            bytes.AsSpan(startOffset + BytesRead, count).CopyTo(buffer);
            BytesRead += count;
            return count;
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
