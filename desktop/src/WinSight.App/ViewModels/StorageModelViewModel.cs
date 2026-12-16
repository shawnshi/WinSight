using System.IO;
using System.Text;
using WinSight.App.Services;
using WinSight.Core;
using WinSight.Core.Diagnostics;

namespace WinSight.App.ViewModels;

public sealed class StorageModelViewModel : ObservableObject
{
    private readonly IDesktopBackend backend;
    private EngineStatus? status;
    private EmbeddingInfo? embeddingInfo;
    private bool isInspecting;
    private bool hasEmbeddingInfo;
    private string? inspectionError;
    private string statusMessage = "点击下方按钮探测向量宿主与本机硬件加速状态。";
    private string queueActionStatus = string.Empty;

    private IndexingQueueStatus? queue;
    public string QueueSummary => queue is null
        ? "暂无队列活动记录。"
        : $"等待处理 {queue.Pending} · 稳定等待 {queue.Stabilizing} · 就绪 {queue.Ready} · 处理中 {queue.Running} · 失败 {queue.Failed} · 延后 {queue.Deferred}";

    public string QueueHealth => queue is null
        ? "—"
        : $"已忽略 {queue.Dropped} · 监听溢出 {queue.WatcherOverflows} · 上次校对 {(queue.LastReconcileUtc is { } at ? at.ToLocalTime().ToString("HH:mm:ss") : "尚未执行")} · 同步模式：{DescribeUsn(queue.UsnState)}";

    internal static string DescribeUsn(string state) => state switch
    {
        "manual-mode" => "手动全速索引",
        "background-disabled" => "后台自动同步未开启（按需手动索引）",
        "starting" or "initializing" or "not-attempted" => "正在初始化同步引擎…",
        "active" => "NTFS 变更日志实时跟踪已就绪",
        _ when state.StartsWith("usn_caught_up", StringComparison.Ordinal) => "NTFS 变更日志已对齐",
        _ when state.Contains("access-denied", StringComparison.Ordinal) => "目录监听与定时校对持续同步（变更日志需管理员权限）",
        _ => state
    };

    private IReadOnlyList<string> failures = Array.Empty<string>();
    public IReadOnlyList<string> FailureItems => failures;
    public string FailureSummary => failures.Count == 0 ? "无文件索引失败记录。" : string.Join(Environment.NewLine, failures);
    public bool HasFailures => failures.Count > 0;
    public string QueueActionStatus
    {
        get => queueActionStatus;
        private set => SetProperty(ref queueActionStatus, value);
    }

    private IReadOnlyList<FailedFileItem> allFailedItems = Array.Empty<FailedFileItem>();
    private IReadOnlyList<FailedFileItem> filteredFailedItems = Array.Empty<FailedFileItem>();
    private IReadOnlyList<FailedCategorySummary> failedCategories = Array.Empty<FailedCategorySummary>();
    private bool isDiagnosticDrawerOpen;
    private bool isLoadingDiagnostics;
    private string selectedFailureCategory = "all";
    private string diagnosticStatusText = string.Empty;

    public bool IsDiagnosticDrawerOpen
    {
        get => isDiagnosticDrawerOpen;
        private set => SetProperty(ref isDiagnosticDrawerOpen, value);
    }

    public bool IsLoadingDiagnostics
    {
        get => isLoadingDiagnostics;
        private set => SetProperty(ref isLoadingDiagnostics, value);
    }

    public string SelectedFailureCategory
    {
        get => selectedFailureCategory;
        private set => SetProperty(ref selectedFailureCategory, value);
    }

    public IReadOnlyList<FailedFileItem> FailedFileItems => filteredFailedItems;
    public IReadOnlyList<FailedCategorySummary> FailedCategorySummaries => failedCategories;

    public string DiagnosticSummaryText => allFailedItems.Count == 0
        ? "当前没有索引异常文件。"
        : $"共 {allFailedItems.Count} 个异常文件 · 按根因分为 {Math.Max(0, failedCategories.Count - 1)} 类";

    public string DiagnosticStatusText
    {
        get => diagnosticStatusText;
        private set => SetProperty(ref diagnosticStatusText, value);
    }

    public bool HasAnyFailedFiles => FailedCount > 0 || allFailedItems.Count > 0;

    public IReadOnlyList<string> BudgetRows => queue is null || queue.Budgets.Count == 0
        ? Array.Empty<string>()
        : queue.Budgets.Select(b => $"调度档位（{b.Class}）：解析并发 {b.ExtractConcurrency} · 向量并发 {b.InferenceConcurrency}").ToArray();

    public string MigrationNotice => $"当前生效索引库：{DatabasePath}";
    public string DatabasePath => status?.IndexPath ?? "默认本地索引库";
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
        private set
        {
            if (SetProperty(ref hasEmbeddingInfo, value))
                OnPropertyChanged(nameof(ModelReadinessText));
        }
    }

    public string? InspectionError
    {
        get => inspectionError;
        private set
        {
            if (SetProperty(ref inspectionError, value))
                OnPropertyChanged(nameof(ModelReadinessText));
        }
    }

    public string ModelReadinessText => !string.IsNullOrEmpty(inspectionError)
        ? "模型探查异常"
        : hasEmbeddingInfo
            ? "向量引擎已就绪"
            : "硬件未探查";

    public string StatusMessage
    {
        get => statusMessage;
        private set => SetProperty(ref statusMessage, value);
    }

    public string ProfileId => embeddingInfo?.ProfileId ?? "尚未探查";
    public int Dimension => embeddingInfo?.Dimension ?? 768;
    public string RuntimeHost => embeddingInfo?.Runtime ?? "WinSight 本地推理宿主";
    public string ModelName => embeddingInfo?.Model ?? "EmbeddingGemma-2 多模态向量模型";
    public string Revision => embeddingInfo?.Revision ?? "—";
    public string RequestedProvider => embeddingInfo?.RequestedProvider ?? "尚未检测";
    public string ValidationStatus => embeddingInfo?.Validation ?? "尚未校验";
    public IReadOnlyList<string> Capabilities => embeddingInfo?.Capabilities ?? [];
    public string BackendStatusRaw => embeddingInfo?.BackendStatus ?? "";
    public string BackendStatusSummary => SummarizeBackendStatus(embeddingInfo?.BackendStatus);

    private StorageMetrics? metrics;
    private CancellationTokenSource? backfillCts;
    private bool isBackfilling;
    private bool isCompacting;
    private string maintenanceStatus = "";
    private int coverageRefreshInFlight;
    private long lastCoverageRefreshTick;
    private long metricsRefreshVersion;
    internal const long MetricsRefreshThrottleMs = 30_000;

    public string DatabaseSizeText => metrics is null ? "—" : FormatBytes(metrics.DatabaseBytes);
    public string PreviewCacheSizeText => metrics is null ? "—" : $"{metrics.PreviewCacheFiles} 项 · {FormatBytes(metrics.PreviewCacheBytes)}";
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
                OnPropertyChanged(nameof(CanStartBackfill));
        }
    }
    public bool CanStartBackfill => !isBackfilling;
    public bool IsCompacting
    {
        get => isCompacting;
        private set
        {
            if (SetProperty(ref isCompacting, value))
                OnPropertyChanged(nameof(CanCompactDatabase));
        }
    }
    public bool CanCompactDatabase => !isCompacting;
    public string MaintenanceStatus
    {
        get => maintenanceStatus;
        private set => SetProperty(ref maintenanceStatus, value);
    }

    // Consolidated Advanced Maintenance (Migration, Rebuild, Hardware/NPU Probe)
    private string migrationTarget = "";
    private string migrationSummary = "选择新的空目录后可安全迁移索引数据库，原索引将保留为备份。";
    private bool migrationBusy;
    public string MigrationTarget
    {
        get => migrationTarget;
        set => SetProperty(ref migrationTarget, value ?? "");
    }
    public string MigrationSummary => migrationSummary;
    public bool CanMigrate => !migrationBusy;

    private string rebuildSummary = "仅在切换模型或词典版本后需要执行全量索引重建。";
    public string RebuildSummary => rebuildSummary;

    private string npuSummary = "尚未执行硬件探查。";
    private IReadOnlyList<string> npuDevices = Array.Empty<string>();
    private string npuQualification = "首次加载模型后将显示各模态执行设备路由。";
    private bool npuBusy;
    public string NpuSummary => npuSummary;
    public IReadOnlyList<string> NpuDevices => npuDevices;
    public string NpuQualification => npuQualification;
    public bool NpuBusy
    {
        get => npuBusy;
        private set { if (SetProperty(ref npuBusy, value)) OnPropertyChanged(nameof(CanProbeNpu)); }
    }
    public bool CanProbeNpu => !npuBusy;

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

    public async Task RefreshStatusAsync(bool forceMetrics = true)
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
            OnPropertyChanged(nameof(HasAnyFailedFiles));
            OnPropertyChanged(nameof(StatusDetail));
            await RefreshQueueStatusAsync();
            bool shouldFetchMetrics = forceMetrics
                || metrics is null
                || (!isBackfilling && Environment.TickCount64 - Volatile.Read(ref lastCoverageRefreshTick) >= MetricsRefreshThrottleMs);
            if (shouldFetchMetrics)
            {
                long version = Interlocked.Increment(ref metricsRefreshVersion);
                var latestMetrics = await backend.GetStorageMetricsAsync();
                Volatile.Write(ref lastCoverageRefreshTick, Environment.TickCount64);
                if (Interlocked.Read(ref metricsRefreshVersion) == version)
                {
                    metrics = latestMetrics;
                    OnPropertyChanged(nameof(DatabaseSizeText));
                    OnPropertyChanged(nameof(PreviewCacheSizeText));
                    OnPropertyChanged(nameof(VectorCoverageText));
                    OnPropertyChanged(nameof(VectorCoveragePercent));
                }
            }
        }
        catch (ObjectDisposedException) { }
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
                    MaintenanceStatus = "推理宿主已就绪，正在扫描待补全分段…";
                }
                else if (p.Processed == 0 && p.Remaining > 0)
                {
                    MaintenanceStatus = $"正在后台补全语义向量：本批 {p.Remaining:N0} 条…";
                }
                else
                {
                    MaintenanceStatus = p.Remaining > 0
                        ? $"正在后台补全语义向量：已生成 {p.Processed:N0} 条（本批剩余约 {p.Remaining:N0} 条）…"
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
                    if (Environment.TickCount64 - Volatile.Read(ref lastCoverageRefreshTick) >= MetricsRefreshThrottleMs)
                        _ = RefreshCoverageCounterOnlyAsync();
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
            MaintenanceStatus = "已停止向量补全（已生成的向量已保存）。";
            await RefreshStatusAsync();
        }
        catch (IndexingPausedException)
        {
            MaintenanceStatus = "全局索引处于暂停状态，请先点击右下角“恢复索引”后再启动向量补全。";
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
        catch (ObjectDisposedException) { }
        catch (Exception ex) { AppLog.Warn("Failed to refresh vector coverage counter during backfill", ex); }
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
            MaintenanceStatus = $"已清理 {deleted} 个页面预览缓存文件（源文件不受影响）。";
            await RefreshStatusAsync();
        }
        catch (Exception ex)
        {
            MaintenanceStatus = $"清理缓存失败：{ex.Message}";
        }
    }

    public async Task CompactDatabaseAsync()
    {
        if (isCompacting) return;
        IsCompacting = true;
        MaintenanceStatus = "正在整理索引空间…";
        try
        {
            int pages = await backend.CompactDatabaseAsync();
            MaintenanceStatus = pages > 0
                ? $"索引空间整理完成，已释放 {pages:N0} 个空闲页。"
                : "索引空间已很紧凑，暂无需释放。";
            await RefreshStatusAsync();
        }
        catch (Exception ex)
        {
            MaintenanceStatus = $"整理索引空间失败：{ex.Message}";
        }
        finally
        {
            IsCompacting = false;
        }
    }

    public async Task RetryFailedAsync()
    {
        try
        {
            var count = await backend.ResetFailedFilesAsync();
            QueueActionStatus = count > 0
                ? $"已将 {count} 个异常文件重新加入队列并开始处理…"
                : "当前没有需要重试的异常文件。";
            await RefreshStatusAsync();
            if (isDiagnosticDrawerOpen)
                await LoadFailedDiagnosticsAsync();
            if (count > 0)
            {
                var s = await backend.LoadSettingsAsync();
                if (s.Folders.Count > 0)
                    _ = backend.IndexAsync(new IndexRequest(s.Folders, Excluded: s.Skipped, SkipTypes: s.SkipTypes, Code: false, AllowPowerPointAutomation: true, GeneratePageImages: s.GeneratePageImages));
                if (s.CodeFolders.Count > 0)
                    _ = backend.IndexAsync(new IndexRequest(s.CodeFolders, Excluded: s.CodeSkipped, SkipTypes: null, Code: true, AllowPowerPointAutomation: false));
            }
        }
        catch (Exception ex)
        {
            QueueActionStatus = $"重试失败文件出错：{ex.Message}";
        }
    }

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
            QueueActionStatus = $"暂时无法读取队列状态：{ex.Message}";
        }
        OnPropertyChanged(nameof(FailureItems));
        OnPropertyChanged(nameof(FailureSummary));
        OnPropertyChanged(nameof(HasFailures));
        OnPropertyChanged(nameof(QueueSummary));
        OnPropertyChanged(nameof(QueueHealth));
        OnPropertyChanged(nameof(BudgetRows));
    }

    public async Task ToggleDiagnosticDrawerAsync()
    {
        if (IsDiagnosticDrawerOpen)
        {
            IsDiagnosticDrawerOpen = false;
            return;
        }
        IsDiagnosticDrawerOpen = true;
        await LoadFailedDiagnosticsAsync();
    }

    public void CloseDiagnosticDrawer() => IsDiagnosticDrawerOpen = false;

    public async Task LoadFailedDiagnosticsAsync()
    {
        if (isLoadingDiagnostics) return;
        IsLoadingDiagnostics = true;
        DiagnosticStatusText = string.Empty;
        try
        {
            var records = await backend.GetFailedFilesAsync(500);
            var (items, categories) = FailedFileDiagnosticsHelper.Classify(records);
            allFailedItems = items;
            failedCategories = categories;
            if (!categories.Any(c => string.Equals(c.Key, selectedFailureCategory, StringComparison.Ordinal)))
                selectedFailureCategory = "all";
            OnPropertyChanged(nameof(FailedCategorySummaries));
            OnPropertyChanged(nameof(DiagnosticSummaryText));
            OnPropertyChanged(nameof(HasAnyFailedFiles));
            ApplyFailureFilter();
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            DiagnosticStatusText = $"加载异常诊断清单失败：{ex.Message}";
        }
        finally
        {
            IsLoadingDiagnostics = false;
        }
    }

    public void SelectFailureCategory(string categoryKey)
    {
        var normalized = string.IsNullOrWhiteSpace(categoryKey) ? "all" : categoryKey;
        if (string.Equals(selectedFailureCategory, normalized, StringComparison.Ordinal)) return;
        SelectedFailureCategory = normalized;
        ApplyFailureFilter();
    }

    private void ApplyFailureFilter()
    {
        filteredFailedItems = string.Equals(selectedFailureCategory, "all", StringComparison.Ordinal)
            ? allFailedItems
            : allFailedItems.Where(i => string.Equals(i.CategoryKey, selectedFailureCategory, StringComparison.Ordinal)).ToArray();
        OnPropertyChanged(nameof(FailedFileItems));
        OnPropertyChanged(nameof(SelectedFailureCategory));
    }

    public bool ExportFailedCsv(string filePath, out string? error)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var csv = FailedFileDiagnosticsHelper.FormatCsv(filteredFailedItems);
            File.WriteAllText(filePath, csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            DiagnosticStatusText = $"已导出 {filteredFailedItems.Count} 条记录至：{filePath}";
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            DiagnosticStatusText = $"导出 CSV 失败：{ex.Message}";
            return false;
        }
    }

    public async Task InspectModelAsync()
    {
        if (IsInspecting) return;
        IsInspecting = true;
        InspectionError = null;
        StatusMessage = "正在启动推理宿主并校验模型配置…";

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
            StatusMessage = $"模型探查失败：{ex.Message}";
        }
        finally
        {
            IsInspecting = false;
        }
    }

    public async Task InspectMigrationAsync()
    {
        if (migrationBusy) return;
        if (string.IsNullOrWhiteSpace(migrationTarget))
        {
            migrationSummary = "请先选择或输入新的空目录路径。";
            OnPropertyChanged(nameof(MigrationSummary));
            return;
        }
        migrationBusy = true;
        OnPropertyChanged(nameof(CanMigrate));
        try
        {
            var res = await backend.InspectMigrationAsync(migrationTarget.Trim());
            migrationSummary = res is null ? "当前模式不支持索引迁移。" : $"预检（{res.Phase}）：{res.Detail}";
        }
        catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            migrationSummary = "目录预检失败：" + ex.Message;
        }
        finally
        {
            migrationBusy = false;
            OnPropertyChanged(nameof(MigrationSummary));
            OnPropertyChanged(nameof(CanMigrate));
        }
    }

    public async Task MigrateIndexAsync()
    {
        if (migrationBusy) return;
        if (string.IsNullOrWhiteSpace(migrationTarget))
        {
            migrationSummary = "请先选择或输入新的空目录路径。";
            OnPropertyChanged(nameof(MigrationSummary));
            return;
        }
        migrationBusy = true;
        OnPropertyChanged(nameof(CanMigrate));
        try
        {
            var blockers = await backend.DescribeMigrationBlockersAsync();
            if (blockers.Count != 0)
            {
                migrationSummary = "暂无法迁移，请先结束或暂停以下任务：" + string.Join("；", blockers);
                return;
            }
            migrationSummary = "正在迁移索引数据并校验完整性…";
            OnPropertyChanged(nameof(MigrationSummary));
            var res = await backend.MigrateIndexAsync(migrationTarget.Trim());
            migrationSummary = res is null ? "当前模式不支持索引迁移。" : $"迁移结果（{res.Phase}）：{res.Detail}";
            await RefreshStatusAsync();
        }
        catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            migrationSummary = "迁移失败：" + ex.Message;
        }
        finally
        {
            migrationBusy = false;
            OnPropertyChanged(nameof(MigrationSummary));
            OnPropertyChanged(nameof(CanMigrate));
        }
    }

    public async Task RefreshRebuildStateAsync()
    {
        try
        {
            var needed = await backend.RebuildNeededAsync();
            rebuildSummary = needed
                ? "检测到模型或词典代际已更新，建议执行全量重建以确保最佳召回。"
                : "当前索引格式与正在运行的模型及词典完全匹配，无需重建。";
            if (backend.RebuildStatus != "idle") rebuildSummary += $"（状态：{backend.RebuildStatus}）";
        }
        catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or TimeoutException)
        {
            rebuildSummary = "读取代际状态失败：" + ex.Message;
        }
        OnPropertyChanged(nameof(RebuildSummary));
    }

    public async Task StartRebuildAsync()
    {
        try
        {
            var outcome = await backend.StartRebuildAsync();
            rebuildSummary = outcome == "started"
                ? "全量索引重建已在后台启动，可在上方进度栏查看实时进展。"
                : "未能启动全量重建：" + outcome;
        }
        catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or TimeoutException)
        {
            rebuildSummary = "启动全量重建失败：" + ex.Message;
        }
        OnPropertyChanged(nameof(RebuildSummary));
    }

    public async Task ProbeNpuAsync()
    {
        if (npuBusy) return;
        NpuBusy = true;
        npuSummary = "正在检测本机 NPU / GPU 加速支持…";
        OnPropertyChanged(nameof(NpuSummary));
        try
        {
            var probe = await backend.ProbeWinMlAsync();
            if (probe is null || probe.Error is { Length: > 0 })
            {
                npuSummary = "硬件加速探针暂不可用：" + (probe?.Error ?? "无可用后台服务");
                npuDevices = Array.Empty<string>();
            }
            else
            {
                var accelerated = probe.Devices.Count(d => !string.Equals(d.Type, "CPU", StringComparison.OrdinalIgnoreCase));
                npuSummary = $"推理运行时 {probe.OrtVersion} · 共检测到 {probe.Devices.Count} 台设备（含 {accelerated} 个 NPU/GPU 加速设备）";
                npuDevices = probe.Devices.Select(d => $"{d.Ep} · {d.Type}（设备 {d.DeviceId}）").ToArray();
            }
            OnPropertyChanged(nameof(NpuSummary));
            OnPropertyChanged(nameof(NpuDevices));

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var info = await backend.GetEmbeddingInfoAsync(cts.Token);
                npuQualification = SettingsViewModel.FormatQualificationSummary(info.BackendStatus);
            }
            catch (OperationCanceledException)
            {
                npuQualification = "推理宿主当前正忙于后台任务，未能及时返回路由状态，请稍后重试。";
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or TimeoutException)
            {
                npuQualification = "暂无法获取加速路由状态：" + ex.Message;
            }
            OnPropertyChanged(nameof(NpuQualification));
        }
        finally
        {
            NpuBusy = false;
        }
    }

    public static string SummarizeBackendStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "暂未报告运行状态";
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return Truncate(raw, 200);

            var parts = new List<string>();
            if (root.TryGetProperty("device", out var deviceProp) && deviceProp.ValueKind == System.Text.Json.JsonValueKind.String)
                parts.Add($"当前设备：{deviceProp.GetString()}");

            if (root.TryGetProperty("providers", out var providersProp) && providersProp.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                var providerList = new List<string>();
                foreach (var item in providersProp.EnumerateArray())
                {
                    if (item.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                        if (name != null) providerList.Add(name);
                    }
                    else if (item.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        providerList.Add(item.GetString()!);
                    }
                }
                if (providerList.Count > 0) parts.Add($"已注册引擎：{string.Join(", ", providerList)}");
            }
            return parts.Count > 0 ? string.Join(" · ", parts) : Truncate(raw, 200);
        }
        catch { return Truncate(raw, 200); }
    }

    internal static string DescribeInspection(EmbeddingInfo? info)
    {
        if (info is null) return "向量推理宿主未返回状态。";
        var preference = info.RequestedProvider switch
        {
            "CPUExecutionProvider" => "仅使用 CPU",
            "device-auto-with-real-model-gates" => "自动优选（独立显卡 → NPU → 核显 → CPU）",
            "device-discrete-gpu-with-real-model-gates" => "仅使用独立显卡",
            "device-npu-with-real-model-gates" => "仅使用 NPU",
            "device-gpu-with-real-model-gates" => "优先使用 GPU",
            _ => info.RequestedProvider
        };
        var graphs = SummarizeGraphRouting(info.BackendStatus);
        return graphs.Length == 0
            ? $"向量宿主在线 · 设备策略：{preference} · 首次真实推理时将完成加速验证。"
            : $"向量宿主在线 · 设备策略：{preference} · 当前路由：{graphs}";
    }

    internal static string SummarizeGraphRouting(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return string.Empty;
            if (!root.TryGetProperty("graphs", out var graphs) || graphs.ValueKind != System.Text.Json.JsonValueKind.Array) return string.Empty;
            var parts = new List<string>();
            foreach (var item in graphs.EnumerateArray())
            {
                if (item.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                var graph = item.TryGetProperty("graph", out var g) ? g.GetString() : null;
                if (graph is null) continue;
                var eligible = item.TryGetProperty("eligible_candidate", out var ec) ? ec.GetString() : null;
                parts.Add(!string.IsNullOrWhiteSpace(eligible) ? $"{graph}: {eligible}" : $"{graph}: CPU");
            }
            return string.Join("；", parts);
        }
        catch { return string.Empty; }
    }

    private static string Truncate(string text, int maxLength)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength] + "…";
    }
}
