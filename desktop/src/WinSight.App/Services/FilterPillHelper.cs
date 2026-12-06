using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace WinSight.App.Services;

internal static class FilterPillHelper
{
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

    public static void NudgeHorizontalScroll(ScrollViewer? scrollViewer, double delta = 180)
    {
        if (scrollViewer is null) return;
        var next = Math.Clamp(scrollViewer.HorizontalOffset + delta, 0, scrollViewer.ScrollableWidth);
        scrollViewer.ChangeView(next, null, null);
    }
}
