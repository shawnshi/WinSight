using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace WinSight.App.Services;

/// <summary>
/// Invokes the Windows 11 system Share sheet for a single authorized file or folder.
/// </summary>
public static class WindowsShareService
{
    internal static IntPtr ActiveWindowHandle { get; set; }
    [ComImport]
    [Guid("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDataTransferManagerInterop
    {
        IntPtr GetForWindow([In] IntPtr appWindow, [In] ref Guid riid);
        void ShowShareUIForWindow([In] IntPtr appWindow);
    }

    private static readonly Guid IDataTransferManagerGuid = new("A5CAEE9B-8708-49D1-8D36-67D25A8DA00C");

    public static ActionResult TryShowShareUI(IntPtr hwnd, string path, string displayTitle, bool isFolder)
    {
        if (hwnd == IntPtr.Zero)
            return new ActionResult(false, "当前窗口不支持系统分享面板。");

        bool exists = isFolder ? Directory.Exists(path) : File.Exists(path);
        if (!exists)
            return new ActionResult(false, "目标文件或文件夹不存在，无法分享。");

        try
        {
            var interop = DataTransferManager.As<IDataTransferManagerInterop>();
            var iid = IDataTransferManagerGuid;
            IntPtr dtmPtr = interop.GetForWindow(hwnd, ref iid);
            var manager = WinRT.MarshalInspectable<DataTransferManager>.FromAbi(dtmPtr);
            Marshal.Release(dtmPtr);

            void OnDataRequested(DataTransferManager sender, DataRequestedEventArgs args)
            {
                sender.DataRequested -= OnDataRequested;
                var req = args.Request;
                var deferral = req.GetDeferral();
                _ = PopulateSharePackageAsync(req, deferral, path, displayTitle, isFolder);
            }

            manager.DataRequested += OnDataRequested;
            interop.ShowShareUIForWindow(hwnd);
            return new ActionResult(true, null);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or NotSupportedException or UnauthorizedAccessException)
        {
            return new ActionResult(false, $"无法调起系统分享面板：{ex.Message}");
        }
    }

    private static async Task PopulateSharePackageAsync(
        DataRequest request,
        DataRequestDeferral deferral,
        string path,
        string displayTitle,
        bool isFolder)
    {
        try
        {
            request.Data.Properties.Title = string.IsNullOrWhiteSpace(displayTitle)
                ? Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                : displayTitle;
            request.Data.Properties.Description = path;
            request.Data.SetText(path);

            IStorageItem? item = isFolder
                ? await StorageFolder.GetFolderFromPathAsync(path)
                : await StorageFile.GetFileFromPathAsync(path);
            if (item is not null)
                request.Data.SetStorageItems(new IStorageItem[] { item });
        }
        catch
        {
            // Keep at least the text path when StorageItem fails.
        }
        finally
        {
            try { deferral.Complete(); } catch { }
        }
    }
}
