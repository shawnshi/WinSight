using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;
using WinSight.App.ViewModels;
using WinSight.Core.Diagnostics;

namespace WinSight.App.Services;

/// <summary>
/// Context-aware workflow actions (Action Palette MenuFlyout, image bitmap clipboard copy,
/// and opening Windows Terminal / CMD in the selected file's directory).
/// </summary>
internal static class WorkflowActionHelper
{
    public static async Task<(bool Success, string? Error)> TryCopyImageBitmapAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return (false, "图片文件不存在或尚未同步到本地。");

        try
        {
            var file = await StorageFile.GetFileFromPathAsync(filePath);
            var pkg = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            pkg.SetBitmap(RandomAccessStreamReference.CreateFromFile(file));
            if (UiErrorGuard.TrySetClipboard(pkg, "WorkflowActionHelper.CopyImage", out var err))
                return (true, null);
            return (false, err ?? "剪贴板写入失败");
        }
        catch (Exception ex)
        {
            AppLog.Warn("copy image bitmap failed", ex);
            return (false, ex.Message);
        }
    }

    public static (bool Success, string? Error) TryOpenTerminalInFolder(string path, bool isFolder)
    {
        var dir = CitationFormatter.ResolveTargetDirectory(path, isFolder);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return (false, "目标目录不存在或不可访问。");

        try
        {
            Process.Start(new ProcessStartInfo("wt.exe")
            {
                Arguments = $"-d \"{dir}\"",
                UseShellExecute = true
            });
            return (true, null);
        }
        catch (Win32Exception)
        {
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe")
                {
                    Arguments = $"/k cd /d \"{dir}\"",
                    UseShellExecute = true
                });
                return (true, null);
            }
            catch (Exception fallbackEx)
            {
                AppLog.Warn("open terminal fallback failed", fallbackEx);
                return (false, fallbackEx.Message);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("open terminal failed", ex);
            return (false, ex.Message);
        }
    }

    public static MenuFlyout BuildActionMenuFlyout(
        SearchItemViewModel item,
        ParsedSpreadsheetTable? spreadsheetTable,
        Action onOpen,
        Action onReveal,
        Action onCopyPath,
        Action onCopyCitation,
        Action onCopyExcerpt,
        Action? onPreview,
        Action? onCopyTsv,
        Action? onCopyMarkdown,
        Action? onCopyImage,
        Action? onScopeFolder,
        Action onOpenTerminal,
        Action? onShare)
    {
        var flyout = new MenuFlyout
        {
            Placement = FlyoutPlacementMode.TopEdgeAlignedRight
        };

        flyout.Items.Add(MakeItem("打开并定位", "\uE8A7", "Enter", onOpen));
        flyout.Items.Add(MakeItem("在资源管理器中显示", "\uED25", "Ctrl+Enter", onReveal));

        if (item.IsFolder && onScopeFolder is not null)
            flyout.Items.Add(MakeItem("限定在此目录内搜索", "\uE8B7", "Tab", onScopeFolder));

        if (!item.IsFolder && onPreview is not null && item.PreviewActionVisibility == Visibility.Visible)
            flyout.Items.Add(MakeItem("页图与 OCR 预览", "\uE8A5", "Space", onPreview));

        flyout.Items.Add(new MenuFlyoutSeparator());

        flyout.Items.Add(MakeItem("复制完整路径", "\uE8C8", "Ctrl+C", onCopyPath));

        if (!string.IsNullOrWhiteSpace(item.Excerpt))
        {
            flyout.Items.Add(MakeItem("复制带出处引用", "\uE8F2", "Ctrl+Shift+Y", onCopyCitation));
            flyout.Items.Add(MakeItem("复制命中摘要", "\uE8C8", "Ctrl+Shift+C", onCopyExcerpt));
        }

        if (spreadsheetTable is not null && onCopyTsv is not null)
            flyout.Items.Add(MakeItem("复制表格 (TSV)", "\uF0E2", null, onCopyTsv));

        if (spreadsheetTable is not null && onCopyMarkdown is not null)
            flyout.Items.Add(MakeItem("复制 Markdown 表格", "\uE8A1", null, onCopyMarkdown));

        if (item.IsImageVisibility == Visibility.Visible && onCopyImage is not null)
            flyout.Items.Add(MakeItem("复制图片到剪贴板", "\uEB9F", null, onCopyImage));

        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(MakeItem("在终端中打开所在目录", "\uE756", null, onOpenTerminal));

        if (onShare is not null)
            flyout.Items.Add(MakeItem("系统分享", "\uE72D", null, onShare));

        return flyout;
    }

    private static MenuFlyoutItem MakeItem(string text, string glyph, string? shortcutHint, Action handler)
    {
        var item = new MenuFlyoutItem
        {
            Text = text,
            Icon = new FontIcon { Glyph = glyph }
        };
        if (!string.IsNullOrEmpty(shortcutHint))
            item.KeyboardAcceleratorTextOverride = shortcutHint;
        item.Click += (_, _) => handler();
        return item;
    }
}
