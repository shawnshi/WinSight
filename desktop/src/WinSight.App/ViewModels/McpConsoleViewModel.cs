using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinSight.App.Services;
using WinSight.Core;

namespace WinSight.App.ViewModels;

/// <summary>
/// Read-only view of the MCP bridge: how many maintenance requests are waiting, what recently happened, and
/// which transports exist. Draining is the one action, and it goes through the same backend call as Settings.
/// </summary>
public sealed class McpConsoleViewModel : INotifyPropertyChanged
{
    private readonly IMcpBackend backend;
    private string summary = "Loading the MCP bridge state…";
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
    private string maintenanceGrantStatus = "正在读取维护授权状态…";
    private string serviceBadgeText = "正在检查 MCP 状态…";
    private bool isServiceEnabled;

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

    public void UpdateSnippet()
    {
        if (string.IsNullOrWhiteSpace(rawStdioSnippet))
        {
            configSnippet = "// 正在从活跃后台读取真实索引与数据目录配置…";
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
            bridgeHealthStatus = "未检测到 winsight-mcp.exe，请检查安装目录下的 bridge\\ 子目录。";
        }
        else
        {
            var fi = new FileInfo(exe);
            bridgeHealthStatus = $"✓ 桥接器就绪：{exe}（{fi.Length / 1024} KB · 更新于 {fi.LastWriteTime:yyyy-MM-dd HH:mm}）";
        }
        Raise(nameof(BridgeHealthStatus));
    }

    public async Task CopyConfigAsync()
    {
        if (string.IsNullOrWhiteSpace(rawStdioSnippet))
        {
            await RefreshAsync();
        }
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
            copyFeedback = "✓ 已成功复制 MCP 配置到剪贴板！可直接粘贴至客户端配置文件中。";
        else
            copyFeedback = "写入剪贴板失败，请直接从上方文本框复制：" + clipErr;
#else
        copyFeedback = "✓ 已生成最新 MCP 配置。";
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
            isServiceEnabled = bridgeFound && mcpEnabled;
            serviceBadgeText = !bridgeFound
                ? "未检测到桥接程序"
                : mcpEnabled
                    ? "MCP 服务已启用"
                    : "MCP 服务已禁用（设置中开启）";
            Raise(nameof(IsServiceEnabled));
            Raise(nameof(IsServiceNotEnabled));
            Raise(nameof(ServiceBadgeText));

            var grant = await backend.GetMaintenanceGrantAsync();
            var grantPreview = string.IsNullOrWhiteSpace(grant) ? null : grant.Trim();
            hasMaintenanceGrant = grantPreview is not null;
            maintenanceGrantStatus = grantPreview is not null
                ? $"✓ 已签发维护授权（{grantPreview[..Math.Min(8, grantPreview.Length)]}…）：外部智能体可对已授权目录提交维护请求。"
                : "未签发维护授权（只读模式：index_directory 请求将被拒绝）。";

            var status = await backend.GetMcpConsoleStatusAsync();
            if (status is null) { summary = "当前构建未启用 MCP 桥接状态查询。"; recent = Array.Empty<string>(); notes = Array.Empty<string>(); }
            else
            {
                summary = $"待处理请求: {status.Pending} · 执行中: {status.Claimed} · 已完成: {status.Completed} · 传输协议: stdio 就绪";
                recent = status.Recent.Count == 0 ? new[] { "尚无外部智能体提交目录维护请求。" } : status.Recent;
                notes = new[]
                {
                    "search_files — 跨文档、PDF、表格、代码与图片的 RRF 混合语义检索工具",
                    "read_file_context — 带行号、页码边界与二进制安全防护的受控上下文读取工具",
                    "get_index_status — 查询本地索引数据库规模、向量覆盖率与运行状态",
                    "index_directory — 在已授权目录范围内触发增量或全量索引更新"
                };
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            summary = "Reading the MCP state failed: " + error.Message;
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
                ? "当前构建不支持签发维护授权。"
                : $"已创建维护授权（{id[..Math.Min(8, id.Length)]}…），权限已限制为仅当前用户独占读写。";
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
            actionResult = "已吊销维护授权，所有待处理及后续维护请求将被拒绝。";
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
            actionResult = outcomes.Count == 0 ? "当前没有待处理的维护请求。" : string.Join("; ", outcomes);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            actionResult = "处理维护请求失败：" + error.Message;
        }
        finally { busy = false; Raise(nameof(CanDrain)); Raise(nameof(CanManageGrant)); Raise(nameof(ActionResult)); }
        await RefreshAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
