using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;

namespace WinSight.Infrastructure.Storage;

/// <summary>
/// Transparent zero-dependency Brotli codec for SQLite TEXT/BLOB columns (<c>segments.excerpt</c> and
/// <c>file_anchors.anchors_json</c>), preserving full backward compatibility with plain UTF-8 TEXT rows.
/// </summary>
internal static class StorageTextCodec
{
    private const uint WireMagic = 0x52425357; // "WSBR" little-endian
    private const int HeaderBytes = 8;
    private const int MaxDecodedUtf8Bytes = 16 * 1024 * 1024;
    internal const int MinCompressUtf8Bytes = 192;

    internal static object EncodeForSqlite(string? text)
    {
        if (text is null) return DBNull.Value;
        int maxUtf8 = Encoding.UTF8.GetMaxByteCount(text.Length);
        if (maxUtf8 < MinCompressUtf8Bytes) return text;

        int utf8Len = Encoding.UTF8.GetByteCount(text);
        if (utf8Len < MinCompressUtf8Bytes || utf8Len > MaxDecodedUtf8Bytes) return text;

        byte[] utf8Buf = ArrayPool<byte>.Shared.Rent(utf8Len);
        int maxCompressed = BrotliEncoder.GetMaxCompressedLength(utf8Len);
        byte[] outBuf = ArrayPool<byte>.Shared.Rent(HeaderBytes + maxCompressed);
        try
        {
            int actualUtf8 = Encoding.UTF8.GetBytes(text, utf8Buf);
            if (!BrotliEncoder.TryCompress(utf8Buf.AsSpan(0, actualUtf8), outBuf.AsSpan(HeaderBytes), out int written, quality: 4, window: 18))
                return text;

            int totalBytes = HeaderBytes + written;
            if (totalBytes >= (actualUtf8 * 9) / 10)
                return text;

            var result = new byte[totalBytes];
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0, 4), WireMagic);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4, 4), actualUtf8);
            Buffer.BlockCopy(outBuf, HeaderBytes, result, HeaderBytes, written);
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(utf8Buf);
            ArrayPool<byte>.Shared.Return(outBuf);
        }
    }

    internal static string? Decode(object? value)
    {
        if (value is null || value is DBNull) return null;
        if (value is string s) return s;
        if (value is byte[] bytes)
        {
            if (bytes.Length >= HeaderBytes && BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4)) == WireMagic)
            {
                int uncompressedLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4, 4));
                if (uncompressedLen == 0) return string.Empty;
                long maxAllowedForPayload = Math.Max(65536L, (long)bytes.Length * 1024L);
                if (uncompressedLen <= 0 || uncompressedLen > MaxDecodedUtf8Bytes || uncompressedLen > maxAllowedForPayload)
                    throw new InvalidDataException($"Corrupt WSBR payload: uncompressed length {uncompressedLen} exceeds bounds for {bytes.Length} compressed bytes.");
                byte[] outBuf = ArrayPool<byte>.Shared.Rent(uncompressedLen);
                try
                {
                    if (BrotliDecoder.TryDecompress(bytes.AsSpan(HeaderBytes), outBuf.AsSpan(0, uncompressedLen), out int written) && written == uncompressedLen)
                        return Encoding.UTF8.GetString(outBuf, 0, written);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(outBuf);
                }
                throw new InvalidDataException("Corrupt WSBR payload: Brotli decompression failed.");
            }
            return Encoding.UTF8.GetString(bytes);
        }
        return value.ToString();
    }

    internal static string? ReadString(SqliteDataReader row, int ordinal)
    {
        if (row.IsDBNull(ordinal)) return null;
        object val = row.GetValue(ordinal);
        return Decode(val);
    }

    internal static void BindParameter(SqliteParameter param, string? text)
    {
        var encoded = EncodeForSqlite(text);
        if (encoded is byte[] blob)
        {
            param.SqliteType = SqliteType.Blob;
            param.Value = blob;
        }
        else
        {
            param.SqliteType = SqliteType.Text;
            param.Value = encoded;
        }
    }
}
