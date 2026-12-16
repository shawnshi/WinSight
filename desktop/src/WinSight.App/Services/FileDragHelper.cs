using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Microsoft.UI.Xaml.Controls;
using WinSight.App.ViewModels;
using WinSight.Core.Diagnostics;

namespace WinSight.App.Services;

internal static class FileDragHelper
{
    public static bool ConfigureDrag(DragItemsStartingEventArgs e)
    {
        var items = e.Items.OfType<SearchItemViewModel>()
            .Where(i => File.Exists(i.Path) || (i.IsFolder && Directory.Exists(i.Path)))
            .ToArray();
        if (items.Length == 0)
        {
            e.Cancel = true;
            return false;
        }

        e.Data.RequestedOperation = DataPackageOperation.Copy;
        e.Data.SetText(string.Join(Environment.NewLine, items.Select(i => i.Path)));
        e.Data.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var deferral = request.GetDeferral();
            try
            {
                var storageItems = new List<IStorageItem>();
                foreach (var item in items)
                {
                    try
                    {
                        if (item.IsFolder)
                            storageItems.Add(await StorageFolder.GetFolderFromPathAsync(item.Path));
                        else
                            storageItems.Add(await StorageFile.GetFileFromPathAsync(item.Path));
                    }
                    catch { }
                }
                if (storageItems.Count > 0) request.SetData(storageItems);
            }
            catch (Exception ex) { AppLog.Warn("FileDragHelper.ConfigureDrag.SetDataProvider", ex); }
            finally
            {
                try { deferral.Complete(); } catch { }
            }
        });
        return true;
    }
}
