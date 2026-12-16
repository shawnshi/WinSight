using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace WinSight.App.Services;

/// <summary>
/// Renders removable active query operator chips and non-intrusive inline operator autocomplete pills.
/// </summary>
internal static class QueryBarHelper
{
    public static void RenderTokenAndSuggestionBar(
        FrameworkElement container,
        Panel tokenPanel,
        Panel suggestPanel,
        string? rawQuery,
        IReadOnlyList<string>? topLevelFolders,
        Action<string> onRemoveToken,
        Action<string> onApplySuggestion)
    {
        tokenPanel.Children.Clear();
        suggestPanel.Children.Clear();

        var tokens = QueryTokenHelper.ExtractTokens(rawQuery);
        foreach (var chip in tokens)
        {
            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5
            };
            content.Children.Add(new TextBlock
            {
                Text = chip.DisplayLabel,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            content.Children.Add(new FontIcon
            {
                Glyph = "\uE711",
                FontSize = 9,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.75
            });

            var rawToken = chip.RawToken;
            var btn = new Button
            {
                Content = content,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(9, 2, 7, 2),
                MinHeight = 24,
                BorderThickness = new Thickness(1)
            };
            if (Application.Current?.Resources.TryGetValue("SubtleFillColorSecondaryBrush", out var bg) == true && bg is Brush bgBrush)
                btn.Background = bgBrush;
            if (Application.Current?.Resources.TryGetValue("ControlStrokeColorDefaultBrush", out var bd) == true && bd is Brush bdBrush)
                btn.BorderBrush = bdBrush;

            ToolTipService.SetToolTip(btn, $"移除筛选“{chip.DisplayLabel}”");
            btn.Click += (_, _) => onRemoveToken(rawToken);
            tokenPanel.Children.Add(btn);
        }

        var suggestions = QueryTokenHelper.GetSuggestions(rawQuery, topLevelFolders);
        for (int i = 0; i < suggestions.Count; i++)
        {
            var s = suggestions[i];
            var stack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4
            };
            if (i == 0)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = "Tab",
                    FontSize = 10,
                    Opacity = 0.7,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            stack.Children.Add(new TextBlock
            {
                Text = s.DisplayText,
                FontSize = 11.5,
                FontFamily = new FontFamily("Cascadia Code, Consolas, Segoe UI Variable Text"),
                VerticalAlignment = VerticalAlignment.Center
            });

            var replacement = s.ReplacementQuery;
            var btn = new Button
            {
                Content = stack,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(8, 2, 8, 2),
                MinHeight = 24,
                BorderThickness = new Thickness(1)
            };
            ToolTipService.SetToolTip(btn, s.Description);
            btn.Click += (_, _) => onApplySuggestion(replacement);
            suggestPanel.Children.Add(btn);
        }

        bool hasTokens = tokenPanel.Children.Count > 0;
        bool hasSuggest = suggestPanel.Children.Count > 0;

        tokenPanel.Visibility = hasTokens ? Visibility.Visible : Visibility.Collapsed;
        suggestPanel.Visibility = hasSuggest ? Visibility.Visible : Visibility.Collapsed;
        container.Visibility = (hasTokens || hasSuggest) ? Visibility.Visible : Visibility.Collapsed;
    }
}
