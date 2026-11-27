using System.ComponentModel;
using System.Runtime.CompilerServices;
using WinSight.Core;
using WinSight.Core.Diagnostics;

namespace WinSight.App.ViewModels;

public sealed class StorageModelViewModel : INotifyPropertyChanged
{
    private readonly IDesktopBackend backend;
    private EngineStatus? status;
    private EmbeddingInfo? embeddingInfo;
    private bool isInspecting;
    private bool hasEmbeddingInfo;
    private string? inspectionError;
    private string statusMessage = "点击‘探查模型与嵌入引擎’以测试向量宿主与硬件加速状态。";

    private IndexingQueueStatus? queue;
    public string QueueSummary => queue is null
        ? "队列状态不可用。"
        : $"等待处理 {queue.Pending}，等待稳定 {queue.Stabilizing}，就绪 {queue.Ready}，运行中 {queue.Running}，失败 {queue.Failed}，推迟 {queue.Deferred}";
    public string QueueHealth => queue is null
        ? "—"
        : $"已丢弃 {queue.Dropped} · 监听溢出 {queue.WatcherOverflows} · 上次对账 {(queue.LastReconcileUtc is { } at ? at.ToLocalTime().ToString("HH:mm:ss") : "从未")} · 同步引擎: {DescribeUsn(queue.UsnState)}";
    /// <summary>Adds the practical meaning to the raw USN state: no volume access means watcher + periodic reconcile, not a fault.</summary>
    internal static string DescribeUsn(string state) => state switch
    {
        "manual-mode" => "手动全速索引模式",
        "background-disabled" => "后台监听未开启 (按需手动索引)",
        "starting" or "initializing" or "not-attempted" => "正在初始化同步引擎…",
        "active" => "NTFS USN 极速变更日志已激活",
        _ when state.StartsWith("usn_caught_up", StringComparison.Ordinal) => "NTFS USN 极速变更日志已同步 (" + state + ")",
        _ when state.Contains("access-denied", StringComparison.Ordinal) => state + " - 读取 NTFS 变更日志需要管理员权限；文件监听与定时对账机制正持续同步文件变动",
        _ => state
    };

    private IReadOnlyList<string> failures = Array.Empty<string>();
    public string FailureSummary => failures.Count == 0 ? "无文件索引失败记录。" : string.Join(" | ", failures);
    public bool HasFailures => failures.Count > 0;

    /// <summary>
    /// The classes are an advisory estimate of what the host could afford (power, idle time, memory). Background indexing itself
    /// is gated by the schedule and "AC power only" settings, so a "paused:idle" row does not mean indexing stopped.
    /// </summary>
    public IReadOnlyList<string> BudgetRows => queue is null || queue.Budgets.Count == 0
        ? Array.Empty<string>()
        : queue.Budgets.Select(b => $"资源调度档位 ({b.Class}): 提取并发 {b.ExtractConcurrency}, 推理并发 {b.InferenceConcurrency} ({b.State})").ToArray();

    public string MigrationNotice =>
        $"Local preview. Active index: {DatabasePath}. Legacy indexes are not migrated.";

    public string DatabasePath => status?.IndexPath ?? "Isolated Preview Database";
    public int FilesCount => status?.Files ?? 0;
    public int DoneCount => status?.Done ?? 0;
    public int PendingCount => status?.Pending ?? 0;
    public int PartialCount => status?.Partial ?? 0;
    public int IndexedAndPartialCount => (status?.Done ?? 0) + (status?.Partial ?? 0);
    public int FailedCount => status?.Failed ?? 0;
    public string? StatusDetail => status?.Detail;

    public bool IsInspecting
    {
        get => isInspecting;
        private set => SetProperty(ref isInspecting, value);
    }

    public bool HasEmbeddingInfo
    {
        get => hasEmbeddingInfo;
        private set => SetProperty(ref hasEmbeddingInfo, value);
    }

    public string? InspectionError
    {
        get => inspectionError;
        private set => SetProperty(ref inspectionError, value);
    }

    public string StatusMessage
    {
        get => statusMessage;
        private set => SetProperty(ref statusMessage, value);
    }

    public string ProfileId => embeddingInfo?.ProfileId ?? "Not inspected";
    public int Dimension => embeddingInfo?.Dimension ?? 768;
    public string RuntimeHost => embeddingInfo?.Runtime ?? "WinSight.InferenceHost (CPU)";
    public string ModelName => embeddingInfo?.Model ?? "nomic-ai/nomic-embed-text-v1.5";
    public string Revision => embeddingInfo?.Revision ?? "N/A";
    public string RequestedProvider => embeddingInfo?.RequestedProvider ?? "CPU (Default)";
    public string ValidationStatus => embeddingInfo?.Validation ?? "Unprobed";
    public IReadOnlyList<string> Capabilities => embeddingInfo?.Capabilities ?? [];
    public string BackendStatusRaw => embeddingInfo?.BackendStatus ?? "";
    public string BackendStatusSummary => SummarizeBackendStatus(embeddingInfo?.BackendStatus);

    private StorageMetrics? metrics;
    private CancellationTokenSource? backfillCts;
    private bool isBackfilling;
    private string maintenanceStatus = "";
    private int coverageRefreshInFlight;
    private long lastCoverageRefreshTick;
    private long metricsRefreshVersion;

    public string DatabaseSizeText => metrics is null ? "—" : FormatBytes(metrics.DatabaseBytes);
    public string PreviewCacheSizeText => metrics is null ? "—" : $"{metrics.PreviewCacheFiles} 个文件 · {FormatBytes(metrics.PreviewCacheBytes)}";
    public string VectorCoverageText => metrics is null || metrics.TotalSegments <= 0
        ? "—"
        : $"{metrics.EmbeddedSegments:N0} / {metrics.TotalSegments:N0} ({VectorCoveragePercent:F1}%)";
    public double VectorCoveragePercent => metrics is null || metrics.TotalSegments <= 0
        ? 0
        : Math.Clamp((double)metrics.EmbeddedSegments * 100.0 / metrics.TotalSegments, 0, 100);
    public bool IsBackfilling
    {
        get => isBackfilling;
        private set
        {
            if (SetProperty(ref isBackfilling, value))
            {
                OnPropertyChanged(nameof(CanStartBackfill));
            }
        }
    }
    public bool CanStartBackfill => !isBackfilling;
    public string MaintenanceStatus
    {
        get => maintenanceStatus;
        private set => SetProperty(ref maintenanceStatus, value);
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024):F2} GB",
        >= 1024L * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
        >= 1024 => $"{bytes / 1024.0:F0} KB",
        _ => $"{bytes} B"
    };

    public StorageModelViewModel(IDesktopBackend backend)
    {
        this.backend = backend;
    }

    public async Task RefreshStatusAsync()
    {
        try
        {
            status = await backend.GetStatusAsync();
            OnPropertyChanged(nameof(DatabasePath));
            OnPropertyChanged(nameof(MigrationNotice));
            OnPropertyChanged(nameof(FilesCount));
            OnPropertyChanged(nameof(DoneCount));
            OnPropertyChanged(nameof(PendingCount));
            OnPropertyChanged(nameof(PartialCount));
            OnPropertyChanged(nameof(IndexedAndPartialCount));
            OnPropertyChanged(nameof(FailedCount));
            OnPropertyChanged(nameof(StatusDetail));
            await RefreshQueueStatusAsync();
            long version = Interlocked.Increment(ref metricsRefreshVersion);
            var latestMetrics = await backend.GetStorageMetricsAsync();
            if (Interlocked.Read(ref metricsRefreshVersion) == version)
            {
                metrics = latestMetrics;
                OnPropertyChanged(nameof(DatabaseSizeText));
                OnPropertyChanged(nameof(PreviewCacheSizeText));
                OnPropertyChanged(nameof(VectorCoverageText));
                OnPropertyChanged(nameof(VectorCoveragePercent));
            }
        }
        catch (ObjectDisposedException)
        {
            // App/backend is shutting down; ignore silently.
        }
        catch (Exception ex)
        {
            StatusMessage = $"状态读取失败：{ex.Message}";
        }
    }

    public async Task StartBackfillAsync()
    {
        if (isBackfilling) return;
        backfillCts?.Cancel();
        backfillCts?.Dispose();
        backfillCts = new CancellationTokenSource();
        IsBackfilling = true;
        MaintenanceStatus = "正在启动推理宿主，准备补全缺失的语义向量…";
        try
        {
            if (metrics is null)
            {
                try
                {
                    metrics = await backend.GetStorageMetricsAsync();
                    OnPropertyChanged(nameof(DatabaseSizeText));
                    OnPropertyChanged(nameof(PreviewCacheSizeText));
                    OnPropertyChanged(nameof(VectorCoverageText));
                    OnPropertyChanged(nameof(VectorCoveragePercent));
                }
                catch { }
            }
            long baseEmbedded = metrics?.EmbeddedSegments ?? 0;
            long baseTotal = metrics?.TotalSegments ?? 0;
            Volatile.Write(ref lastCoverageRefreshTick, Environment.TickCount64);

            var progress = new Progress<(int Processed, int Remaining)>(p =>
            {
                if (p.Processed == 0 && p.Remaining < 0)
                {
                    MaintenanceStatus = "推理宿主已就绪，正在扫描待补全的语义分段…";
                }
                else if (p.Processed == 0 && p.Remaining > 0)
                {
                    MaintenanceStatus = $"正在后台补全语义向量：已就绪，正在计算首批 {p.Remaining:N0} 条分段…";
                }
                else
                {
                    MaintenanceStatus = p.Remaining > 0
                        ? $"正在后台补全语义向量：已生成 {p.Processed:N0} 条（本批 {p.Remaining:N0} 条）…"
                        : $"正在后台补全语义向量：已生成 {p.Processed:N0} 条…";
                    if (p.Processed > 0 && baseTotal > 0 && metrics is not null)
                    {
                        long liveEmbedded = Math.Min(baseTotal, baseEmbedded + p.Processed);
                        if (liveEmbedded != metrics.EmbeddedSegments)
                        {
                            metrics = metrics with { EmbeddedSegments = liveEmbedded };
                            OnPropertyChanged(nameof(VectorCoverageText));
                            OnPropertyChanged(nameof(VectorCoveragePercent));
                        }
                    }
                    // Slow background refresh (30s) avoids saturating SQLite auxReadDb and pinning WAL read marks.
                    if (Environment.TickCount64 - Volatile.Read(ref lastCoverageRefreshTick) >= 30_000)
                    {
                        _ = RefreshCoverageCounterOnlyAsync();
                    }
                }
            });
            int added = await backend.RunVectorBackfillAsync(0, progress, backfillCts.Token);
            MaintenanceStatus = added > 0
                ? $"向量补全完成：新增 {added:N0} 条语义向量。"
                : "所有分段均已包含语义向量，无需补全。";
            await RefreshStatusAsync();
        }
        catch (OperationCanceledException)
        {
            MaintenanceStatus = "已停止向量补全（已生成的向量已持久化保存）。";
            await RefreshStatusAsync();
        }
        catch (IndexingPausedException)
        {
            MaintenanceStatus = "全局索引处于暂停状态，请先点击右下角“继续索引”后再启动向量补全。";
        }
        catch (Exception ex)
        {
            MaintenanceStatus = $"向量补全失败：{ex.Message}";
            await RefreshStatusAsync();
        }
        finally
        {
            IsBackfilling = false;
        }
    }

    private async Task RefreshCoverageCounterOnlyAsync()
    {
        if (Interlocked.CompareExchange(ref coverageRefreshInFlight, 1, 0) != 0) return;
        try
        {
            long version = Interlocked.Read(ref metricsRefreshVersion);
            var latest = await backend.GetStorageMetricsAsync();
            if (latest is not null && Interlocked.Read(ref metricsRefreshVersion) == version)
            {
                metrics = latest;
                OnPropertyChanged(nameof(DatabaseSizeText));
                OnPropertyChanged(nameof(PreviewCacheSizeText));
                OnPropertyChanged(nameof(VectorCoverageText));
                OnPropertyChanged(nameof(VectorCoveragePercent));
            }
        }
        catch (ObjectDisposedException)
        {
            // App/backend is shutting down; ignore silently.
        }
        catch (Exception ex)
        {
            AppLog.Warn("Failed to refresh vector coverage counter during backfill", ex);
        }
        finally
        {
            Volatile.Write(ref lastCoverageRefreshTick, Environment.TickCount64);
            Interlocked.Exchange(ref coverageRefreshInFlight, 0);
        }
    }

    public void StopBackfill() => backfillCts?.Cancel();

    public async Task ClearPreviewCacheAsync()
    {
        try
        {
            int deleted = await backend.ClearPreviewCacheAsync();
            MaintenanceStatus = $"已清理 {deleted} 个离线预览缓存文件。";
            await RefreshStatusAsync();
        }
        catch (Exception ex)
        {
            MaintenanceStatus = $"清理缓存失败：{ex.Message}";
        }
    }

    public async Task CompactDatabaseAsync()
    {
        try
        {
            int pages = await backend.CompactDatabaseAsync();
            MaintenanceStatus = pages > 0
                ? $"数据库整理完成，已回收 {pages:N0} 个空闲页。"
                : "数据库空间已紧凑，暂无待回收空闲页。";
            await RefreshStatusAsync();
        }
        catch (Exception ex)
        {
            MaintenanceStatus = $"数据库整理失败：{ex.Message}";
        }
    }

    public async Task RetryFailedAsync()
    {
        try
        {
            var count = await backend.ResetFailedFilesAsync();
            StatusMessage = count > 0 
                ? $"已重置 {count} 个文件为待处理状态，正在启动索引..."
                : "当前没有需要重置的文件。";
            await RefreshStatusAsync();
            if (count > 0)
            {
                var s = await backend.LoadSettingsAsync();
                if (s.Folders.Count > 0)
                {
                    _ = backend.IndexAsync(new IndexRequest(s.Folders, Excluded: s.Skipped, SkipTypes: s.SkipTypes, Code: false, AllowPowerPointAutomation: true));
                }
                if (s.CodeFolders.Count > 0)
                {
                    _ = backend.IndexAsync(new IndexRequest(s.CodeFolders, Excluded: s.CodeSkipped, SkipTypes: s.SkipTypes, Code: true, AllowPowerPointAutomation: false));
                }
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"重试失败文件出错: {ex.Message}";
        }
    }

    // The queue status is a read-only projection of the live coordinator; it never mutates indexing.
    internal async Task RefreshQueueStatusAsync()
    {
        try
        {
            queue = await backend.GetIndexingQueueStatusAsync();
            failures = await backend.GetFailureSummaryAsync();
        }
        catch (ObjectDisposedException)
        {
            queue = null;
        }
        catch (Exception ex)
        {
            queue = null;
            StatusMessage = $"Queue status unavailable: {ex.Message}";
        }
        OnPropertyChanged(nameof(FailureSummary));
        OnPropertyChanged(nameof(HasFailures));
        OnPropertyChanged(nameof(QueueSummary));
        OnPropertyChanged(nameof(QueueHealth));
        OnPropertyChanged(nameof(BudgetRows));
    }

    // Explicit user action: GetEmbeddingInfo starts the model host and hashes weights.
    // Must NOT be called automatically on page load.
    public async Task InspectModelAsync()
    {
        if (IsInspecting) return;

        IsInspecting = true;
        InspectionError = null;
        StatusMessage = "Starting inference host and checking model contract...";

        try
        {
            embeddingInfo = await backend.GetEmbeddingInfoAsync();
            HasEmbeddingInfo = true;
            StatusMessage = DescribeInspection(embeddingInfo);

            OnPropertyChanged(nameof(ProfileId));
            OnPropertyChanged(nameof(Dimension));
            OnPropertyChanged(nameof(RuntimeHost));
            OnPropertyChanged(nameof(ModelName));
            OnPropertyChanged(nameof(Revision));
            OnPropertyChanged(nameof(RequestedProvider));
            OnPropertyChanged(nameof(ValidationStatus));
            OnPropertyChanged(nameof(Capabilities));
            OnPropertyChanged(nameof(BackendStatusRaw));
            OnPropertyChanged(nameof(BackendStatusSummary));
        }
        catch (Exception ex)
        {
            HasEmbeddingInfo = false;
            InspectionError = ex.Message;
            StatusMessage = $"Inspection error: {ex.Message}";
        }
        finally
        {
            IsInspecting = false;
        }
    }

    public static string SummarizeBackendStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "未提供状态";
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return Truncate(raw, 200);
            }

            var parts = new List<string>();

            if (root.TryGetProperty("epoch", out var epochProp) && epochProp.TryGetInt64(out var epoch))
            {
                parts.Add($"Epoch: {epoch}");
            }

            if (root.TryGetProperty("device", out var deviceProp) && deviceProp.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                parts.Add($"Device: {deviceProp.GetString()}");
            }

            if (root.TryGetProperty("providers", out var providersProp) && providersProp.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                var providerList = new List<string>();
                foreach (var item in providersProp.EnumerateArray())
                {
                    if (item.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                        var state = item.TryGetProperty("state", out var s) ? s.GetString() : null;
                        if (name != null)
                        {
                            providerList.Add(state != null ? $"{name} ({state})" : name);
                        }
                    }
                    else if (item.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        providerList.Add(item.GetString()!);
                    }
                }
                if (providerList.Count > 0)
                {
                    parts.Add($"Providers: {string.Join(", ", providerList)}");
                }
            }

            if (root.TryGetProperty("graphs", out var graphsProp) && graphsProp.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                var graphList = new List<string>();
                foreach (var item in graphsProp.EnumerateArray())
                {
                    if (item.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        var g = item.TryGetProperty("graph", out var gp) ? gp.GetString() : null;
                        var candidate = item.TryGetProperty("eligible_candidate", out var ec) ? ec.GetString() : null;
                        var last = item.TryGetProperty("last_execution", out var le) ? le.GetString() : null;
                        if (g != null)
                        {
                            graphList.Add($"{g}: {candidate ?? last ?? "CPU"}");
                        }
                    }
                }
                if (graphList.Count > 0)
                {
                    parts.Add($"Graphs: {string.Join("; ", graphList)}");
                }
            }

            if (parts.Count > 0)
            {
                return string.Join(" | ", parts);
            }

            var props = root.EnumerateObject().Take(4)
                .Select(p => $"{p.Name}: {Truncate(p.Value.ToString(), 40)}");
            var summary = string.Join(", ", props);
            return string.IsNullOrEmpty(summary) ? Truncate(raw, 200) : summary;
        }
        catch
        {
            return Truncate(raw, 200);
        }
    }

    // The message must describe what the host actually reported, not a preferred default.
    internal static string DescribeInspection(EmbeddingInfo? info)
    {
        if (info is null) return "Embedding host did not report status.";
        var provider = info.RequestedProvider;
        var preference = provider switch
        {
            "CPUExecutionProvider" => "cpu only",
            "device-auto-with-real-model-gates" => "auto: discrete GPU, then NPU, then integrated GPU, then CPU",
            "device-discrete-gpu-with-real-model-gates" => "discrete GPU only",
            "device-npu-with-real-model-gates" => "NPU only",
            "device-gpu-with-real-model-gates" => "any GPU",
            _ => provider
        };
        var graphs = SummarizeGraphRouting(info.BackendStatus);
        return graphs.Length == 0
            ? $"Embedding host online. Device policy: {preference}. Acceleration qualifies on the first real embedding run."
            : $"Embedding host online. Device policy: {preference}. Graph routing: {graphs}";
    }

    internal static string SummarizeGraphRouting(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return string.Empty;
            var rejected = new Dictionary<string, string>(StringComparer.Ordinal);
            if (root.TryGetProperty("providers", out var providers) && providers.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var item in providers.EnumerateArray())
                {
                    if (item.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                    var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var state = item.TryGetProperty("state", out var s) ? s.GetString() : null;
                    if (name is null || state is null) continue;
                    var slash = name.IndexOf('/', StringComparison.Ordinal);
                    if (slash > 0 && state.StartsWith("rejected:", StringComparison.Ordinal))
                        rejected[name[..slash]] = state;
                }
            }
            if (!root.TryGetProperty("graphs", out var graphs) || graphs.ValueKind != System.Text.Json.JsonValueKind.Array) return string.Empty;
            var parts = new List<string>();
            foreach (var item in graphs.EnumerateArray())
            {
                if (item.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                var graph = item.TryGetProperty("graph", out var g) ? g.GetString() : null;
                if (graph is null) continue;
                var eligible = item.TryGetProperty("eligible_candidate", out var ec) ? ec.GetString() : null;
                var candidates = item.TryGetProperty("candidate_devices", out var cd) && cd.ValueKind == System.Text.Json.JsonValueKind.Array ? cd.GetArrayLength() : 0;
                if (eligible is not null && !eligible.StartsWith("CPUExecutionProvider", StringComparison.Ordinal))
                    parts.Add($"{graph}: {eligible}");
                else if (rejected.TryGetValue(graph, out var reason))
                    parts.Add($"{graph}: CPU, accelerator rejected ({reason})");
                else if (candidates > 0)
                    parts.Add($"{graph}: CPU, {candidates} candidate(s) await real-model qualification");
                else
                    parts.Add($"{graph}: CPU, no applicable device");
            }
            return string.Join("; ", parts);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string Truncate(string text, int maxLength)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength] + "...";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private bool SetProperty<T>(ref T storage, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(storage, value)) return false;
        storage = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}
