using System.Text.Json;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace WinSight.InferenceHost;

internal sealed record NativePdfPageResult(int Protocol, string InputPath, int PageNumber, uint PageCount,
    uint PixelWidth, uint PixelHeight, string RenderPolicy, string Artifact);

internal static partial class NativeMediaCommand
{
    private const string PdfRenderPolicy = "winrt-pdf-dip-normalized-v1";
    private static double cachedPdfDipRatio;
    internal static async Task<NativePdfPageResult> RenderPdfPageRequestAsync(string requestPath, CancellationToken token = default)
    {
        using var requestLease = OpenPinnedFile(ValidateLocalPath(requestPath, GetDriveType), MaxRequestBytes);
        var bytes = new byte[checked((int)requestLease.Length)];
        await requestLease.ReadExactlyAsync(bytes, token);
        using var json = JsonDocument.Parse(bytes);
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("PDF page request must be an object.");
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in json.RootElement.EnumerateObject())
            if (property.Name is not ("protocol" or "inputPath" or "outputDirectory" or "pageNumber" or "maxEdge") || !fields.TryAdd(property.Name, property.Value))
                throw new JsonException("Unknown/duplicate PDF page request member.");
        if (fields.Count != 5 || !fields["protocol"].TryGetInt32(out var protocol) || protocol != 1
            || !fields["pageNumber"].TryGetInt32(out var number) || number is < 1 or > 5000
            || !fields["maxEdge"].TryGetInt32(out var edge) || edge is < 256 or > 2600)
            throw new JsonException("Invalid PDF page protocol/number/edge.");
        if (fields["inputPath"].ValueKind != JsonValueKind.String || fields["outputDirectory"].ValueKind != JsonValueKind.String)
            throw new JsonException("PDF page paths must be strings.");
        var sourcePath = ValidateLocalPath(fields["inputPath"].GetString()!, GetDriveType);
        var outputPath = ValidateLocalPath(fields["outputDirectory"].GetString()!, GetDriveType);
        ValidateAncestors(outputPath, includeLeaf: false);
        if (Path.Exists(outputPath)) throw new IOException("PDF output directory must be new.");
        using var sourcePin = OpenPinnedFile(sourcePath, MaxPreviewInputBytes);
        var document = await LoadPdfSafeAsync(sourcePath, sourcePin.Length, token);
        if (number > document.PageCount) throw new ArgumentOutOfRangeException(nameof(number), "PDF page is outside the source.");
        using var page = document.GetPage((uint)(number - 1));
        var (width, height) = await RenderPdfPageToOutputAsync(page, edge, outputPath, token);
        return new(1, sourcePath, number, document.PageCount, width, height, PdfRenderPolicy, "page.png");
    }

    internal static async Task<PdfDocument> LoadPdfSafeAsync(string path, long size, CancellationToken token)
    {
        var (doc, _) = await LoadPdfSafeWithStreamAsync(path, size, token).ConfigureAwait(false);
        return doc;
    }

    internal static async Task<(PdfDocument Document, IDisposable? Stream)> LoadPdfSafeWithStreamAsync(string path, long size, CancellationToken token)
    {
        if (size is > 0 and <= 64L * 1024 * 1024)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var memStream = new InMemoryRandomAccessStream();
            try
            {
                await RandomAccessStream.CopyAsync(fs.AsInputStream(), memStream).AsTask(token).ConfigureAwait(false);
                memStream.Seek(0);
                var doc = await PdfDocument.LoadFromStreamAsync(memStream).AsTask(token).ConfigureAwait(false);
                return (doc, memStream);
            }
            catch
            {
                memStream.Dispose();
                throw;
            }
        }
        var source = await StorageFile.GetFileFromPathAsync(path).AsTask(token).ConfigureAwait(false);
        var fileDoc = await PdfDocument.LoadFromFileAsync(source).AsTask(token).ConfigureAwait(false);
        return (fileDoc, null);
    }

    internal static async Task<(uint Width, uint Height)> RenderPdfPageToOutputAsync(PdfPage page, int edge, string outputPath, CancellationToken token, bool createDirectory = true)
    {
        var size = page.Size;
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0)
            throw new InvalidDataException("PDF page has invalid display dimensions.");
        var scale = edge / Math.Max(size.Width, size.Height);
        var width = Math.Max(1u, (uint)Math.Round(size.Width * scale));
        var height = Math.Max(1u, (uint)Math.Round(size.Height * scale));
        double ratio = Volatile.Read(ref cachedPdfDipRatio);
        if (!(ratio > 0))
        {
            using var measure = new InMemoryRandomAccessStream();
            uint measureWidth = Math.Max(1u, (uint)Math.Round(size.Width * 256 / Math.Max(size.Width, size.Height)));
            uint measureHeight = Math.Max(1u, (uint)Math.Round(size.Height * 256 / Math.Max(size.Width, size.Height)));
            await page.RenderToStreamAsync(measure, new PdfPageRenderOptions
            { DestinationWidth = measureWidth, DestinationHeight = measureHeight, IsIgnoringHighContrast = true }).AsTask(token);
            var measured = await BitmapDecoder.CreateAsync(measure).AsTask(token);
            ValidatePdfRaster(measure, measured);
            ratio = Math.Max((double)measured.PixelWidth / measureWidth, (double)measured.PixelHeight / measureHeight);
            if (!double.IsFinite(ratio) || ratio <= 0) throw new InvalidDataException("PDF raster scale is invalid.");
            Volatile.Write(ref cachedPdfDipRatio, ratio);
        }
        using var rendered = new InMemoryRandomAccessStream();
        // Render destinations are DIPs. A small first render measures the host scale; canonical pixels are encoded below.
        await page.RenderToStreamAsync(rendered, new PdfPageRenderOptions
        {
            DestinationWidth = Math.Max(1u, (uint)Math.Round(width / ratio)),
            DestinationHeight = Math.Max(1u, (uint)Math.Round(height / ratio)),
            IsIgnoringHighContrast = true,
            BitmapEncoderId = BitmapEncoder.PngEncoderId
        }).AsTask(token);
        var decoder = await BitmapDecoder.CreateAsync(rendered).AsTask(token);
        ValidatePdfRaster(rendered, decoder);
        var folder = createDirectory
            ? await CreateOutputAsync(outputPath, token)
            : await StorageFolder.GetFolderFromPathAsync(outputPath).AsTask(token);
        var output = await folder.CreateFileAsync("page.png", CreationCollisionOption.FailIfExists).AsTask(token);
        if (decoder.PixelWidth == width && decoder.PixelHeight == height
            && decoder.DecoderInformation.CodecId == BitmapDecoder.PngDecoderId)
        {
            rendered.Seek(0);
            using var stream = await output.OpenAsync(FileAccessMode.ReadWrite).AsTask(token);
            await RandomAccessStream.CopyAsync(rendered, stream).AsTask(token);
            await stream.FlushAsync().AsTask(token);
        }
        else
        {
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                new BitmapTransform { ScaledWidth = width, ScaledHeight = height }, ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(token);
            using var stream = await output.OpenAsync(FileAccessMode.ReadWrite).AsTask(token);
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsTask(token);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync().AsTask(token);
        }
        token.ThrowIfCancellationRequested();
        return (width, height);
    }

    internal static async Task<(SoftwareBitmap Bitmap, uint Width, uint Height)> RenderPdfPageToBitmapAsync(
        PdfPage page, int edge, CancellationToken token)
    {
        var size = page.Size;
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0)
            throw new InvalidDataException("PDF page has invalid display dimensions.");
        var scale = edge / Math.Max(size.Width, size.Height);
        var width = Math.Max(1u, (uint)Math.Round(size.Width * scale));
        var height = Math.Max(1u, (uint)Math.Round(size.Height * scale));
        double ratio = Volatile.Read(ref cachedPdfDipRatio);
        if (!(ratio > 0))
        {
            using var measure = new InMemoryRandomAccessStream();
            uint measureWidth = Math.Max(1u, (uint)Math.Round(size.Width * 256 / Math.Max(size.Width, size.Height)));
            uint measureHeight = Math.Max(1u, (uint)Math.Round(size.Height * 256 / Math.Max(size.Width, size.Height)));
            await page.RenderToStreamAsync(measure, new PdfPageRenderOptions
            { DestinationWidth = measureWidth, DestinationHeight = measureHeight, IsIgnoringHighContrast = true }).AsTask(token);
            var measured = await BitmapDecoder.CreateAsync(measure).AsTask(token);
            ValidatePdfRaster(measure, measured);
            ratio = Math.Max((double)measured.PixelWidth / measureWidth, (double)measured.PixelHeight / measureHeight);
            if (!double.IsFinite(ratio) || ratio <= 0) throw new InvalidDataException("PDF raster scale is invalid.");
            Volatile.Write(ref cachedPdfDipRatio, ratio);
        }
        using var rendered = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(rendered, new PdfPageRenderOptions
        {
            DestinationWidth = Math.Max(1u, (uint)Math.Round(width / ratio)),
            DestinationHeight = Math.Max(1u, (uint)Math.Round(height / ratio)),
            IsIgnoringHighContrast = true,
            BitmapEncoderId = BitmapEncoder.PngEncoderId
        }).AsTask(token);
        var decoder = await BitmapDecoder.CreateAsync(rendered).AsTask(token);
        ValidatePdfRaster(rendered, decoder);
        var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform { ScaledWidth = width, ScaledHeight = height }, ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask(token);
        return (bitmap, width, height);
    }

    internal static async Task SavePdfBitmapAsPngAsync(
        SoftwareBitmap bitmap, string outputPath, CancellationToken token, bool createDirectory = true)
    {
        var folder = createDirectory
            ? await CreateOutputAsync(outputPath, token)
            : await StorageFolder.GetFolderFromPathAsync(outputPath).AsTask(token);
        var output = await folder.CreateFileAsync("page.png", CreationCollisionOption.FailIfExists).AsTask(token);
        using var stream = await output.OpenAsync(FileAccessMode.ReadWrite).AsTask(token);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsTask(token);
        using var ignoredAlpha = SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
        encoder.SetSoftwareBitmap(ignoredAlpha);
        await encoder.FlushAsync().AsTask(token);
        token.ThrowIfCancellationRequested();
    }

    private static void ValidatePdfRaster(IRandomAccessStream stream, BitmapDecoder decoder)
    {
        if (stream.Size > 64UL * 1024 * 1024 || decoder.PixelWidth == 0 || decoder.PixelHeight == 0
            || decoder.PixelWidth > 8192 || decoder.PixelHeight > 8192 || (ulong)decoder.PixelWidth * decoder.PixelHeight > 16_000_000)
            throw new InvalidDataException("Native PDF raster exceeds compressed/pixel bounds.");
    }
}
