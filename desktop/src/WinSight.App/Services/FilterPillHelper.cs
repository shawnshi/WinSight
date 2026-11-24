using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace WinSight.App.Services;

internal static class FilterPillHelper
{
    public static void ApplyKindPillSelection(Panel? pillPanel, string? selectedKind)
    {
        if (pillPanel is null) return;
        var activeTag = string.IsNullOrEmpty(selectedKind) ? "all" : selectedKind;

        var accentBg = ResolveBrush(pillPanel, "AccentFillColorDefaultBrush");
        var accentFg = ResolveBrush(pillPanel, "TextOnAccentFillColorPrimaryBrush");
        var idleBg = ResolveBrush(pillPanel, "ControlAltFillColorSecondaryBrush");
        var idleFg = ResolveBrush(pillPanel, "TextFillColorPrimaryBrush");
        var idleBorder = ResolveBrush(pillPanel, "ControlStrokeColorDefaultBrush");
        var activeBorder = ResolveBrush(pillPanel, "AccentFillColorDefaultBrush");

        foreach (var child in pillPanel.Children)
        {
            if (child is not Button btn || btn.Tag is not string tag) continue;
            bool isSelected = string.Equals(tag, activeTag, StringComparison.OrdinalIgnoreCase);
            btn.Background = isSelected ? accentBg : idleBg;
            btn.Foreground = isSelected ? accentFg : idleFg;
            btn.BorderBrush = isSelected ? activeBorder : idleBorder;
            btn.FontWeight = isSelected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(btn, isSelected ? "已选中" : "未选中");
        }
    }

    public static void NudgeHorizontalScroll(ScrollViewer? scrollViewer, double delta = 180)
    {
        if (scrollViewer is null) return;
        var next = Math.Clamp(scrollViewer.HorizontalOffset + delta, 0, scrollViewer.ScrollableWidth);
        scrollViewer.ChangeView(next, null, null);
    }

    private static Brush? ResolveBrush(FrameworkElement anchor, string key)
    {
        if (anchor.Resources.TryGetValue(key, out var local) && local is Brush lb) return lb;
        if (Application.Current?.Resources.TryGetValue(key, out var app) == true && app is Brush ab) return ab;
        return null;
    }
}
