using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinSight.App.Services;
using WinSight.Core;

namespace WinSight.App.ViewModels;

/// <summary>
/// View model for the MCP Console: manages live enablement, client config generation,
/// read-only status overview, and optional gated maintenance grants.
/// </summary>
public sealed class McpConsoleViewModel : ObservableObject
{
    private readonly IMcpBackend backend;
    private string summary = "正在读取本地智能体服务状态…";
    private IReadOnlyList<string> recent = Array.Empty<string>();
    private IReadOnlyList<string> notes = Array.Empty<string>();
    private string actionResult = "";
    private bool busy;
    private string configSnippet = "";
    private string copyFeedback = "";
    private string selectedClient = "claude";
    private string clientPathHint = @"%APPDATA%\Claude\claude_desktop_config.json";
    private string bridgeHealthStatus = "";
    private string rawStdioSnippet = "";
    private bool hasMaintenanceGrant;
    private string maintenanceGrantStatus = "正在读取写入授权状态…";
    private string serviceBadgeText = "正在检查状态…";
    private bool isServiceEnabled;
    private bool mcpServerSettingEnabled;
    private bool suppressToggleSave;

    public McpConsoleViewModel(IMcpBackend backend)
    {
        this.backend = backend;
        UpdateSnippet();
    }

    public string Summary => summary;
    public IReadOnlyList<string> Recent => recent;
    public IReadOnlyList<string> Notes => notes;
    public string ActionResult => actionResult;
    public bool CanDrain => !busy;
    public bool CanManageGrant => !busy;
    public bool HasMaintenanceGrant => hasMaintenanceGrant;
    public string MaintenanceGrantStatus => maintenanceGrantStatus;
    public string ServiceBadgeText => serviceBadgeText;
    public bool IsServiceEnabled => isServiceEnabled;
    public bool IsServiceNotEnabled => !isServiceEnabled;
    public string ConfigSnippet => configSnippet;
    public string CopyFeedback => copyFeedback;
    public string ClientPathHint => clientPathHint;
    public string BridgeHealthStatus => bridgeHealthStatus;

    public bool McpServerSettingEnabled
    {
        get => mcpServerSettingEnabled;
        set
        {
            if (SetProperty(ref mcpServerSettingEnabled, value) && !suppressToggleSave)
                _ = SaveMcpToggleAsync(value);
        }
    }

    public string SelectedClient
    {
        get => selectedClient;
        set
        {
            if (selectedClient == value) return;
            selectedClient = value;
            clientPathHint = value switch
            {
                "cursor" => @"%USERPROFILE%\.cursor\mcp.json",
                "windsurf" => @"%USERPROFILE%\.codeium\windsurf\mcp_config.json",
                "vscode" => @".vscode\mcp.json（工作区）或 ~/.pi/agent/mcp.json",
                _ => @"%APPDATA%\Claude\claude_desktop_config.json"
            };
            Raise(nameof(SelectedClient));
            Raise(nameof(ClientPathHint));
            UpdateSnippet();
        }
    }

    private async Task SaveMcpToggleAsync(bool enabled)
    {
        if (backend is not ISettingsBackend settingsBackend || busy) return;
        busy = true;
        Raise(nameof(CanDrain));
        Raise(nameof(CanManageGrant));
        try
        {
            var latest = await settingsBackend.LoadSettingsAsync();
            latest.EnableMcpServer = enabled;
            await settingsBackend.SaveSettingsAsync(latest);
        }
        catch (Exception ex)
        {
            actionResult = "保存 MCP 服务开关失败：" + ex.Message;
            Raise(nameof(ActionResult));
        }
        finally
        {
            busy = false;
            Raise(nameof(CanDrain));
            Raise(nameof(CanManageGrant));
        }
        await RefreshAsync();
    }

    public void UpdateSnippet()
    {
        if (string.IsNullOrWhiteSpace(rawStdioSnippet))
        {
            configSnippet = "// 正在从本地后台生成客户端配置…";
            Raise(nameof(ConfigSnippet));
            return;
        }

        if (string.Equals(selectedClient, "vscode", StringComparison.Ordinal))
        {
            try
            {
                var parsed = JsonNode.Parse(rawStdioSnippet) as JsonObject;
                if (parsed?["mcpServers"]?["winsight"] is JsonObject entry)
                {
                    var cloned = entry.DeepClone().AsObject();
                    cloned["type"] = "stdio";
                    var doc = new JsonObject
                    {
                        ["servers"] = new JsonObject
                        {
                            ["winsight"] = cloned
                        }
                    };
                    configSnippet = doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                    Raise(nameof(ConfigSnippet));
                    return;
                }
            }
            catch (JsonException) { }
        }

        configSnippet = rawStdioSnippet;
        Raise(nameof(ConfigSnippet));
    }

    public void ProbeBridgeHealth()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "bridge", "winsight-mcp.exe"),
            @"C:\Program Files\WinSight\bridge\winsight-mcp.exe"
        };
        var exe = candidates.FirstOrDefault(File.Exists);
        if (exe is null)
        {
            bridgeHealthStatus = "未检测到本地桥接程序（bridge\\winsight-mcp.exe）。";
        }
        else
        {
            var fi = new FileInfo(exe);
            bridgeHealthStatus = $"桥接程序已就绪：{exe}（{fi.Length / 1024} KB · 更新于 {fi.LastWriteTime:yyyy-MM-dd HH:mm}）";
        }
        Raise(nameof(BridgeHealthStatus));
    }

    public async Task CopyConfigAsync()
    {
        if (string.IsNullOrWhiteSpace(rawStdioSnippet))
            await RefreshAsync();
        CopyConfig();
    }

    public void CopyConfig()
    {
        if (string.IsNullOrWhiteSpace(rawStdioSnippet))
        {
            copyFeedback = "配置仍在加载中，请稍候再试。";
            Raise(nameof(CopyFeedback));
            return;
        }
        if (string.IsNullOrWhiteSpace(configSnippet)) UpdateSnippet();
#if WINDOWS
        if (UiErrorGuard.TrySetClipboardText(configSnippet, "McpConsoleViewModel.CopyConfig", out var clipErr))
            copyFeedback = "已复制 MCP 客户端配置，可直接粘贴至右侧提示的配置文件中。";
        else
            copyFeedback = "写入剪贴板失败，请直接从上方文本框复制：" + clipErr;
#else
        copyFeedback = "已生成最新 MCP 配置。";
#endif
        Raise(nameof(CopyFeedback));
    }

    public async Task RefreshAsync()
    {
        try
        {
            var snippet = await backend.GetMcpClientConfigSnippetAsync("stdio");
            if (!string.IsNullOrWhiteSpace(snippet))
            {
                rawStdioSnippet = snippet;
                UpdateSnippet();
            }

            var bridgeFound = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "bridge", "winsight-mcp.exe"),
                @"C:\Program Files\WinSight\bridge\winsight-mcp.exe"
            }.Any(File.Exists);
            bool mcpEnabled = backend is ISettingsBackend settingsBackend
                && (await settingsBackend.LoadSettingsAsync()).EnableMcpServer;

            suppressToggleSave = true;
            try
            {
                McpServerSettingEnabled = mcpEnabled;
            }
            finally
            {
                suppressToggleSave = false;
            }

            isServiceEnabled = bridgeFound && mcpEnabled;
            serviceBadgeText = !bridgeFound
                ? "未检测到桥接程序"
                : mcpEnabled
                    ? "MCP 服务已开启"
                    : "MCP 服务未开启";
            Raise(nameof(IsServiceEnabled));
            Raise(nameof(IsServiceNotEnabled));
            Raise(nameof(ServiceBadgeText));

            var grant = await backend.GetMaintenanceGrantAsync();
            var grantPreview = string.IsNullOrWhiteSpace(grant) ? null : grant.Trim();
            hasMaintenanceGrant = grantPreview is not null;
            maintenanceGrantStatus = grantPreview is not null
                ? $"已签发写入授权（{grantPreview[..Math.Min(8, grantPreview.Length)]}…）：外部智能体可对已授权目录提交索引维护请求。"
                : "当前为只读模式（未签发授权）：外部智能体的目录更新请求将被拒绝。";

            var status = await backend.GetMcpConsoleStatusAsync();
            if (status is null)
            {
                summary = "当前运行模式未提供 MCP 队列状态查询。";
                recent = Array.Empty<string>();
                notes = Array.Empty<string>();
            }
            else
            {
                summary = $"待处理 {status.Pending} · 处理中 {status.Claimed} · 已完成 {status.Completed} · 本地直连就绪";
                recent = status.Recent.Count == 0 ? new[] { "尚无外部智能体提交过目录更新请求。" } : status.Recent;
                notes = new[]
                {
                    "search_files — [只读] 跨文档、表格、代码与图片的混合/词法检索（支持批量 queries[] 与 bridgeHints）",
                    "search_multihop — [只读] 受控两跳跨文档深度检索（含早停与跨文档溯源）",
                    "read_file_context — [只读] 带页码与行号边界的安全原文读取",
                    "read_document_anchor — [只读] 精准读取 PDF/PPT 页、Excel 区域、音视频时段或代码行锚点",
                    "list_authorized_roots — [只读] 列出当前已授权文档与代码根目录及双库挂载状态",
                    "get_index_status — [只读] 查看本地知识库规模、向量覆盖率与运行状态",
                    "index_directory — [维护请求·开关授权] 仅在已授权目录范围内请求桌面端执行增量或全量更新"
                };
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            summary = "读取 MCP 状态失败：" + error.Message;
        }
        Raise(nameof(Summary)); Raise(nameof(Recent)); Raise(nameof(Notes));
        Raise(nameof(HasMaintenanceGrant)); Raise(nameof(MaintenanceGrantStatus)); Raise(nameof(CanManageGrant));
    }

    public async Task GrantMaintenanceAsync()
    {
        if (busy) return;
        busy = true; Raise(nameof(CanDrain)); Raise(nameof(CanManageGrant));
        try
        {
            var id = await backend.GrantMaintenanceAsync();
            actionResult = id is null
                ? "当前版本不支持签发写入授权。"
                : $"已开启写入授权（{id[..Math.Min(8, id.Length)]}…），权限仅限当前账户读写。";
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            actionResult = "签发维护授权失败：" + error.Message;
        }
        finally { busy = false; Raise(nameof(CanDrain)); Raise(nameof(CanManageGrant)); Raise(nameof(ActionResult)); }
        await RefreshAsync();
    }

    public async Task RevokeMaintenanceAsync()
    {
        if (busy) return;
        busy = true; Raise(nameof(CanDrain)); Raise(nameof(CanManageGrant));
        try
        {
            await backend.RevokeMaintenanceAsync();
            actionResult = "已吊销写入授权，外部智能体的更新请求将被自动拒绝。";
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            actionResult = "吊销维护授权失败：" + error.Message;
        }
        finally { busy = false; Raise(nameof(CanDrain)); Raise(nameof(CanManageGrant)); Raise(nameof(ActionResult)); }
        await RefreshAsync();
    }

    public async Task DrainAsync()
    {
        if (busy) return;
        busy = true; Raise(nameof(CanDrain)); Raise(nameof(CanManageGrant));
        try
        {
            var outcomes = await backend.DrainMaintenanceJobsAsync();
            actionResult = outcomes.Count == 0 ? "当前没有待处理的写入请求。" : string.Join("；", outcomes);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            actionResult = "执行待处理请求失败：" + error.Message;
        }
        finally { busy = false; Raise(nameof(CanDrain)); Raise(nameof(CanManageGrant)); Raise(nameof(ActionResult)); }
        await RefreshAsync();
    }

    private void Raise(string name) => OnPropertyChanged(name);
}
