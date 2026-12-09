# WinSight（智寻）

穿透图文，直达桌面。面向 Windows 11 的纯本地多模态文件检索工具与本地智能体记忆接口。
See Through Files, Instantly. Local Multimodal Search for Windows 11 and Agents.

WinSight（智寻）基于 .NET 11、WinUI 3（Windows App SDK 2.5.1）、SQLite FTS5 与隔离式多模态推理进程构建，在零云端上传与零遥测的本地环境下，对本机文档、代码、图片及音视频片段执行关键词与语义联合检索，并通过模型上下文协议（MCP）桥接至本地 AI Agent。

> **当前状态（2026-12，v1.5.12 预览里程碑）**：构建于 .NET 11 RC 预览运行时（`11.0.100-rc.3.26522.148`，配置 `RollForward=LatestPatch`），`docs/native-migration/status.json` 中 `releaseApproved` 仍为 `false`。在 v1.5.1 既有架构基础上，当前版本已完成以下核心演进与性能/内存/存储治理升级：
> 1. **混合检索 I/O、`.vecbin` v4 与缓存升级**：升级至 Schema 6 统一 `fts(name,body,seg)` 与部分覆盖索引 `ix_segments_vec_empty_excerpt`；支持 **`.vecbin` v4**（MRL-256 + 紧凑 IVF 省略冗余未聚类二值区，并新增尾部磁盘 CSR `fileIndex` 执行 `O(log F)` 零堆二分过滤，同时兼容 v1/v2/v3）`mmap` 直读与 `Avx512BW` / `AvxVnni` / `Avx2` 预量化内积；新增 `HammingDistanceWithCutoff` 半程 384-bit 提前剪枝、`SemanticCompactAnn`（收敛 `topM` 与 `ArrayPool` 堆复用 + 4 路批处理 Stage-1B 校准）、`IncrementalVacuumAsync` 本地写版本协同与 2048 页空闲门槛（30 分钟轮询）、`CanStartEarlyEmbedForProfile` 跨内存裁剪保留并行早发射嵌入、两段式 `HydrateSemanticHitsAsync`（按去重 `file_id` 批量读取 `file_anchors`）、64 槽位 `wordEvidenceLru` / `QueryEmbeddingLruCache` / `SchemaFlags` 缓存、无 PII 慢查询分阶段诊断日志（`snapshotMs`/`embedMs`/`annMs`/`hydrateMs`）、`SetMetaAsync` 非向量元数据/幂等写入保护 `vec_epoch` 免误重建 `.vecbin`、`PathSearchIndex` 大库并行构建（移除冗余 `NormPathLower` 常驻字符串），以及启动 2 秒空闲期非破坏性缓存预热（`WarmSearchCachesIfReadyAsync`）。
> 2. **流式落盘、实时 `.vecbin.delta` 与后台自愈治理**：文档库 `index.sqlite` 与代码库 `code.sqlite` 物理隔离；支持同卷 NTFS USN 离线追赶与 `>260` 字符扩展长路径；新增 `BackfillCoalescer` 聚合超大文档与归档文件分段、`StreamingVecBinWriter`（≥ 65,536 向量流式写出，大库禁用全量托管堆 OOM 回退）与两阶段 `RefreshVecBinAsync`（先 `auxReadGate` 流式暂存，再 `gate -> readGate -> auxReadGate` 驱逐活跃 `mmap` 原子替换）、`VecBinDeltaCollector` 在文件增删改提交时自动追加 `.vecbin.delta` 并通过 `NeedsVecBinDeltaCompaction`（24 MiB / 32,768 ops）空闲压实、`RunIdleVecBinMaintenanceOnceAsync` 在 30 分钟冷却与 `IndexRunLock` 约束下自动完成过期或百万级 `v3 → v4` 后台自愈并即刻预热缓存，以及启动期清扫超过 1 小时的孤儿 `*.vecbin.tmp.*` / `.binscratch` 与 `ooxml-thumb-*` 临时文件（另提供 `migrate-schema6` 无损离线迁移）。
> 3. **多模态与异构硬件加速**：基于 `EmbeddingGemma-2` 对齐 768 维文本/视觉/音频语义空间；支持 DirectML GPU + AMD XDNA 2 NPU（VitisAI `X2` `A16W8` 文本/视觉主干/音频 Conformer）Work-Stealing 异构调度、`shm_v1` 共享内存向量环、`dual_lane_v1` 并发交互绕行与 `WinSight.OcrHost` 共享内存批识别；`ExecutionProviderManager.TrimIdleSessions` 空闲期自动释放次级懒加载推理会话，`auxReadConnection` 缓存收口为 4 MB 并按库体积自适应写连接 `mmap_size`。
> 4. **桌面交互、极速预览与低冷启管线**：`WinSight.InferenceHost --preview-stdio` 启动路径经 `NoInlining` 边界隔离与 `LazyPreviewContext` 惰性初始化（消除首启期 ONNX/WinML/Office/PDF 类型预加载）；`MediaBicubic` 支持多线程 + `Avx2` 饱和打包，[NativeMediaPng](desktop/src/WinSight.Infrastructure/Media/NativeMediaPng.cs) 实现单 `IDAT` 零拷贝切片传入与 `Avx2` 32 字节并行 Adler-32 校验，PowerPoint 单页导出增设 `IsCanonicalPngHeader` 29 字节严格 IHDR 校验（自动规范化索引色/灰度 PNG）；新增 64 槽位实时权限与边缘校验和护航的文本/光栅快速预览缓存，重构缩略图通道为 `FastThumbnailGate` / `ShellCacheGate`（支持 OneDrive 云端占位符本地缓存读取）/ `ShellExtractGate(4)`（1.5 s 超时保护 + 150 ms 防抖取消 + [ThumbnailDiskCache](desktop/src/WinSight.App/Services/ThumbnailDiskCache.cs) 磁盘缓存 + `SearchItemViewModel` 256 条 / 24 MiB 内存 LRU 联动 `MemoryPressureReleased` 释放），保留 PDF 零重编码直通与 `TrayIconService` 安全降级机制。
> 5. **本地 MCP 桥混合 IPC 与安全边界**：内置 `winsight-mcp.exe`（支持 Stdio 与环回 HTTP Bearer 鉴权），新增基于命名管道与端点描述文件的混合语义转发通道（`McpSearchHost` / `HostSearchClient` / `McpSearchIpc`）——桌面主程序在线时 `mode=hybrid` 直接返回语义+词法融合结果，离线自动平滑降级为只读词法检索；强制 `SafeFile` 祖先重解析点拦截、1 MiB 请求体上限、只读零 `mmap` 隔离与 Windows Job Object 进程树回收。

---

## 1. 核心定位与交互形态

* **WinUI 3 桌面主控制台（`WinSight.App.exe`）**：`LeftCompact` 导航配合 `Ctrl+1..5` 切页保活；提供胶囊搜索框、可滚动类型筛选胶囊及下钻返回栈（支持 `最佳匹配`、`文件夹`、`文档与 PDF`、`图片与媒体`、`代码` 分组）；右侧集成滚动翻页、`SourcePreviewPane` 滚轮缩放、OCR 文本框选复制、结构化文件身份信息卡及原生 Windows 11 系统分享。
* **快捷搜索浮窗（`QuickSearchWindow`）**：`920×580` 无边框 Acrylic 悬浮面板，在鼠标所在显示器呼出，与主窗口共享筛选下钻、分类折叠（`←`/`→` 展开同文件多处命中）及右侧实时预览能力（`Ctrl+C` 复制路径、`Ctrl+Shift+C` 复制摘要）。
* **原生命令行工具（`winsight-native.exe`）**：面向脚本化与自动化运维，支持配置管理、全量/增量扫描、混合检索、原位后台向量补全（`backfill`）、Schema 5→6 无损迁移与脱敏诊断导出，默认输出结构化 JSON。
* **本地 Agent MCP 桥（`winsight-mcp.exe`）**：只读挂载本地索引，不自加载深度学习嵌入模型；当桌面主程序在线时通过本地授权命名管道（`McpSearchIpc`）提供混合语义+词法检索，离线自动回退为只读词法检索；支持一键导出 Claude Desktop、Cursor、Windsurf、VS Code 等客户端配置。

---

## 2. 功能范围与技术边界

| 能力域 | 现行实现与运行边界 |
| :--- | :--- |
| **文档与代码提取** | 支持 `.docx/.doc`（段落/表格）、`.pptx/.ppt`（幻灯片/备注）、`.xlsx/.xls`（工作表/单元格）、`.odt/.rtf/.pdf/.txt/.csv/.html` 与代码文件。`NativeDocumentPages` 默认启用 `scanOnlyVisualMode`，仅对扫描/低文本 PDF 页执行 4 页微批次视觉嵌入与 32 条批量 OCR；预览支持持久化 `--preview-stdio`、PDF `MemoryRandomAccessStream` 无锁加载、`BitmapEncoder.PngEncoderId` 零重编码直通，以及 PowerPoint 单页导出 29 字节严格 IHDR 校验与索引/灰度 PNG 自动规范化。`.wps/.et/.dps` 暂仅支持按文件名与路径检索。 |
| **图片与 OCR** | 基于 Windows Imaging Component (WIC) 硬件解码与位精确多线程 + `Avx2` 打包的两趟双三次缩放；单 `IDAT` PNG 零拷贝单遍校验与 `Avx2` 并行 Adler-32；独立子进程 `WinSight.OcrHost` 通过共享内存（`inspect-ocr-shm`）执行 `RecBatchNum=8` / `ClsBatchNum=16` 批识别，仅保留 EXIF 白名单元数据。 |
| **音视频片段** | 16 kHz PCM 音频采样（30 秒窗 / 5 秒步进）与视频关键帧采样；支持 `<10s` 短音频静态特征补零融合对齐，AMD Ryzen AI 平台通过 XDNA 2 NPU Conformer + DirectML FP16 三级流水加速。定位为片段检索，不提供离线语音全量转录。 |
| **混合检索与排序** | 中文简繁归一化（FormKC）、`jieba-rs` 分词与 Porter 词干还原；Schema 6 统一 `fts(name,body,seg)` 配合 `SchemaFlags` 缓存、64 槽位 `wordEvidenceLru` 与有界 Top-K CTE 查询（兼容 Schema 5 只读库）；`PathSearchIndex` 提供 `O(D)` 作用域与目录倒排（并行构建 + 按需路径归一化）及启动 2 秒空闲非破坏性缓存预热（`WarmSearchCachesIfReadyAsync`），`SetMetaAsync` 非向量写操作不递增 `vec_epoch`；`.vecbin` v4 `mmap` 引擎（紧凑 IVF + 磁盘 CSR `fileIndex`）结合 `CanStartEarlyEmbedForProfile` 并行早发射、`HammingDistanceWithCutoff` 半程剪枝、`QueryEmbeddingLruCache`、`1024` 样本 4 路批校准、两段式 `file_anchors` 回表水合、动态正态显著性阈值、RRF 融合排序与无 PII 慢查询分阶段日志。 |
| **增量与存储治理** | `index_tasks` 持久任务队列（批量事务提交、8 次失败死信封顶、确定性失败跳过）与 `IndexRunLock` 跨进程互斥；支持同卷 USN Journal 离线追赶（无权限或溢出时降级为 `FileSystemWatcher` + 对账）；支持 `BackfillCoalescer` 分段聚合、`StreamingVecBinWriter` 大库流式落盘（禁用托管堆回退）与两阶段 `RefreshVecBinAsync` 安全替换、`VecBinDeltaCollector` 实时追加 `.vecbin.delta` 与空闲压实/过期及 `v3 → v4` 后台自愈、`SweepOrphanVecBinScratchFiles` 启动期清扫残留临时文件、`ExcludeTypes` 实时清理及 `IncrementalVacuumAsync`（2048 页门槛）+ `wal_checkpoint(TRUNCATE)` 空间回收。 |
| **MCP 桥与安全性** | `winsight-mcp.exe` 强制 `--pipe` 与 `--http-port` 互斥、`PRAGMA mmap_size=0`、`SafeFile` 祖先重解析点（Junction/Symlink）阻断与 `1 MiB` 请求体封顶；桌面端在线时通过命名管道（`McpSearchHost`）按 `enableMcpServer` 开关鉴权执行 `mode=hybrid` 语义融合检索，离线自动回退为只读词法检索。 |
| **运行平台** | Windows 11 x64（Build `22000` 及以上）；向量推理以 DirectML GPU、AMD XDNA 2 NPU 与 CPU AVX-512BW / AVX-VNNI / AVX2 为主。 |

---

## 3. 代码结构与进程模型

```text
WinSight/
├── desktop/
│   ├── src/
│   │   ├── WinSight.App/            # WinUI 3 桌面端、缩略图磁盘缓存及托盘/热键服务（TrayIconRegistration / ThumbnailDiskCache）
│   │   ├── WinSight.Bridge/         # 本地 MCP 桥接服务（winsight-mcp.exe + HostSearchClient）
│   │   ├── WinSight.Cli/            # 原生命令行工具（winsight-native.exe）
│   │   ├── WinSight.Core/           # 共享契约、PathAuthorization、滚动日志与 SSRF 更新检查
│   │   └── WinSight.Infrastructure/ # 存储、检索、分词互操作、提取与后台协调分部类
│   │       ├── Runtime/             # DesktopBackend、BackfillCoalescer、McpSearchHost/Ipc 与快速预览缓存
│   │       ├── Search/              # SearchService、QueryEmbeddingLruCache 与 PathSearchIndex
│   │       ├── Storage/             # Schema 6 WAL 仓库、StreamingVecBinWriter 与无损迁移
│   │       ├── Indexing/            # USN 追赶、双库增量队列与长路径边界规范化
│   │       └── Media/               # 音视频采样、Office 互斥与共享内存 IPC 客户端
│   └── installer/                   # Inno Setup 7 Shape B 打包脚本（WinSight.iss）
├── inference/
│   ├── WinSight.InferenceHost/      # 多模态嵌入与 PDF/Office 预览宿主（ORT / DirectML / VitisAI）
│   ├── WinSight.OcrHost/            # RapidOCR 独立识别宿主
│   ├── WinSight.WinMlHost/          # 实验性 Windows ML 宿主
│   └── WinSight.FoundryHost/        # 可选硬件执行提供程序安装宿主
└── native/
    ├── winsight-segmenter/          # jieba-rs 中文分词 Rust CDylib
    └── winsight-tokenizer/          # HuggingFace Tokenizers Rust CDylib（支持批量编码 FFI）
```

* **进程树隔离**：推理、OCR 与硬件探测子进程均绑定 `KILL_ON_JOB_CLOSE` Job Object，后台运行默认处于 `BelowNormal` 优先级，用户触发交互检索时动态提升至 `Normal`；Office 自动化预览通过 PID 差集仅管理由自身拉起的无界面实例，避免误关用户文档。
* **多写防冲突**：`DesktopBackend` 按生命周期、索引、检索、设备与维护拆分职责；App、CLI 与定时维护进程共享 `IndexRunLock` 文件锁串行化写库操作。

---

## 4. 核心技术栈

版本声明锚定于 `desktop/Directory.Build.props`、`inference/Directory.Build.props` 与各项目 `packages.lock.json`。

| 层次 | 选型与实现细节 |
| :--- | :--- |
| **运行时与框架** | **.NET 11 RC (`net11.0-windows10.0.26100.0`)** + **Windows App SDK 2.5.1 (WinUI 3)**，手写零反射 MVVM，原生 Mica Alt / DesktopAcrylic 材质。 |
| **嵌入模型与通信** | **EmbeddingGemma-2 ONNX**（`d256` / `fp16-dml` / `a16w8-npu` 等 768 维对齐图）；`OrtIoBinding` + 2 的幂次分桶调度；`shm_v1` 共享内存环与 `dual_lane_v1` 独立 CPU Fast-Lane 绕行；`vaip_cache` 只读路径自动暂存。 |
| **向量检索引擎** | **`.vecbin` v4（MRL-256 + 紧凑 IVF + 磁盘 CSR `fileIndex`，兼容 v1/v2/v3）** `mmap` 零堆常驻直读（`StreamingVecBinWriter` 大库流式写出 + 两阶段 `RefreshVecBinAsync` 原子替换 + `.vecbin.delta` 增量链），配合 64 槽位 LOH-free `CompactVectorIndex` 增量池、`Avx512BW` / `AvxVnni` / `Avx2` 预量化内积及 `HammingDistanceWithCutoff` 半程剪枝。 |
| **词法与元数据存储** | **Microsoft.Data.Sqlite 10.0.13**（WAL + `busy_timeout=5000`）+ **FTS5 Schema 6**（`fts(name,body,seg)`、`ix_segments_vec_empty_excerpt` 部分索引与外置 `file_anchors` 表）。 |
| **原生与媒体依赖** | Rust `winsight_segmenter.dll`（jieba-rs 0.11.0）+ `winsight_tokenizer.dll`；WIC COM ABI；`Windows.Data.Pdf`；`RapidOcrNet.WinSight 4.2.0-winsight.1`。 |
| **打包安装** | **Inno Setup 7**（Shape B 统一安装包），自动探测 AMD Ryzen AI / Intel 平台并按需条件解压对应模型资产。 |

---

## 5. 索引与检索核心流水线

1. **增量索引管线**：授权目录经 `FilePolicy` 与 USN Journal（或 `FileSystemWatcher`）变更检测进入双库队列 -> 提取正文/表格/OCR/音视频片段，按 Token 预算优先对齐句末与中文标点切块 -> `BackfillCoalescer` 对归档目录与超大文件分段聚合去噪 -> 多模态嵌入或后台游标回填（提示词去重） -> 原子写入 `index.sqlite` / `code.sqlite`，文件级增删改自动追加 `.vecbin.delta`，后台空闲周期执行 30 分钟冷却门控下的增量压实/过期自愈与大库 `.vecbin` v4 流式刷新，并同步截断 WAL。
2. **混合检索与排序管线**：`PathSearchIndex` 过滤目录作用域并直接合成匹配文件夹条目 -> `FindWords` 经有界 Top-K CTE 查询 `fts(name,body,seg)`（Latin Porter 词干 + jieba 中文 BM25）且合并文件名通道 -> 交互式向量生成后通过 `SemanticCompactAnn`（1,024 样本动态正态校准阈值）召回相似片段 -> 对同条目的多语义子通道（如 `semantic:body` 与 `semantic:notes`）按主命中+封顶加成去重计分，结合关键词与文件名权重执行 RRF 融合并按需回表水合片段摘要。

---

## 6. 安装、构建与使用指南

### 终端用户安装包（v1.5.12 Shape B）

仓库 `releases/` 目录提供预编译完整安装包 [**`releases/WinSight-1.5.12-x64-setup.exe`**](releases/WinSight-1.5.12-x64-setup.exe)（默认安装路径 `C:\Program Files\WinSight`）：

* **三分卷 SHA-256 校验（源自 `WinSight-1.5.12-x64-setup.exe.sha256`）**：
  * `WinSight-1.5.12-x64-setup.exe`（`2,292,989` 字节）：`8c19203eff6b9c120f4c94ecd5be78de3134d9c948219486d93d146c1fd11107`
  * `WinSight-1.5.12-x64-setup-1.bin`（`2,097,706,752` 字节）：`fbb854a883221dc5a168481072ba244ba00cbc9cc189abc4c916650d19fd161a`
  * `WinSight-1.5.12-x64-setup-2.bin`（`990,125,915` 字节）：`538a4ec813a1f3e296347fdb4f5f71ebedc271bd03bc484fd423387195149e9a`

### 开发者环境与本地构建

1. **前置依赖**：Windows 11 x64 (Build 22000+)、.NET SDK 11.0.100 RC、Rust `stable-x86_64-pc-windows-msvc`、Inno Setup 7（可选打包）。
2. **编译原生 Rust 库**：

```powershell
cargo build --release --locked --manifest-path native/winsight-segmenter/Cargo.toml
cargo fetch --locked --manifest-path native/winsight-tokenizer/Cargo.toml
./scripts/build-native-tokenizer.ps1
```

3. **锁定还原、构建与运行回归测试**：

```powershell
# 构建桌面主程序与推理宿主（框架依赖示例，对应默认安装形态）
dotnet restore desktop/src/WinSight.App/WinSight.App.csproj -r win-x64 --locked-mode
dotnet build desktop/src/WinSight.App/WinSight.App.csproj -c Release -p:Platform=x64 -r win-x64 --no-restore
dotnet build inference/WinSight.InferenceHost/WinSight.InferenceHost.csproj -c Release -r win-x64

# 运行核心回归测试套件
dotnet run --project desktop/tests/WinSight.DesktopPolicy.Tests/WinSight.DesktopPolicy.Tests.csproj
dotnet run --project desktop/tests/WinSight.Storage.Tests/WinSight.Storage.Tests.csproj
dotnet run --project desktop/tests/WinSight.Runtime.Tests/WinSight.Runtime.Tests.csproj
dotnet run --project desktop/tests/WinSight.Indexing.Tests/WinSight.Indexing.Tests.csproj
dotnet run --project desktop/tests/WinSight.Inference.Tests/WinSight.Inference.Tests.csproj
dotnet run --project desktop/tests/WinSight.Bridge.Tests/WinSight.Bridge.Tests.csproj -- "$env:TEMP\winsight-bridge-test"
```

4. **打包发布暂存与安装包生成**：

```powershell
./scripts/Prepare-NativeRelease.ps1 -StageDirectory "D:\projects\WinSight\.dev\native-migration\release-1.5.12" -IncludePlatformModels -OcrModelDirectory "<ocr-dir>"
./scripts/Build-NativeInstaller.ps1 -StageDirectory "D:\projects\WinSight\.dev\native-migration\release-1.5.12" -Vendor all -OutputDirectory "D:\projects\WinSight\releases"
```

### 原生 CLI 常用命令

```powershell
winsight-native configure --data-dir "C:\MyData" --root "C:\Documents" `
    --host "C:\Program Files\WinSight\inference\WinSight.InferenceHost.exe" `
    --models "C:\Program Files\WinSight\models" --manifest "C:\Program Files\WinSight\inference\model-manifest.json"
winsight-native status --data-dir "C:\MyData"
winsight-native index --data-dir "C:\MyData" --root "C:\Documents"
winsight-native search --data-dir "C:\MyData" --query "2026年政府采购方案" --mode hybrid --limit 10
winsight-native backfill --data-dir "C:\MyData"
winsight-native diagnostics --data-dir "C:\MyData" --out "C:\MyData\diag.zip"
winsight-native migrate-schema6 --source "D:\WinSightIndex\index.sqlite" --target "D:\WinSightIndex\index.sqlite.schema6.staged"
```

---

## 7. 运维监控与质量门禁

* **日志、托盘降级与诊断脱敏**：GUI 向 `<data>\logs\winsight-app.log` 写入滚动日志（2 MiB × 8）；未处理异常落盘 `crash-*.txt`。`TrayIconService` 启动期或外壳重启后若遇 `Shell_NotifyIcon` 失败，自动短退避重试并转入后台恢复（无图标状态下关闭窗口自动安全退出）。导出诊断包时自动对用户名、计算机名与主目录路径做正则脱敏，不含正文与向量数据。
* **网络下载与 SSRF 防御**：可选模型组件下载默认关闭，开启后受 Windows Job Object 监管并在失败后按 `1h / 6h / 24h` 阶梯退避；自定义版本更新检查强制直连并通过 `SocketsHttpHandler.ConnectCallback` 拦截内网/环回/CGNAT 等非公网地址。
* **CI 与本地回归套件**：GitHub Actions (`.github/workflows/ci.yml`) 覆盖源码布局审计（`check-windows-source.py`）、Rust 单测、7 个交付目标构建及多套无模型测试；本地完整回归涵盖 `WinSight.DesktopPolicy.Tests`（含 `WS-TRAY-01` 与 `P1-THUMBNAIL-DISK-CACHE`）、`WinSight.Storage.Tests`（含 `PERF-01..18`、`AvxVnni` 内核校验、`P0-VACUUM-VECBIN-AND-EARLY-EMBED`、`P1-HYDRATE-TWO-STEP-FILE-ANCHORS`、`P0-SETMETA-PRESERVES-VEC-EPOCH`、`P1-PATH-SEARCH-INDEX-PARALLEL-PARITY-AND-WARMUP`、`P0-REFRESH-VECBIN-EVICTS-ACTIVE-MMAP-AND-NEVER-LIES`、`P1A-FILE-UPSERT-DELETE-APPENDS-VECBIN-DELTA`、`P1B-VECBIN-V4-COMPACT-IVF-AND-CSR-FILE-INDEX` 与 `P1-VECBIN-IDLE-MAINTENANCE-AND-ORPHAN-SWEEP`）、`WinSight.Runtime.Tests`（含 `PerfBench`、`PERF-ADLER32-AVX2-PARITY`、`PERF-HAMMING-CUTOFF-PARITY`、`P0-IDLE-BACKFILL-NO-VECBIN-REBUILD-STORM`、`P1-IDLE-MAINTENANCE-HEALS-STALE-VECBIN-AND-WARMS-CACHE` 与 `.ppt` 边界检查）、`WinSight.Inference.Tests`、`WinSight.Indexing.Tests`、`WinSight.DocumentSearch.Tests`、`WinSight.Bridge.Tests`（含混合 IPC 语义检索融合校验）、`WinSight.Pause.Tests`、`WinSight.IndexingSettlement.Tests` 与 4 套媒体合成套件（含 `png-canonical-ihdr-guard`）。

---

## 8. 许可证与开源归属

* 本项目采用 [Apache-2.0 许可证](LICENSE)。
* 模型权重与第三方依赖遵循各自原始开源协议，分发包随附声明文件 [THIRD-PARTY-NOTICES.txt](desktop/THIRD-PARTY-NOTICES.txt)。
