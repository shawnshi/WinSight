using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WinSight.App.ViewModels;

namespace WinSight.App.Services;

internal static class SpreadsheetGridBuilder
{
    public static bool IsSpreadsheetItem(SearchItemViewModel? item) =>
        item is not null && SpreadsheetExcerptParser.IsSpreadsheetPath(item.Path, item.Hit.Source?.Location.Type);

    public static void Populate(Grid? grid, ParsedSpreadsheetTable table, string? query, FrameworkElement? themeAnchor = null)
    {
        if (grid is null) return;
        grid.Children.Clear();
        grid.RowDefinitions.Clear();
        grid.ColumnDefinitions.Clear();

        for (int c = 0; c < table.Headers.Count; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int r = 0; r < table.Rows.Count; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var headerBg = ResolveBrush(themeAnchor ?? grid, "ControlAltFillColorSecondaryBrush");
        var stripeBg = ResolveBrush(themeAnchor ?? grid, "ControlAltFillColorTertiaryBrush");
        var borderBrush = ResolveBrush(themeAnchor ?? grid, "DividerStrokeColorDefaultBrush");
        var secondaryFg = ResolveBrush(themeAnchor ?? grid, "TextFillColorSecondaryBrush");
        var primaryFg = ResolveBrush(themeAnchor ?? grid, "TextFillColorPrimaryBrush");

        // Header cells
        for (int c = 0; c < table.Headers.Count; c++)
        {
            var tb = new TextBlock
            {
                Text = table.Headers[c],
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = secondaryFg,
                MaxWidth = 220,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            };
            ToolTipService.SetToolTip(tb, table.Headers[c]);
            var cell = new Border
            {
                Background = headerBg,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(0, 0, c < table.Headers.Count - 1 ? 1 : 0, 1),
                Padding = new Thickness(10, 6, 10, 6),
                Child = tb
            };
            Grid.SetRow(cell, 0);
            Grid.SetColumn(cell, c);
            grid.Children.Add(cell);
        }

        // Data rows
        for (int r = 0; r < table.Rows.Count; r++)
        {
            var row = table.Rows[r];
            bool odd = (r & 1) == 1;
            for (int c = 0; c < table.Headers.Count; c++)
            {
                string val = c < row.Count ? row[c] : string.Empty;
                var tb = new TextBlock
                {
                    FontSize = 12.5,
                    Foreground = primaryFg,
                    MaxWidth = 260,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                };
                Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
                if (themeAnchor is not null && !string.IsNullOrEmpty(val))
                    TextHighlightHelper.ApplyInlineHighlights(tb, val, query, emphasizeBaseWeight: false);
                else
                    tb.Text = val;

                var cell = new Border
                {
                    Background = odd ? stripeBg : null,
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(0, 0, c < table.Headers.Count - 1 ? 1 : 0, r < table.Rows.Count - 1 ? 1 : 0),
                    Padding = new Thickness(10, 6, 10, 6),
                    Child = tb
                };
                Grid.SetRow(cell, r + 1);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
    }

    private static Brush? ResolveBrush(FrameworkElement? anchor, string key) =>
        TextHighlightHelper.TryGetResourceBrush(anchor, key, out var brush) ? brush : null;
}
