using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using WinSight.Core;
using WinSight.Core.Diagnostics;

namespace WinSight.App.Services;

/// <summary>
/// Builds offline, script-free HTML payloads for .html/.htm/.md/.markdown files and hosts them inside
/// lazily created, sandboxed WebView2 instances so non-web previews incur zero WebView2 startup overhead.
/// </summary>
public static class RichDocumentPreviewService
{
    private const int MaxMarkdownBytes = 512 * 1024;
    private const int MaxHtmlBytes = 1_536 * 1024;
    internal const int MaxNavigateHtmlChars = 950_000;

    public static bool IsMarkdownPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        return ext.Equals(".md", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".markdown", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsHtmlPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        return ext.Equals(".html", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".htm", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsRichWebPreviewPath(string? path) => IsMarkdownPath(path) || IsHtmlPath(path);

    public static async Task<string?> BuildPreviewHtmlAsync(
        string filePath,
        bool darkTheme,
        string? query,
        CancellationToken token)
    {
        if (!IsRichWebPreviewPath(filePath) || !File.Exists(filePath))
            return null;

        bool isMarkdown = IsMarkdownPath(filePath);
        int cap = isMarkdown ? MaxMarkdownBytes : MaxHtmlBytes;

        byte[] rawBytes;
        bool truncated;
        await using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            long length = fs.Length;
            if (length <= 0) return null;
            int toRead = (int)Math.Min(length, cap);
            truncated = length > cap;
            rawBytes = new byte[toRead];
            int offset = 0;
            while (offset < toRead)
            {
                int n = await fs.ReadAsync(rawBytes.AsMemory(offset, toRead - offset), token).ConfigureAwait(false);
                if (n <= 0) break;
                offset += n;
            }
            if (offset == 0) return null;
            if (offset < toRead) Array.Resize(ref rawBytes, offset);
        }

        token.ThrowIfCancellationRequested();
        string decoded = MarkdownHtmlRenderer.DecodeFileBytes(rawBytes);
        if (decoded.Contains('\0')) return null;

        string? banner = truncated
            ? $"文档体积较大，已安全预览前 {cap / 1024} KB；点击“打开文件”查看完整内容。"
            : null;

        string result = isMarkdown
            ? MarkdownHtmlRenderer.RenderMarkdownToHtmlDocument(decoded, darkTheme, query, banner)
            : MarkdownHtmlRenderer.PrepareSandboxedLocalHtml(decoded, darkTheme, banner);
        return result.Length > MaxNavigateHtmlChars ? null : result;
    }
}

public sealed class SandboxedWebPreviewHost
{
    private static readonly object EnvLock = new();
    private static Task<CoreWebView2Environment?>? sharedEnvTask;
    private WebView2? webView;
    private Border? currentOwnerBorder;
    private TaskCompletionSource<bool>? pendingNavigationTcs;
    private Task? pendingInitTask;
    private ulong expectedNavigationId;
    private long showSequence;
    private int activeShowCount;
    private bool initialized;
    private bool unavailable;
    private int consecutiveInitFailures;
    private const int MaxConsecutiveInitFailures = 3;
    private DateTime lastUsedUtc = DateTime.MinValue;

    internal static event Action<SandboxedWebPreviewHost>? NavigationCompletedForDiagnostics;

    public bool IsActive => webView is not null;

    private static Task<CoreWebView2Environment?> GetSharedEnvironmentAsync()
    {
        lock (EnvLock)
        {
            sharedEnvTask ??= CreateSharedEnvironmentAsync();
            return sharedEnvTask;
        }
    }

    private static async Task<CoreWebView2Environment?> CreateSharedEnvironmentAsync()
    {
        try
        {
            string udf = WinSightPaths.WebView2CacheDirectory;
            Directory.CreateDirectory(udf);
            return await CoreWebView2Environment.CreateWithOptionsAsync(null, udf, null).AsTask().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Warn("WebView2 preview environment initialization failed; falling back to plain text.", ex);
            return null;
        }
    }

    public async Task<bool> ShowHtmlAsync(Border? hostBorder, string html, bool darkTheme, CancellationToken token)
    {
        if (hostBorder is null || unavailable || string.IsNullOrEmpty(html) || html.Length > RichDocumentPreviewService.MaxNavigateHtmlChars)
            return false;

        long opId = Interlocked.Increment(ref showSequence);
        Interlocked.Increment(ref activeShowCount);
        lastUsedUtc = DateTime.UtcNow;
        bool wasCollapsed = hostBorder.Visibility != Visibility.Visible;
        void RestoreCollapsedIfCurrent()
        {
            if (Volatile.Read(ref showSequence) == opId || ReferenceEquals(currentOwnerBorder, hostBorder))
            {
                hostBorder.Opacity = 1;
                if (wasCollapsed)
                    hostBorder.Visibility = Visibility.Collapsed;
            }
        }

        try
        {
            if (pendingInitTask is { IsCompleted: false } inflightInit)
            {
                try { await inflightInit.WaitAsync(token).ConfigureAwait(true); }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
            if (Volatile.Read(ref showSequence) != opId || unavailable || token.IsCancellationRequested)
                return false;

            if (wasCollapsed)
            {
                // WinUI 3 WebView2 requires a Visible host before EnsureCoreWebView2Async/NavigationCompleted fires.
                hostBorder.Opacity = 0;
                hostBorder.Visibility = Visibility.Visible;
            }
            if (webView is null)
            {
                var created = new WebView2
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch
                };
                hostBorder.Child = created;
                currentOwnerBorder = hostBorder;
                webView = created;
            }
            else if (!ReferenceEquals(hostBorder.Child, webView) || !ReferenceEquals(currentOwnerBorder, hostBorder))
            {
                if (currentOwnerBorder is not null && !ReferenceEquals(currentOwnerBorder, hostBorder))
                {
                    currentOwnerBorder.Opacity = 1;
                    currentOwnerBorder.Visibility = Visibility.Collapsed;
                    if (ReferenceEquals(currentOwnerBorder.Child, webView))
                        currentOwnerBorder.Child = null;
                }
                hostBorder.Child = webView;
                currentOwnerBorder = hostBorder;
            }

            if (!initialized)
            {
                var initTarget = webView;
                var initCts = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingInitTask = initCts.Task;
                try
                {
                    var env = await GetSharedEnvironmentAsync().ConfigureAwait(true);
                    if (token.IsCancellationRequested || !ReferenceEquals(webView, initTarget))
                    {
                        RestoreCollapsedIfCurrent();
                        return false;
                    }
                    if (env is null)
                    {
                        // Never fall back to parameterless EnsureCoreWebView2Async(): it tries to write
                        // <exe>.WebView2 beside WinSight.App.exe inside read-only Program Files.
                        unavailable = true;
                        RestoreCollapsedIfCurrent();
                        return false;
                    }
                    await initTarget.EnsureCoreWebView2Async(env).AsTask(token);

                    if (token.IsCancellationRequested || !ReferenceEquals(webView, initTarget) || initTarget.CoreWebView2 is null)
                    {
                        RestoreCollapsedIfCurrent();
                        return false;
                    }

                    ConfigureSandbox(initTarget.CoreWebView2);
                    initTarget.CoreWebView2.NavigationStarting += (_, args) =>
                    {
                        if (!args.Cancel)
                            expectedNavigationId = args.NavigationId;
                    };
                    initTarget.CoreWebView2.NavigationCompleted += (_, args) =>
                    {
                        ulong expected = expectedNavigationId;
                        if (expected == 0 || args.NavigationId == expected)
                            Interlocked.Exchange(ref pendingNavigationTcs, null)?.TrySetResult(true);
                        NavigationCompletedForDiagnostics?.Invoke(this);
                    };
                    initTarget.CoreWebView2.ProcessFailed += (_, args) =>
                    {
                        AppLog.Warn($"Sandboxed WebView2 process failed ({args.ProcessFailedKind}); resetting preview host for recovery.");
                        initialized = false;
                        Interlocked.Exchange(ref pendingNavigationTcs, null)?.TrySetCanceled();
                        try { Dispose(hostBorder); } catch { }
                    };
                    initialized = true;
                    consecutiveInitFailures = 0;
                }
                finally
                {
                    pendingInitTask = null;
                    initCts.TrySetResult();
                }
            }

            var activeWebView = webView;
            if (Volatile.Read(ref showSequence) != opId || token.IsCancellationRequested || activeWebView is null || activeWebView.CoreWebView2 is null)
            {
                RestoreCollapsedIfCurrent();
                return false;
            }

            activeWebView.DefaultBackgroundColor = darkTheme
                ? Windows.UI.Color.FromArgb(255, 30, 31, 34)
                : Windows.UI.Color.FromArgb(255, 255, 255, 255);
            activeWebView.CoreWebView2.Profile.PreferredColorScheme = darkTheme
                ? CoreWebView2PreferredColorScheme.Dark
                : CoreWebView2PreferredColorScheme.Light;

            lastUsedUtc = DateTime.UtcNow;
            expectedNavigationId = 0;
            var navTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var previousNav = Interlocked.Exchange(ref pendingNavigationTcs, navTcs);
            previousNav?.TrySetCanceled();
            try
            {
                activeWebView.NavigateToString(html);
            }
            catch (ArgumentException ex)
            {
                Interlocked.CompareExchange(ref pendingNavigationTcs, null, navTcs);
                AppLog.Warn("Sandboxed WebView2 NavigateToString argument limit exceeded; falling back to text excerpt.", ex);
                RestoreCollapsedIfCurrent();
                return false;
            }

            try
            {
                await navTcs.Task.WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(true);
            }
            catch (TimeoutException)
            {
                // Non-fatal: allow reveal if navigation event is delayed.
            }
            catch (TaskCanceledException) when (!token.IsCancellationRequested)
            {
                // Superseded by a newer navigation on the shared WebView2 host.
                RestoreCollapsedIfCurrent();
                return false;
            }
            finally
            {
                Interlocked.CompareExchange(ref pendingNavigationTcs, null, navTcs);
            }

            if (Volatile.Read(ref showSequence) != opId || !ReferenceEquals(webView, activeWebView))
            {
                RestoreCollapsedIfCurrent();
                return false;
            }
            lastUsedUtc = DateTime.UtcNow;
            hostBorder.Opacity = 1;
            return true;
        }
        catch (OperationCanceledException)
        {
            RestoreCollapsedIfCurrent();
            throw;
        }
        catch (Exception ex)
        {
            int failures = Interlocked.Increment(ref consecutiveInitFailures);
            AppLog.Warn($"Sandboxed WebView2 preview error ({failures}/{MaxConsecutiveInitFailures}); falling back to text excerpt.", ex);
            if (failures >= MaxConsecutiveInitFailures)
                unavailable = true;
            RestoreCollapsedIfCurrent();
            Dispose(hostBorder);
            return false;
        }
        finally
        {
            Interlocked.Decrement(ref activeShowCount);
        }
    }

    public void Hide(Border? hostBorder)
    {
        if (hostBorder is not null)
        {
            hostBorder.Opacity = 1;
            hostBorder.Visibility = Visibility.Collapsed;
        }
    }

    public void Detach(Border? hostBorder)
    {
        if (hostBorder is not null)
        {
            hostBorder.Opacity = 1;
            hostBorder.Visibility = Visibility.Collapsed;
            if (ReferenceEquals(hostBorder.Child, webView))
                hostBorder.Child = null;
        }
        if (ReferenceEquals(currentOwnerBorder, hostBorder))
            currentOwnerBorder = null;
    }

    public bool ReleaseIfIdle(Border? hostBorder, TimeSpan idleThreshold, bool force = false)
    {
        if (webView is null) return false;
        if (!force && (Volatile.Read(ref activeShowCount) > 0 || (currentOwnerBorder is not null && !ReferenceEquals(currentOwnerBorder, hostBorder))))
            return false;
        if (force || hostBorder is null || hostBorder.Visibility != Visibility.Visible || (DateTime.UtcNow - lastUsedUtc) >= idleThreshold)
        {
            Dispose(hostBorder);
            return true;
        }
        return false;
    }

    public void Dispose(Border? hostBorder)
    {
        Interlocked.Increment(ref showSequence);
        Interlocked.Exchange(ref pendingNavigationTcs, null)?.TrySetCanceled();
        expectedNavigationId = 0;
        if (currentOwnerBorder is not null && !ReferenceEquals(currentOwnerBorder, hostBorder))
        {
            currentOwnerBorder.Opacity = 1;
            currentOwnerBorder.Visibility = Visibility.Collapsed;
            if (ReferenceEquals(currentOwnerBorder.Child, webView))
                currentOwnerBorder.Child = null;
        }
        if (hostBorder is not null)
        {
            hostBorder.Opacity = 1;
            hostBorder.Visibility = Visibility.Collapsed;
            if (ReferenceEquals(hostBorder.Child, webView) || hostBorder.Child is WebView2)
                hostBorder.Child = null;
        }
        currentOwnerBorder = null;
        if (webView is not null)
        {
            try { webView.Close(); } catch { }
            webView = null;
        }
        initialized = false;
    }

    private static void ConfigureSandbox(CoreWebView2 core)
    {
        var settings = core.Settings;
        settings.IsScriptEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.AreDefaultContextMenusEnabled = true;
        settings.AreBrowserAcceleratorKeysEnabled = true;

        core.NavigationStarting += (_, args) =>
        {
            if (!IsAllowedLocalPreviewUri(args.Uri))
                args.Cancel = true;
        };
        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, args) =>
        {
            if (!IsAllowedLocalPreviewUri(args.Request.Uri))
                args.Response = core.Environment.CreateWebResourceResponse(null, 403, "Blocked", string.Empty);
        };
    }

    private static bool IsAllowedLocalPreviewUri(string? uri) =>
        !string.IsNullOrEmpty(uri)
        && (uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase)
            || uri.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase)
            || uri.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase));
}
