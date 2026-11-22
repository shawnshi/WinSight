using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using WinSight.Core.Diagnostics;

namespace WinSight.App.Services;

internal static class UiErrorGuard
{
    internal static bool TrySetClipboard(DataPackage package, string context, out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(package);
        try
        {
            Clipboard.SetContent(package);
            errorMessage = null;
            return true;
        }
        catch (COMException ex)
        {
            AppLog.Warn($"clipboard set failed ({context})", ex);
            errorMessage = ex.Message;
            return false;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            AppLog.Warn($"clipboard set failed ({context})", ex);
            errorMessage = ex.Message;
            return false;
        }
    }

    internal static bool TrySetClipboardText(string text, string context, out string? errorMessage)
    {
        var package = new DataPackage();
        package.SetText(text);
        return TrySetClipboard(package, context, out errorMessage);
    }

    internal static async Task<BitmapImage?> LoadUnlockedBitmapAsync(string filePath, int decodePixelWidth, CancellationToken cancellationToken)
    {
        const long MaxPreviewImageBytes = 64L * 1024 * 1024;
        var bytes = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
            if (stream.Length <= 0 || stream.Length > MaxPreviewImageBytes)
                return null;
            var buffer = new byte[(int)stream.Length];
            int total = 0;
            while (total < buffer.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = stream.Read(buffer, total, buffer.Length - total);
                if (read == 0) break;
                total += read;
            }
            return total == buffer.Length ? buffer : buffer[..total];
        }, cancellationToken);

        if (bytes is null || bytes.Length == 0) return null;
        cancellationToken.ThrowIfCancellationRequested();
        using var mem = new InMemoryRandomAccessStream();
        await mem.WriteAsync(bytes.AsBuffer()).AsTask(cancellationToken);
        mem.Seek(0);
        cancellationToken.ThrowIfCancellationRequested();
        var bmp = new BitmapImage { DecodePixelWidth = decodePixelWidth };
        await bmp.SetSourceAsync(mem).AsTask(cancellationToken);
        return bmp;
    }

    internal static async Task RunSafeAsync(Func<Task> action, string context, Action<string>? reportError = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        try
        {
            await action();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error($"unhandled UI async failure ({context})", ex);
            try { reportError?.Invoke(ex.Message); }
            catch (Exception notifyEx) { AppLog.Warn($"error report callback failed ({context})", notifyEx); }
        }
    }
}
