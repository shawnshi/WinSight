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
    private const int MaxHtmlBytes = 4 * 1024 * 1024;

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

        return isMarkdown
            ? MarkdownHtmlRenderer.RenderMarkdownToHtmlDocument(decoded, darkTheme, query, banner)
            : MarkdownHtmlRenderer.PrepareSandboxedLocalHtml(decoded, darkTheme, banner);
    }
}

public sealed class SandboxedWebPreviewHost
{
    private static readonly object EnvLock = new();
    private static Task<CoreWebView2Environment?>? sharedEnvTask;
    private WebView2? webView;
    private bool initialized;
    private bool unavailable;
    private DateTime lastUsedUtc = DateTime.MinValue;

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
        if (hostBorder is null || unavailable || string.IsNullOrEmpty(html))
            return false;

        try
        {
            if (webView is null)
            {
                var created = new WebView2
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch
                };
                hostBorder.Child = created;
                webView = created;
            }
            else if (!ReferenceEquals(hostBorder.Child, webView))
            {
                hostBorder.Child = webView;
            }

            if (!initialized)
            {
                var env = await GetSharedEnvironmentAsync().ConfigureAwait(true);
                if (token.IsCancellationRequested) return false;
                if (env is null)
                {
                    // Never fall back to parameterless EnsureCoreWebView2Async(): it tries to write
                    // <exe>.WebView2 beside WinSight.App.exe inside read-only Program Files.
                    unavailable = true;
                    return false;
                }
                await webView.EnsureCoreWebView2Async(env).AsTask(token);

                if (token.IsCancellationRequested || webView.CoreWebView2 is null)
                    return false;

                ConfigureSandbox(webView.CoreWebView2);
                initialized = true;
            }

            if (token.IsCancellationRequested || webView.CoreWebView2 is null)
                return false;

            webView.DefaultBackgroundColor = darkTheme
                ? Windows.UI.Color.FromArgb(255, 30, 31, 34)
                : Windows.UI.Color.FromArgb(255, 255, 255, 255);
            webView.CoreWebView2.Profile.PreferredColorScheme = darkTheme
                ? CoreWebView2PreferredColorScheme.Dark
                : CoreWebView2PreferredColorScheme.Light;

            lastUsedUtc = DateTime.UtcNow;
            webView.NavigateToString(html);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn("Sandboxed WebView2 preview unavailable; falling back to text excerpt.", ex);
            unavailable = true;
            Dispose(hostBorder);
            return false;
        }
    }

    public void Hide(Border? hostBorder)
    {
        if (hostBorder is not null)
            hostBorder.Visibility = Visibility.Collapsed;
    }

    public bool ReleaseIfIdle(Border? hostBorder, TimeSpan idleThreshold, bool force = false)
    {
        if (webView is null) return false;
        if (force || hostBorder is null || hostBorder.Visibility != Visibility.Visible || (DateTime.UtcNow - lastUsedUtc) >= idleThreshold)
        {
            Dispose(hostBorder);
            return true;
        }
        return false;
    }

    public void Dispose(Border? hostBorder)
    {
        if (hostBorder is not null)
        {
            hostBorder.Visibility = Visibility.Collapsed;
            hostBorder.Child = null;
        }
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
