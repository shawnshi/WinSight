using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace WinSight.App.Services;

/// <summary>
/// Tracks active IME composition state (e.g. Chinese Pinyin / Japanese / Korean) so global
/// PreviewKeyDown handlers never steal Enter/Esc/Up/Down/Left/Right/Tab while composing text.
/// </summary>
internal sealed class ImeCompositionTracker
{
    // Win32 VK_PROCESSKEY (0xE5), not exposed as a named member on Windows.System.VirtualKey.
    public const VirtualKey ProcessKey = (VirtualKey)0xE5;
    private bool isComposing;

    public bool IsComposing => isComposing;

    public void Attach(TextBox? textBox)
    {
        if (textBox is null) return;
        textBox.TextCompositionStarted += OnStarted;
        textBox.TextCompositionEnded += OnEnded;
    }

    public void Detach(TextBox? textBox)
    {
        if (textBox is null) return;
        textBox.TextCompositionStarted -= OnStarted;
        textBox.TextCompositionEnded -= OnEnded;
        isComposing = false;
    }

    public bool ShouldBypassShortcut(KeyRoutedEventArgs e)
    {
        if (isComposing) return true;
        return e.OriginalKey == ProcessKey || e.Key == ProcessKey;
    }

    private void OnStarted(TextBox sender, TextCompositionStartedEventArgs args) => isComposing = true;
    private void OnEnded(TextBox sender, TextCompositionEndedEventArgs args) => isComposing = false;
}
