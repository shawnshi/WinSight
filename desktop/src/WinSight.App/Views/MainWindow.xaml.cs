using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using WinRT.Interop;
using WinSight.App.Services;
using WinSight.App.ViewModels;
using WinSight.Core;
using WinSight.Core.Diagnostics;

namespace WinSight.App.Views;

public sealed partial class MainWindow : Window
{
    public MainWindowViewModel ViewModel { get; }
    private readonly IDesktopBackend backend;
    private readonly string? dataDirectory;
    private AppSettings settings;
    private readonly HotkeyService? hotkeyService;
    private readonly IntPtr windowHandle;
    private readonly AppWindow appWindow;
    private readonly SearchLayoutStore? layoutStore;
    private readonly Dictionary<string, Page> cachedPages = new(StringComparer.Ordinal);
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer statusPollTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer trayIdleTrimTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer visibleIdleTrimTimer;
    private DateTime lastInteractionUtc = DateTime.UtcNow;
    private bool visibleIdleTrimmed;
    private int idleTrimInFlight;
    private bool isExiting;

    public IntPtr WindowHandle => windowHandle;
    internal Func<bool>? CanHideToTray { get; set; }
    internal Action? QuitRequested { get; set; }

    public MainWindow(IDesktopBackend backend, AppSettings? settings = null, HotkeyService? hotkeyService = null, string? dataDirectory = null)
    {
        this.backend = backend;
        this.dataDirectory = dataDirectory;
        this.settings = settings ?? new AppSettings();
        this.hotkeyService = hotkeyService;
        layoutStore = string.IsNullOrEmpty(dataDirectory) ? null : new SearchLayoutStore(SearchLayoutStore.FileIn(dataDirectory));
        ViewModel = new MainWindowViewModel(backend, this.settings, dataDirectory);

        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        windowHandle = WindowNative.GetWindowHandle(this);
        WindowsShareService.ActiveWindowHandle = windowHandle;
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(windowHandle);
        appWindow = AppWindow.GetFromWindowId(windowId);
        appWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "WinSight.ico"));

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            var titleBar = appWindow.TitleBar;
            titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        }

        ViewModel.SetThemeAnchor(RootGrid);
        RootGrid.ActualThemeChanged += (_, _) =>
        {
            ApplyTitleBarColors(RootGrid.ActualTheme);
            ViewModel.RefreshThemeBrushes();
        };
        AppTitleBar.SizeChanged += (_, _) => UpdateTitleBarInsets();
        UpdateTitleBarInsets();

        RestoreWindowPlacement();
        appWindow.Closing += OnAppWindowClosing;

        backend.SettingsSaved += saved =>
        {
            this.settings = saved;
            DispatcherQueue.TryEnqueue(() =>
            {
                ApplyTheme(saved.Theme);
                _ = ViewModel.InitializeAsync();
            });
        };

        ApplyTheme(this.settings.Theme);

        statusPollTimer = DispatcherQueue.CreateTimer();
        statusPollTimer.Interval = TimeSpan.FromSeconds(3);
        statusPollTimer.Tick += (_, _) =>
        {
            if (!isExiting && appWindow.IsVisible)
                _ = ViewModel.RefreshStatusAsync();
        };
        statusPollTimer.Start();

        trayIdleTrimTimer = DispatcherQueue.CreateTimer();
        trayIdleTrimTimer.Interval = TimeSpan.FromSeconds(60);
        trayIdleTrimTimer.IsRepeating = false;
        trayIdleTrimTimer.Tick += (_, _) =>
        {
            if (!isExiting && !appWindow.IsVisible)
                _ = TriggerIdleTrimAsync(forceWebView: true);
        };

        visibleIdleTrimTimer = DispatcherQueue.CreateTimer();
        visibleIdleTrimTimer.Interval = TimeSpan.FromSeconds(60);
        visibleIdleTrimTimer.IsRepeating = true;
        visibleIdleTrimTimer.Tick += (_, _) =>
        {
            if (!isExiting && appWindow.IsVisible && !visibleIdleTrimmed
                && (DateTime.UtcNow - lastInteractionUtc) >= TimeSpan.FromMinutes(5))
            {
                visibleIdleTrimmed = true;
                _ = TriggerIdleTrimAsync(forceWebView: false);
            }
        };
        visibleIdleTrimTimer.Start();

        Activated += (_, _) => RecordUserActivity();

        // Navigate to search page initially
        NavigateTo("search");

        _ = ViewModel.InitializeAsync();
    }

    private void RestoreWindowPlacement()
    {
        var saved = layoutStore?.MainWindowPlacement;
        if (saved is null)
        {
            var area = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary);
            int targetW = NativeMethods.ScaleDipToPhysical(windowHandle, 1280);
            int targetH = NativeMethods.ScaleDipToPhysical(windowHandle, 820);
            if (area != null)
            {
                int maxW = Math.Max(480, area.WorkArea.Width - 32);
                int maxH = Math.Max(360, area.WorkArea.Height - 32);
                targetW = Math.Clamp(targetW, Math.Min(720, maxW), maxW);
                targetH = Math.Clamp(targetH, Math.Min(500, maxH), maxH);
            }
            appWindow.Resize(new SizeInt32(targetW, targetH));
            return;
        }

        try
        {
            DisplayArea? area = null;
            bool hasValidPos = false;
            PointInt32 targetPos = default;
            if (saved.X.HasValue && saved.Y.HasValue)
            {
                var pt = new PointInt32(saved.X.Value, saved.Y.Value);
                var ptArea = DisplayArea.GetFromPoint(pt, DisplayAreaFallback.Primary);
                if (ptArea != null && pt.X >= ptArea.WorkArea.X - 40 && pt.Y >= ptArea.WorkArea.Y - 20
                    && pt.X < ptArea.WorkArea.X + ptArea.WorkArea.Width - 100 && pt.Y < ptArea.WorkArea.Y + ptArea.WorkArea.Height - 100)
                {
                    area = ptArea;
                    hasValidPos = true;
                    targetPos = pt;
                    // Move onto target monitor before Resize so PerMonitorV2 WM_DPICHANGED settles first.
                    appWindow.Move(targetPos);
                }
            }
            area ??= DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary);

            int maxCapW = Math.Max(3840, NativeMethods.ScaleDipToPhysical(windowHandle, 2560));
            int maxCapH = Math.Max(2160, NativeMethods.ScaleDipToPhysical(windowHandle, 1440));
            int minCapW = NativeMethods.ScaleDipToPhysical(windowHandle, 720);
            int minCapH = NativeMethods.ScaleDipToPhysical(windowHandle, 500);
            if (area != null)
            {
                var work = area.WorkArea;
                int cx = work.X + work.Width / 2;
                int cy = work.Y + work.Height / 2;
                minCapW = NativeMethods.ScaleDipToMonitorPoint(cx, cy, 720, windowHandle);
                minCapH = NativeMethods.ScaleDipToMonitorPoint(cx, cy, 500, windowHandle);
                maxCapW = Math.Min(Math.Max(3840, NativeMethods.ScaleDipToMonitorPoint(cx, cy, 2560, windowHandle)), Math.Max(480, work.Width - 32));
                maxCapH = Math.Min(Math.Max(2160, NativeMethods.ScaleDipToMonitorPoint(cx, cy, 1440, windowHandle)), Math.Max(360, work.Height - 32));
                minCapW = Math.Min(minCapW, maxCapW);
                minCapH = Math.Min(minCapH, maxCapH);
            }
            int w = Math.Clamp((int)Math.Round(saved.Width), minCapW, maxCapW);
            int h = Math.Clamp((int)Math.Round(saved.Height), minCapH, maxCapH);
            appWindow.Resize(new SizeInt32(w, h));

            if (hasValidPos && area != null)
            {
                int clampedX = Math.Clamp(targetPos.X, area.WorkArea.X, area.WorkArea.X + Math.Max(0, area.WorkArea.Width - w));
                int clampedY = Math.Clamp(targetPos.Y, area.WorkArea.Y, area.WorkArea.Y + Math.Max(0, area.WorkArea.Height - h));
                appWindow.Move(new PointInt32(clampedX, clampedY));
            }

            if (saved.Maximized && appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.Maximize();
            }
        }
        catch { }
    }

    private void SaveWindowPlacement()
    {
        if (layoutStore is null) return;
        try
        {
            bool max = appWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Maximized;
            var size = appWindow.Size;
            var pos = appWindow.Position;
            if (size.Width >= 600 && size.Height >= 400)
            {
                layoutStore.MainWindowPlacement = max && layoutStore.MainWindowPlacement is { } prev
                    ? prev with { Maximized = true }
                    : new WindowPlacement(size.Width, size.Height, pos.X, pos.Y, max);
            }
        }
        catch { }
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        SaveWindowPlacement();
        if (!isExiting)
        {
            if (CanHideToTray?.Invoke() ?? true)
            {
                // Close button hides window to tray instead of quitting
                args.Cancel = true;
                appWindow.Hide();
                trayIdleTrimTimer.Start();
                return;
            }
            if (QuitRequested is not null)
            {
                args.Cancel = true;
                QuitRequested();
            }
        }
    }

    public void Quit()
    {
        trayIdleTrimTimer.Stop();
        visibleIdleTrimTimer.Stop();
        statusPollTimer.Stop();
        SaveWindowPlacement();
        isExiting = true;
        Close();
    }

    public void ShowAndActivate()
    {
        trayIdleTrimTimer.Stop();
        RecordUserActivity();
        backend.WarmupForInteractiveIntent();
        appWindow.Show();
        Activate();
    }

    internal void RecordUserActivity()
    {
        lastInteractionUtc = DateTime.UtcNow;
        visibleIdleTrimmed = false;
    }

    internal void ReleaseIdleUiResources(TimeSpan webViewIdleThreshold, bool forceWebView = false)
    {
        if (isExiting) return;
        if (cachedPages.TryGetValue("search", out var page) && page is SearchPage sp)
            sp.ReleaseIdleResources(webViewIdleThreshold, forceWebView);
    }

    private async Task TriggerIdleTrimAsync(bool forceWebView)
    {
        if (isExiting || Interlocked.CompareExchange(ref idleTrimInFlight, 1, 0) != 0) return;
        try
        {
            ReleaseIdleUiResources(forceWebView ? TimeSpan.Zero : TimeSpan.FromMinutes(5), forceWebView);
            SearchItemViewModel.ClearThumbnailCache();
            await backend.TrimIdleMemoryAsync();
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            NativeMethods.TrimCurrentProcessWorkingSet();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Warn("MainWindow.TriggerIdleTrimAsync failed", ex);
        }
        finally
        {
            Interlocked.Exchange(ref idleTrimInFlight, 0);
        }
    }

    public void ApplyTheme(string theme)
    {
        if (Content is FrameworkElement root)
        {
            root.RequestedTheme = theme switch
            {
                "Light" => ElementTheme.Light,
                "Dark" => ElementTheme.Dark,
                _ => ElementTheme.Default
            };
            ApplyTitleBarColors(root.ActualTheme);
            ViewModel.RefreshThemeBrushes();
        }
    }

    private void UpdateTitleBarInsets()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        double scale = RootGrid.XamlRoot?.RasterizationScale is > 0 ? RootGrid.XamlRoot.RasterizationScale : 1.0;
        double rightPad = Math.Max(16, appWindow.TitleBar.RightInset / scale);
        double leftPad = Math.Max(16, appWindow.TitleBar.LeftInset / scale);
        AppTitleBar.Padding = new Thickness(leftPad, 0, rightPad, 0);
    }

    private void ApplyTitleBarColors(ElementTheme theme)
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var titleBar = appWindow.TitleBar;
        bool dark = theme == ElementTheme.Dark
            || (theme == ElementTheme.Default && Application.Current?.RequestedTheme == ApplicationTheme.Dark);
        if (dark)
        {
            titleBar.ButtonForegroundColor = Color.FromArgb(255, 240, 242, 245);
            titleBar.ButtonHoverForegroundColor = Color.FromArgb(255, 255, 255, 255);
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(24, 255, 255, 255);
            titleBar.ButtonPressedForegroundColor = Color.FromArgb(255, 220, 224, 230);
            titleBar.ButtonPressedBackgroundColor = Color.FromArgb(16, 255, 255, 255);
            titleBar.ButtonInactiveForegroundColor = Color.FromArgb(160, 200, 205, 212);
        }
        else
        {
            titleBar.ButtonForegroundColor = Color.FromArgb(255, 26, 35, 44);
            titleBar.ButtonHoverForegroundColor = Color.FromArgb(255, 0, 0, 0);
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(18, 0, 0, 0);
            titleBar.ButtonPressedForegroundColor = Color.FromArgb(255, 50, 60, 70);
            titleBar.ButtonPressedBackgroundColor = Color.FromArgb(30, 0, 0, 0);
            titleBar.ButtonInactiveForegroundColor = Color.FromArgb(160, 90, 100, 112);
        }
    }

    private void OnNavShortcutAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        var tag = sender.Key switch
        {
            VirtualKey.Number1 => "search",
            VirtualKey.Number2 => "folders",
            VirtualKey.Number3 => "storage",
            VirtualKey.Number4 => "mcp",
            VirtualKey.Number5 => "settings",
            _ => null
        };
        if (tag is null) return;
        NavigateTo(tag);
        args.Handled = true;
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer?.Tag is string tag)
        {
            NavigateTo(tag);
        }
    }

    private void OnAddFoldersQuickClick(object sender, RoutedEventArgs e) => NavigateTo("folders");

    public void NavigateTo(string tag, string? initialQuery = null, string? initialKind = null)
    {
        RecordUserActivity();
        SyncNavSelection(tag);

        if (!cachedPages.TryGetValue(tag, out var page))
        {
            page = tag switch
            {
                "search" => CreateSearchPage(),
                "folders" => CreateFoldersPage(),
                "storage" => new StorageModelPage(backend, settings, windowHandle),
                "mcp" => new McpConsolePage(backend),
                "settings" => new SettingsPage(backend, settings, hotkeyService, ApplyTheme, dataDirectory, () => NavigateTo("mcp")),
                _ => null
            };
            if (page is not null)
                cachedPages[tag] = page;
        }

        if (page is SearchPage searchPage && initialQuery != null)
        {
            searchPage.SetInitialQuery(initialQuery, initialKind);
        }

        if (page is not null && !ReferenceEquals(ContentFrame.Content, page))
        {
            ContentFrame.Content = page;
        }
    }

    private SearchPage CreateSearchPage()
    {
        var sp = new SearchPage(backend, settings, dataDirectory, layoutStore);
        sp.ViewModel.ActivityOccurred += RecordUserActivity;
        return sp;
    }

    private FoldersPage CreateFoldersPage()
    {
        var foldersPage = new FoldersPage(backend, ViewModel.Settings, windowHandle);
        foldersPage.ViewModel.SettingsChanged += OnFolderSettingsChanged;
        return foldersPage;
    }

    private void SyncNavSelection(string tag)
    {
        if (NavView is null) return;
        var target = tag switch
        {
            "search" => NavSearch,
            "folders" => NavFolders,
            "storage" => NavStorage,
            "mcp" => NavMcp,
            "settings" => NavSettings,
            _ => null
        };
        if (target is not null && !ReferenceEquals(NavView.SelectedItem, target))
        {
            NavView.SelectedItem = target;
        }
    }

    private void OnFolderSettingsChanged(object? sender, EventArgs e) => _ = ViewModel.InitializeAsync();

    private async void OnPauseIndexingClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.ToggleIndexingPauseAsync(), "MainWindow.OnPauseIndexingClick");

    private async void OnIndexNowClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.TriggerIndexNowAsync(), "MainWindow.OnIndexNowClick");

    public string FormatStats(int done, int total) => ViewModel.StatsSummary;
    public bool Invert(bool value) => !value;
}
