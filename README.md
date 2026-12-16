# WinSight（智寻）

穿透图文，直达桌面。面向 Windows 11 的纯本地多模态文件检索工具与本地智能体记忆接口。
See Through Files, Instantly. Local Multimodal Search for Windows 11 and Agents.

WinSight（智寻）基于 .NET 11、WinUI 3（Windows App SDK 2.5.1）、SQLite FTS5 与隔离式多模态推理进程构建，在零云端上传与零遥测的本地环境下，对本机文档、代码、图片及音视频片段执行关键词、向量与列表式重排联合检索，并通过模型上下文协议（MCP）桥接至本地 AI Agent。

> **当前状态（2026-12，v1.5.14 预览里程碑）**：构建于 .NET 11 RC 预览运行时（`11.0.100-rc.3.26522.148`，配置 `RollForward=LatestPatch`），`docs/native-migration/status.json` 中 `releaseApproved` 仍为 `false`。在 v1.5.12 既有架构基础上，当前版本已完成以下 Stage A–D 核心演进与端到端性能/存储/体验升级：
> 1. **Stage A–D 检索引擎、Brotli 压缩与 `.vecbin` v5 SQ4**：新增 `StorageTextCodec` 透明 Brotli（`WSBR`）压缩 `segments.excerpt` 与 `file_anchors.anchors_json`（兼容明文 UTF-8 行）；引入 `.vecbin` v5 **SQ4**（4-bit 标量量化 + 紧凑 IVF + 尾部 CSR `fileIndex`，支持 AVX-512BW / AVX-VNNI / AVX2 SIMD 内核，兼容 v1–v4）；新增 `QueryIntent` 意图分类、`DocumentVersionGrouper` 修订归并、`SearchFrecencyStore` 使用频度信号与 `Stage2Rescorer` 二阶段融合重排；`winsight-native maintain [--sq4] [--no-vacuum]` 支持单趟并行 Brotli 压缩、FTS5 `optimize`、全库 `VACUUM`（并发读锁时自动降级全量 `incremental_vacuum`）、SQ4 v5 流式重建与 `PRAGMA quick_check`（实机 `98,639` 文件、`475 万` 片段索引库压缩净省 `5.09 GiB`）。
> 2. **本地 DirectML 列表式重排与硬件资源治理**：`RerankerEngine` 支持自动发现 `reranker-v3.5-ONNX`（`Younicorn/jina-reranker-v3.5-ONNX`）与 `reranker-manifest.json`，配合 [optimize-reranker-v35.py](scripts/optimize-reranker-v35.py) 对原生 Q8 图剥离 `/lm_head/*` 投影并追加 `anchor_indices -> Gather` 导出混合 FP16 DirectML 图（精度与 FP32 基准余弦相似度 `0.9999996`，自动降级 CPU 并支持 3 分钟空闲淘汰与工作集修剪）；结合 `Stage2Rescorer`（`RerankerTopK = 12`、`750 ms` 超时门限、每候选 `160` 字符与 `640` Token 提示预算）实现稳定中英双语列表式重排。`ExecutionProviderManager` / `EpPlacementPolicy` 新增紧凑动态 Batch 阶梯 `{1,4,16,32,64}`、`HardwareTier` / `npu_quiet` 后台静音回填、`WinSight.OcrHost` P 核线程封顶、`PreviewServer` 渲染后工作集回收及 [Clean-WinSightModelCache.ps1](scripts/Clean-WinSightModelCache.ps1) 缓存清理脚本。
> 3. **WinUI 3 搜索交互、结构化表格与诊断工具链升级**：新增 `QueryTokenHelper` / `QueryBarHelper` 结构化筛选令牌解析与路径自动补全、`CitationFormatter` 引用一键格式化复制、`SpreadsheetExcerptParser` / `SpreadsheetGridBuilder` 多行表头表格网格与 Markdown/TSV 视图、`FailedFileDiagnosticsHelper` 失败原因归因与 RFC-4180 CSV 导出、`FileDragHelper` 拖拽与 `CompositionMotionHelper` / `WorkflowActionHelper` 动效动作条，同步重构 `SearchPage` / `QuickSearchWindow` / `SourcePreviewPane` / `StorageModelPage`；强化畸形/加密/扩展名伪装文档提取容错与边界测试覆盖。

---

## 1. 核心定位与交互形态

* **WinUI 3 桌面主控制台（`WinSight.App.exe`）**：`LeftCompact` 导航配合 `Ctrl+1..5` 切页保活；提供支持令牌语法与作用域补全的胶囊搜索框、可滚动类型筛选胶囊、`DocumentVersionGrouper` 修订版本折叠及下钻返回栈；右侧 `SourcePreviewPane` 集成滚动翻页、滚轮缩放、OCR 文本框选复制、结构化表格网格渲染、引文格式化复制、文件拖拽与原位诊断 CSV 导出。
* **快捷搜索浮窗（`QuickSearchWindow`）**：无边框 Acrylic 悬浮面板，在鼠标所在显示器呼出，与主窗口共享筛选令牌、版本聚合、分类折叠（`←`/`→` 展开同文件多处命中）及右侧实时预览能力（`Ctrl+C` 复制路径、`Ctrl+Shift+C` 复制摘要）。
* **原生命令行工具（`winsight-native.exe`）**：面向脚本化与自动化运维，支持配置管理、全量/增量扫描、混合检索、原位后台向量补全（`backfill`）、`retry-failed` 失败重试、Schema 5→6 无损迁移（`migrate-schema6`）、全库维护压缩升级（`maintain`）与脱敏诊断导出，默认输出结构化 JSON。
* **本地 Agent MCP 桥（`winsight-mcp.exe`）**：只读挂载本地索引，不自加载深度学习嵌入模型；当桌面主程序在线时通过本地授权命名管道（`McpSearchIpc`）提供混合语义+词法+重排检索，离线自动回退为只读词法检索；支持一键导出 Claude Desktop、Cursor、Windsurf、VS Code 等客户端配置。

---

## 2. 功能范围与技术边界

| 能力域 | 现行实现与运行边界 |
| :--- | :--- |
| **文档与代码提取** | 支持 `.docx/.doc`（段落/表格）、`.pptx/.ppt`（幻灯片/备注）、`.xlsx/.xls`（工作表/单元格）、`.odt/.rtf/.pdf/.txt/.csv/.html` 与代码文件；对加密 PDF、伪装扩展名（如 PDF/PSD/OLE2/ZIP 改名图）及 0 字节辅助 XML 执行确定性跳过或无损兜底。`NativeDocumentPages` 默认启用 `scanOnlyVisualMode`，仅对扫描/低文本 PDF 页执行 4 页微批次视觉嵌入与 32 条批量 OCR；预览支持持久化 `--preview-stdio`、PDF `MemoryRandomAccessStream` 无锁加载、`BitmapEncoder.PngEncoderId` 零重编码直通与 PowerPoint 单页 29 字节 IHDR 规范化。`.wps/.et/.dps` 暂仅支持按文件名与路径检索。 |
| **图片与 OCR** | 基于 Windows Imaging Component (WIC) 硬件解码与位精确多线程 + `Avx2` 打包的两趟双三次缩放；单 `IDAT` PNG 零拷贝单遍校验与 `Avx2` 并行 Adler-32；独立子进程 `WinSight.OcrHost` 通过共享内存（`inspect-ocr-shm`）执行 `RecBatchNum=8` / `ClsBatchNum=16` 批识别（默认封顶至 P 核线程数 `<=4`），仅保留 EXIF 白名单元数据。 |
| **音视频片段** | 16 kHz PCM 音频采样（30 秒窗 / 5 秒步进）与视频关键帧采样；支持 `<10s` 短音频静态特征补零融合对齐，AMD Ryzen AI 平台通过 XDNA 2 NPU Conformer + DirectML FP16 三级流水加速。定位为片段检索，不提供离线语音全量转录。 |
| **混合检索与重排** | 中文简繁归一化（FormKC）、`jieba-rs` 分词与 Porter 词干还原；Schema 6 统一 `fts(name,body,seg)` 配合 `SchemaFlags` 缓存、64 槽位 `wordEvidenceLru` 与有界 Top-K CTE 查询；`PathSearchIndex`（CSR 目录倒排）+ `QueryIntent` + `SearchFrecencyStore`；`.vecbin` v5 **SQ4** / v4 `mmap` 引擎结合 `CanStartEarlyEmbedForProfile`、`HammingDistanceWithCutoff` 半程剪枝、`QueryEmbeddingLruCache`、`1024` 样本 4 路批校准、两段式 `file_anchors` 回表水合（自动解码 `WSBR` Brotli）、RRF 融合与可选 `InferenceHostReranker`（`jina-reranker-v3.5-ONNX` DirectML 列表式重排，`Top-12` / `750 ms` 超时护航）。 |
| **增量与存储治理** | `index_tasks` 持久任务队列（批量事务提交、8 次失败死信封顶、确定性失败跳过）与 `IndexRunLock` 跨进程互斥；支持同卷 USN Journal 离线追赶；`StorageTextCodec` 在写入期透明对 `>= 192 B` 的 `segments.excerpt` 与 `file_anchors.anchors_json` 启用 Brotli（`WSBR`）压缩；支持 `BackfillCoalescer` 分段聚合、`StreamingVecBinWriter` 与两阶段 `RefreshVecBinAsync` 安全替换、`.vecbin.delta` 实时增量链与空闲压实自愈，以及 `maintain --sq4` 一站式存量库升级压缩。 |
| **MCP 桥与安全性** | `winsight-mcp.exe` 强制 `--pipe` 与 `--http-port` 互斥、`PRAGMA mmap_size=0`、`SafeFile` 祖先重解析点（Junction/Symlink）阻断与 `1 MiB` 请求体封顶；桌面端在线时通过命名管道（`McpSearchHost`）按 `enableMcpServer` 开关鉴权执行 `mode=hybrid` 语义融合检索，离线自动回退为只读词法检索。 |
| **运行平台** | Windows 11 x64（Build `22000` 及以上）；向量与重排推理以 DirectML GPU、AMD XDNA 2 NPU 与 CPU AVX-512BW / AVX-VNNI / AVX2 为主。 |

---

## 3. 代码结构与进程模型

```text
WinSight/
├── desktop/
│   ├── src/
│   │   ├── WinSight.App/            # WinUI 3 桌面端（令牌搜索、表格预览、引文复制、诊断导出、托盘/热键）
│   │   ├── WinSight.Bridge/         # 本地 MCP 桥接服务（winsight-mcp.exe + HostSearchClient）
│   │   ├── WinSight.Cli/            # 原生命令行工具（winsight-native.exe，含 maintain / backfill / migrate-schema6）
│   │   ├── WinSight.Core/           # 共享契约、PathAuthorization、滚动日志与 SSRF 更新检查
│   │   └── WinSight.Infrastructure/ # 存储、检索、分词互操作、提取与后台协调分部类
│   │       ├── Runtime/             # DesktopBackend、HardwareTier/ResourceBudget、BackfillCoalescer 与 McpSearchHost/Ipc
│   │       ├── Search/              # SearchService、Stage2Rescorer、InferenceHostReranker、QueryIntent 与 Frecency
│   │       ├── Storage/             # Schema 6 WAL 仓库、StorageTextCodec (Brotli)、.vecbin v5 SQ4 与 PathSearchIndex
│   │       ├── Indexing/            # USN 追赶、双库增量队列与长路径边界规范化
│   │       └── Media/               # 音视频采样、Office 互斥与共享内存 IPC 客户端
│   └── installer/                   # Inno Setup 7 Shape B 打包脚本（WinSight.iss）
├── inference/
│   ├── WinSight.InferenceHost/      # 多模态嵌入、jina-reranker-v3.5 DirectML 重排与 PDF/Office 预览宿主
│   ├── WinSight.OcrHost/            # RapidOCR 独立识别宿主
│   ├── WinSight.WinMlHost/          # 实验性 Windows ML 宿主
│   └── WinSight.FoundryHost/        # 可选硬件执行提供程序安装宿主
├── native/
│   ├── winsight-segmenter/          # jieba-rs 中文分词 Rust CDylib
│   └── winsight-tokenizer/          # HuggingFace Tokenizers Rust CDylib（支持批量编码 FFI）
└── scripts/                         # 发布打包、Reranker DirectML 图裁剪优化与模型缓存清理脚本
```

* **进程树隔离**：推理、OCR 与硬件探测子进程均绑定 `KILL_ON_JOB_CLOSE` Job Object，后台运行默认处于 `BelowNormal` 优先级，用户触发交互检索或 NPU 静音回填时动态调度资源档位；Office 自动化预览通过 PID 差集仅管理由自身拉起的无界面实例，避免误关用户文档。
* **多写防冲突**：`DesktopBackend` 按生命周期、索引、检索、设备与维护拆分职责；App、CLI 与定时维护进程共享 `IndexRunLock` 文件锁串行化写库操作。

---

## 4. 核心技术栈

版本声明锚定于 `desktop/Directory.Build.props`、`inference/Directory.Build.props` 与各项目 `packages.lock.json`。

| 层次 | 选型与实现细节 |
| :--- | :--- |
| **运行时与框架** | **.NET 11 RC (`net11.0-windows10.0.26100.0`)** + **Windows App SDK 2.5.1 (WinUI 3)**，手写零反射 MVVM，原生 Mica Alt / DesktopAcrylic 材质与 Composition 动效。 |
| **嵌入与重排模型** | **EmbeddingGemma-2 ONNX**（`d256` / `fp16-dml` / `a16w8-npu` 768 维对齐图）+ 可选 **Younicorn/jina-reranker-v3.5-ONNX**（经 [optimize-reranker-v35.py](scripts/optimize-reranker-v35.py) 剥离 `lm_head` 并导出混合 FP16 DirectML 图）；支持 `OrtIoBinding`、`shm_v1`、`dual_lane_v1`、`npu_quiet` 与 3 分钟重排会话空闲回收。 |
| **向量检索引擎** | **`.vecbin` v5（SQ4 4-bit 标量量化 + MRL-256 + 紧凑 IVF + 磁盘 CSR `fileIndex`，兼容 v1–v4）** `mmap` 零堆常驻直读（`StreamingVecBinWriter` + `RefreshVecBinAsync` + `.vecbin.delta`），配合 `Avx512BW` / `AvxVnni` / `Avx2` 预量化内积及 `HammingDistanceWithCutoff` 半程剪枝。 |
| **词法与元数据存储** | **Microsoft.Data.Sqlite 10.0.13**（WAL + `busy_timeout=5000`）+ **FTS5 Schema 6**（`fts(name,body,seg)`、`ix_segments_vec_empty_excerpt`、外置 `file_anchors` 与 `StorageTextCodec` `WSBR` Brotli 压缩列）。 |
| **原生与媒体依赖** | Rust `winsight_segmenter.dll`（jieba-rs 0.11.0）+ `winsight_tokenizer.dll`；WIC COM ABI；`Windows.Data.Pdf`；`RapidOcrNet.WinSight 4.2.0-winsight.1`。 |
| **打包安装** | **Inno Setup 7**（Shape B 统一安装包），自动探测 AMD Ryzen AI / Intel 平台并按需条件解压对应模型资产（共享 `reranker-v3.5-ONNX` 优化权重）。 |

---

## 5. 索引与检索核心流水线

1. **增量索引与存储管线**：授权目录经 `FilePolicy` 与 USN Journal（或 `FileSystemWatcher`）变更检测进入双库队列 -> 提取正文/表格/OCR/音视频片段，按 Token 预算优先对齐句末与中文标点切块 -> `BackfillCoalescer` 分段聚合或后台游标/NPU 静音回填 -> `StorageTextCodec` 自动对正文与锚点启用 Brotli（`WSBR`）压缩并原子写入 `index.sqlite` / `code.sqlite`，文件级增删改自动追加 `.vecbin.delta`，空闲期与 `maintain --sq4` 执行全库页回收与 `.vecbin` v5 SQ4 流式刷新。
2. **混合检索与列表重排管线**：`QueryTokenHelper` / `QueryIntent` 解析结构化筛选令牌与查询意图 -> `PathSearchIndex` 过滤目录作用域并合成文件夹命中 -> `FindWords` 经有界 Top-K CTE 查询 `fts(name,body,seg)` -> 交互式向量经 `SemanticCompactAnn`（`.vecbin` v5 SQ4 + 动态正态校准）召回相似片段 -> RRF 融合并按需回表解码 `WSBR` 摘要 -> `Stage2Rescorer` 结合 `SearchFrecencyStore` 与 `InferenceHostReranker`（Top-12 DirectML 列表式重排，`<= 750 ms` 预算）输出最终排序与 `DocumentVersionGrouper` 聚合结果。

---

## 6. 安装、构建与使用指南

### 终端用户安装包（v1.5.14 Shape B）

预编译安装包（`WinSight-1.5.14-x64-setup.exe` 及分卷 `.bin` 文件，默认安装路径 `C:\Program Files\WinSight`）体积较大且已从源码仓库排除（见 `.gitignore` 的 `/releases/`），可通过下方发布脚本在本地一键构建；`Prepare-NativeRelease.ps1` 会在检测到已优化的 `models/reranker-v3.5-ONNX/reranker-manifest.json`（如 `onnx/model_fp16_dml.onnx`）时自动剔除未裁剪的 718 MB `model_q8.onnx*`。

### 开发者环境与本地构建

1. **前置依赖**：Windows 11 x64 (Build 22000+)、.NET SDK 11.0.100 RC、Rust `stable-x86_64-pc-windows-msvc`、Python 3.13（可选重排模型重导出）、Inno Setup 7（可选打包）。
2. **编译原生 Rust 库**：

```powershell
cargo build --release --locked --manifest-path native/winsight-segmenter/Cargo.toml
cargo fetch --locked --manifest-path native/winsight-tokenizer/Cargo.toml
./scripts/build-native-tokenizer.ps1
```

3. **（可选）重排模型 DirectML 图裁剪与 FP16 重导出**：

```powershell
py -3.13 ./scripts/optimize-reranker-v35.py --model-dir D:\projects\WinSight\models\reranker-v3.5-ONNX
```

4. **锁定还原、构建与运行回归测试**：

```powershell
# 构建桌面主程序与推理宿主（框架依赖示例，对应默认安装形态）
dotnet restore desktop/src/WinSight.App/WinSight.App.csproj -r win-x64 --locked-mode
dotnet build desktop/src/WinSight.App/WinSight.App.csproj -c Release -p:Platform=x64 -r win-x64 --no-restore
dotnet build inference/WinSight.InferenceHost/WinSight.InferenceHost.csproj -c Release -r win-x64

# 运行核心回归测试套件
dotnet run --project desktop/tests/WinSight.DesktopPolicy.Tests/WinSight.DesktopPolicy.Tests.csproj -c Release
dotnet run --project desktop/tests/WinSight.Storage.Tests/WinSight.Storage.Tests.csproj -c Release
dotnet run --project desktop/tests/WinSight.Runtime.Tests/WinSight.Runtime.Tests.csproj -c Release
dotnet run --project desktop/tests/WinSight.Indexing.Tests/WinSight.Indexing.Tests.csproj -c Release
dotnet run --project desktop/tests/WinSight.Inference.Tests/WinSight.Inference.Tests.csproj -c Release
dotnet run --project desktop/tests/WinSight.DocumentSearch.Tests/WinSight.DocumentSearch.Tests.csproj -c Release -- "$env:TEMP\winsight-docsearch-test"
dotnet run --project desktop/tests/WinSight.Bridge.Tests/WinSight.Bridge.Tests.csproj -c Release -- "$env:TEMP\winsight-bridge-test"
```

5. **打包发布暂存与 Shape B 安装包生成**：

```powershell
./scripts/Prepare-NativeRelease.ps1 -StageDirectory "D:\projects\WinSight\.dev\native-migration\release-1.5.14" -IncludePlatformModels
./scripts/Build-NativeInstaller.ps1 -StageDirectory "D:\projects\WinSight\.dev\native-migration\release-1.5.14" -Vendor all -OutputDirectory "D:\projects\WinSight\releases"
```

### 原生 CLI 常用命令

```powershell
winsight-native configure --data-dir "C:\MyData" --root "C:\Documents" `
    --host "C:\Program Files\WinSight\inference\WinSight.InferenceHost.exe" `
    --models "C:\Program Files\WinSight\models" --manifest "C:\Program Files\WinSight\inference\model-manifest.json"
winsight-native status --data-dir "C:\MyData"
winsight-native index --data-dir "C:\MyData" --root "C:\Documents"
winsight-native search --data-dir "C:\MyData" --query "电子病历六级评审" --mode hybrid --limit 10
winsight-native backfill --data-dir "C:\MyData"
winsight-native retry-failed --data-dir "C:\MyData"
winsight-native maintain --data-dir "C:\MyData" --sq4
winsight-native diagnostics --data-dir "C:\MyData" --out "C:\MyData\diag.zip"
winsight-native migrate-schema6 --source "D:\WinSightIndex\index.sqlite" --target "D:\WinSightIndex\index.sqlite.schema6.staged"
```

---

## 7. 运维监控与质量门禁

* **日志、托盘降级与诊断脱敏**：GUI 向 `<data>\logs\winsight-app.log` 写入滚动日志（2 MiB × 8）；未处理异常落盘 `crash-*.txt`。`TrayIconService` 启动期或外壳重启后若遇 `Shell_NotifyIcon` 失败，自动短退避重试并转入后台恢复（无图标状态下关闭窗口自动安全退出）。导出诊断包时自动对用户名、计算机名与主目录路径做正则脱敏，不含正文与向量数据。
* **网络下载与 SSRF 防御**：可选模型组件下载默认关闭，开启后受 Windows Job Object 监管并在失败后按 `1h / 6h / 24h` 阶梯退避；自定义版本更新检查强制直连并通过 `SocketsHttpHandler.ConnectCallback` 拦截内网/环回/CGNAT 等非公网地址。
* **CI 与本地回归套件**：GitHub Actions (`.github/workflows/ci.yml`) 覆盖源码布局审计（`check-windows-source.py`）、Rust 单测、7 个交付目标构建及多套无模型测试；本地完整回归涵盖 `WinSight.DesktopPolicy.Tests`（含 `WS-TRAY-01`、`P1-THUMBNAIL-DISK-CACHE`、`PHASE2-SPREADSHEET-EXCERPT-PARSER`、`PHASE3-QUERY-TOKEN-AND-CITATION` 与 `PHASE4-FAILED-FILE-DIAGNOSTICS`）、`WinSight.Storage.Tests`（含 `PERF-01..18`、`STAGEA/B/C/D`、`STAGED-VECBIN-V5-SQ4-SIMD-AND-ANN-RECALL` 与 `STAGEB-BROTLI-CODEC-COMPACT-AND-CSR-PATHINDEX`）、`WinSight.Runtime.Tests`（含 `P1-BUDGET-*` 与 `P2-PREVIEW-CLIENT-IDLE-RETIREMENT`）、`WinSight.Inference.Tests`（含 `PERF-09`、`P0-02` 与 `P2-RERANKER-V35-LIVE-DIRECTML`）、`WinSight.Indexing.Tests`、`WinSight.DocumentSearch.Tests`、`WinSight.Bridge.Tests`、`WinSight.Pause.Tests`、`WinSight.IndexingSettlement.Tests` 与媒体合成套件。

---

## 8. 许可证与开源归属

* 本项目采用 [Apache-2.0 许可证](LICENSE)。
* 模型权重与第三方依赖遵循各自原始开源协议，分发包随附声明文件 [THIRD-PARTY-NOTICES.txt](desktop/THIRD-PARTY-NOTICES.txt)。
