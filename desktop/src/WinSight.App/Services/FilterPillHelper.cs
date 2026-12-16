using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace WinSight.App.Services;

internal static class FilterPillHelper
{
    private static readonly IReadOnlyDictionary<string, string> BaseLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["all"] = "全部",
        ["folder"] = "文件夹",
        ["doc"] = "文档",
        ["pdf"] = "PDF",
        ["image"] = "图片",
        ["screenshot"] = "截图",
        ["audio"] = "音频",
        ["video"] = "视频",
        ["code"] = "代码"
    };

    public static void ApplyKindPillSelection(Panel? pillPanel, string? selectedKind)
    {
        if (pillPanel is null) return;
        var activeTag = string.IsNullOrEmpty(selectedKind) ? "all" : selectedKind;

        foreach (var child in pillPanel.Children)
        {
            if (child is ToggleButton toggle && toggle.Tag is string tag)
            {
                bool isSelected = string.Equals(tag, activeTag, StringComparison.OrdinalIgnoreCase);
                if (toggle.IsChecked != isSelected)
                    toggle.IsChecked = isSelected;
                AutomationProperties.SetItemStatus(toggle, isSelected ? "已选中" : "未选中");
            }
        }
    }

    public static void ApplyFacetCounts(Panel? pillPanel, IReadOnlyDictionary<string, int>? counts, string? selectedKind)
    {
        if (pillPanel is null) return;
        var activeTag = string.IsNullOrEmpty(selectedKind) ? "all" : selectedKind;

        foreach (var child in pillPanel.Children)
        {
            if (child is not ToggleButton toggle || toggle.Tag is not string tag) continue;
            var baseLabel = BaseLabels.GetValueOrDefault(tag, tag);
            bool isActive = string.Equals(tag, activeTag, StringComparison.OrdinalIgnoreCase);

            if (counts is null)
            {
                toggle.Content = baseLabel;
                bool hiddenByDefault = tag is "audio" or "video";
                toggle.Visibility = !hiddenByDefault || isActive ? Visibility.Visible : Visibility.Collapsed;
                continue;
            }

            if (string.Equals(tag, "all", StringComparison.OrdinalIgnoreCase))
            {
                int total = counts.GetValueOrDefault("all");
                toggle.Content = total > 0 ? $"{baseLabel} {total}" : baseLabel;
                toggle.Visibility = Visibility.Visible;
                continue;
            }

            int count = counts.GetValueOrDefault(tag);
            if (count > 0 || isActive)
            {
                toggle.Content = count > 0 ? $"{baseLabel} {count}" : baseLabel;
                toggle.Visibility = Visibility.Visible;
            }
            else
            {
                toggle.Content = baseLabel;
                toggle.Visibility = Visibility.Collapsed;
            }
        }
    }

    public static void NudgeHorizontalScroll(ScrollViewer? scrollViewer, double delta = 180)
    {
        if (scrollViewer is null) return;
        var next = Math.Clamp(scrollViewer.HorizontalOffset + delta, 0, scrollViewer.ScrollableWidth);
        scrollViewer.ChangeView(next, null, null);
    }
}
