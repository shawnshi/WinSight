# WinSight（智寻）

穿透图文，直达桌面。面向 Windows 11 的纯本地多模态文件检索工具与本地智能体记忆接口。
See Through Files, Instantly. Local Multimodal Search for Windows 11 and Agents.

WinSight（智寻）基于 .NET 11、WinUI 3（Windows App SDK 2.5.1）、SQLite FTS5 与隔离式多模态推理进程构建，在零云端上传与零遥测的本地环境下，对本机文档、代码、图片及音视频片段执行关键词、向量与列表式重排联合检索，并通过模型上下文协议（MCP）桥接至本地 AI Agent。

> **当前状态（2026-12，v1.6.1 预览里程碑）**：构建于 .NET 11 RC 预览运行时（`11.0.100-rc.3.26522.148`，配置 `RollForward=LatestPatch`），`docs/native-migration/status.json` 中 `releaseApproved` 仍为 `false`。在 v1.5.12–v1.5.17 既有架构基础上，当前版本已完成以下核心升级：
> 1. **`.lexbin` `WSLX` v2、水合缓存与检索评测（X0–X6 + 真实百万段 `perf-gate`）**：将 `LexBinIndex` 升级至 `WSLX` v2（扩展中低频词汇表、改为 `uint16` 词频、聚焦中文索引块并配套 `Fts5PorterStemmer` 与有界低 DF 拉取），结合内存倒排合取、长句选择性 OR、`prefix` 前缀扩展与增量头修补，并新增 `LexHydrationCache` 复用、`SearchStageTrace`、`RankingMetrics` 及 `winsight-native eval-ranking`。在真实 `98,632` 文件 / `4,637,293` 语义段索引库上，`perf-gate`（`hybrid` 模式）实测：单词关键词 `P50 = 5.91 ms / P95 = 19.65 ms`、多词关键词 `P50 = 2.26 ms / P95 = 86.78 ms`、长句关键词 `P50 = 29.10 ms / P95 = 101.89 ms`，长句混合 Phase 2 `P50 = 52.04 ms / P95 = 116.18 ms`。
> 2. **预览流水线持久化磁盘索引与 WIC 缩放解码（S0–S5）**：引入持久化预览磁盘缓存 O(1) 索引与文本预取（消除投机性 Office 启动），`NativeRasterPreview` / `MediaWic` 采用 WIC 硬件缩放解码直接输出目标尺寸；真实语料库 `perf-gate` 实测缩略图冷/热 `P95 = 113.34 ms / 9.23 ms`，快速预览冷/Office 冷/热 `P95 = 121.33 ms / 502.98 ms / 1.35 ms`，全流程峰值工作集 `842.3 MiB`（Private `562.8 MiB`，推理子进程峰值工作集 `577.9 MiB`）。
> 3. **Embedding / Reranker / OCR 三大模型效率与资源治理（M0–M6 + ORT 1.32.0）**：
>    * **Embedding（EmbeddingGemma-2）**：新增 SQLite 内容哈希持久化嵌入缓存与跨块去重，`BackfillCoalescer` 提前扣减 `FilePolicy.BuildStructuralContextTag`（`[{tag}] `）字符预算以消除超长重算；28→512 段独占实测吞吐由 `5.90` 升至 `10.04 segs/s`，交互查询 `25.02 ms`，WorkingSet 由 `2,584.1 MiB` 降至 `426.0 MiB`（`cosine_mean = 0.9989`）。
>    * **Reranker（jina-reranker-v3.5 DirectML）**：落地冷启动 `4.27 ms` 快速跳过、CLI 零预热退出、软裁剪会后保活、决定性混合置信门控跳过、`140` 字符居中摘要预算与归一化评分缓存；`top6 P50 = 157.23 ms`，WorkingSet 由 `2,803.1 MiB` 降至 `622.6 MiB`（Oracle Top-1 `4/4` 命中）。
>    * **OCR（`WinSight.OcrHost` 升级至 ONNX Runtime `1.32.0`）**：新增持久化 OCR 缓存、`IsClearlyBlankOrUniform` 空白预门控（`0` 误跳过）、`uprightHint` 正向快路、`MaxSideLen = 1600`、零 Skia `ArrayPool` 3×3 二值膨胀（`Dilate3x3Binary`）、关闭 CPU `MemoryPattern`/`CpuMemArena` 避免膨胀，以及 `WarmOcrHostPool` 低槽位优先分配（单页常驻主槽，30s 回收冗余副槽）。28 页 Oracle 集吞吐由 `0.603` 提升至 `1.353 pages/s`（2×6T，`CER = 0.00096`），单进程工作集收敛在 `241–256 MiB`；ORT `1.32.0` 与 `1.31.0` 配对稳态性能/内存持平（`+0.46%`）。
> 4. **Windows 目录治理、安装器合规与打包前性能门禁**：统一仓库根 [Directory.Build.props](Directory.Build.props)、单一 [global.json](global.json) 与 `.editorconfig`；[WinSightPaths.cs](desktop/src/WinSight.Core/WinSightPaths.cs) 将用户数据与可丢弃缓存分离至 `%LOCALAPPDATA%\WinSight\{Data,Cache}`；打包通过 `{app}\bin\` 接入 `PATH`、写入 `App Paths`、剥离 `bridge/` 未使用解析 DLL，支持 `-Vendor app-only` / `%PROGRAMDATA%\WinSight\Models` 解耦部署，并在 `Build-NativeInstaller.ps1` 中默认强制执行 `winsight-native perf-gate` + [Verify-PrePackagePerfGate.ps1](scripts/Verify-PrePackagePerfGate.ps1)。
> 5. **跨宿主事前内存准入、NPU 驱动基线诊断与离电 NPU 静音补齐（v1.5.17）**：
>    * **跨宿主事前内存准入与动态缩容（`CrossHostMemoryAdmission`）**：在拉起常驻 OCR/媒体宿主与冷重排前核算跨宿主常驻总账与 Windows 11 50% NPU 共享上限；余量紧张时事前触发空闲推理/预览回收，并通过 `--image-stdio --ocr-workers <1..4>` 将 OCR 池自适应收敛为单槽。
>    * **零子进程 NPU 驱动基线探针与脱敏诊断**：`HostSignals.ProbeNpuDriverDiagnostic` 只读枚举 Windows `ComputeAccelerator` PnP 设备类注册表并核验 AMD XDNA 2 推荐基线（`>= 32.0.203.311`），在 `winsight-native status`（`EngineStatus.Resources`）与 `diagnostics` 诊断包（`resource-diagnostics.json`）中透出完整硬件与内存准入快照。
>    * **离电高电量 NPU 静音增量补齐（Opt-in）与真实电量感知修复**：修复 `DesktopBackend` 默认监控路径未透传真实电池电量与省电开关的问题；在 `AppSettings` / 设置页 / CLI（`--battery-npu-quiet true|false`）新增默认关闭的 `AllowBatteryNpuQuietBackfill` 开关，仅在电量 `>= 60%`、未开省电模式、NPU Quiet 可用且内存健康时放行 `active:npu-quiet-battery`（限流微批次 `32` 段）。
> 6. **`.vecbin` v6、`.metabin`、`eval-quality`、双库联邦 MCP 与 200% DPI / UIA 治理（v1.6.0–v1.6.1）**：
>    * **`.vecbin` v6（Group-32 SQ4 + AVX2 4x SIMD + 动态 IVF）与 `.lexbin(MinDf=500)` + `.metabin`**：正式分叉 `VecBinVersionV6 = 6`（向后兼容 v1–v5），`MaintainAndUpgradeStorageAsync` 流式重建 `.vecbin` v6、`MinDf=500` `.lexbin` 并原子落盘 `SegmentMetaMmap`（`.metabin`）。在真实 `98,696` 文件 / `4,641,666` 段已升级索引库上，`v1.6.1` `perf-gate`（`hybrid` 模式，`wall = 12.5s`）实测：单词关键词 `P95 = 22.69 ms` / 混合 Phase 2 `P95 = 109.07 ms`、多词关键词 `P95 = 89.45 ms` / 混合 Phase 2 `P95 = 96.24 ms`、长句关键词 `P95 = 77.82 ms` / 混合 Phase 2 `P95 = 88.66 ms`；缩略图冷/热 `P95 = 127.35 ms / 8.93 ms`、快速预览冷/Office 冷/热 `P95 = 52.52 ms / 33.19 ms / 2.91 ms`；峰值工作集 `756.6 MiB`（Private `417.5 MiB`、`cpu/query = 148.7 ms`、推理子进程峰值工作集 `409.7 MiB` / Private `882.5 MiB`）。
>    * **检索契约修复与 420 条 `eval-quality` 基准**：新增 `QualityEvalRunner` 与 [qrels-v2.jsonl](evals/qrels-v2.jsonl)（14 类 × 30，含 44 条分级标注与 30 条拒答用例）；修复复合数字词元切分（`Stage2Rescorer` → 保留 `stage2`）、医疗/工程标准号保留（`WS/T`、`YY/T`、`ICD-10/11`、`ISO/IEC 27001`、`C++20`）、中文版本折叠豁免词（`历史版本`、`所有版本`、`all versions` 等）、`.jsonl` 等扩展名、含数字前缀编号（`WS445-2014`、`ICD10-I10`）、双语 `CamelCase` 防误判与中文 `MultiTermEntity` 分类阈值。实测契约 `448/448`（100.00%），合成集 `nDCG@10 = 1.0000`、`MRR@10 = 1.0000`、`Recall@10 = 1.0000`、`P@5 = 1.0000`、拒答 `100.0% (30)`。
>    * **双库联邦 MCP 与锚点读取（6 工具）**：`winsight-mcp.exe` 支持动态联邦挂载同级 `code.sqlite`（`scope = all | docs | code` 与 `code:` 路由 + RRF 融合），新增 `read_document_anchor`（支持 PDF/PPT 页范围、XLSX 工作表/区域、音视频时段、代码行范围，内置 `StorageTextCodec.Decode` Brotli 解码）与 `list_authorized_roots`（不暴露底层数据库路径）。
>    * **UI/DPI/A11Y 硬化**：新增 `ImeCompositionTracker`、`MarkdownNativeRenderer` 与 `WindowDpiBoundsHelper`（`PerMonitorV2` 多分辨率 200% DPI 边界钳制）；统一 8 个 XAML 视图的中文 `AutomationProperties.Name` 与 `LiveSetting="Polite"`；新增 [Verify-UiA11yAndDpi.ps1](scripts/Verify-UiA11yAndDpi.ps1)，实机 Windows UIA 树探针验证 `descendants=78, focusable=29, unlabeled=0`（注：物理 200% 显示器视觉走查与 NVDA 语音听审需在目标环境人工签收）。

---

## 1. 核心定位与交互形态

* **WinUI 3 桌面主控制台（`WinSight.App.exe`）**：`LeftCompact` 导航配合 `Ctrl+1..5` 切页保活；提供支持令牌语法与作用域补全的胶囊搜索框、可滚动类型筛选胶囊、`DocumentVersionGrouper` 修订版本折叠及下钻返回栈；右侧 `SourcePreviewPane` 集成滚动翻页、滚轮缩放、OCR 文本框选复制、结构化表格网格渲染、引文格式化复制、文件拖拽与原位诊断 CSV 导出。
* **快捷搜索浮窗（`QuickSearchWindow`）**：无边框 Acrylic 悬浮面板，在鼠标所在显示器呼出，与主窗口共享筛选令牌、版本聚合、分类折叠（`←`/`→` 展开同文件多处命中）及右侧实时预览能力（`Ctrl+C` 复制路径、`Ctrl+Shift+C` 复制摘要）。
* **原生命令行工具（`winsight-native.exe`）**：面向脚本化与自动化运维，支持配置管理、全量/增量扫描、混合检索、原位后台向量补全（`backfill`）、`retry-failed` 失败重试、Schema 5→6 无损迁移（`migrate-schema6`）、全库维护压缩升级（`maintain`）、排序质量评估（`eval-ranking`）、420 条契约与分级检索评测（`eval-quality`）、打包前只读性能/资源/缩略图门禁（`perf-gate`）与脱敏诊断导出，默认输出结构化 JSON。
* **本地 Agent MCP 桥（`winsight-mcp.exe`）**：提供 6 个只读工具（`search_files`、`read_file_context`、`read_document_anchor`、`list_authorized_roots`、`get_index_status`、`index_directory`），动态联邦挂载 `index.sqlite` 与同级 `code.sqlite`，不自加载深度学习嵌入模型；当桌面主程序在线时通过本地授权命名管道（`McpSearchIpc`）提供混合语义+词法+重排检索，离线自动回退为只读词法检索；支持一键导出 Claude Desktop、Cursor、Windsurf、VS Code 等客户端配置。

---

## 2. 功能范围与技术边界

| 能力域 | 现行实现与运行边界 |
| :--- | :--- |
| **文档与代码提取** | 支持 `.docx/.doc`（段落/表格）、`.pptx/.ppt`（幻灯片/备注）、`.xlsx/.xls`（工作表/单元格）、`.odt/.rtf/.pdf/.txt/.csv/.md/.html` 与代码文件；支持 `TryRecoverDamagedZipPackage` 损坏 ZIP 包 XML 分部抢救，并对加密 PDF、伪装扩展名（如 PDF/PSD/OLE2/ZIP 改名图）及 0 字节辅助 XML 执行确定性跳过或无损兜底。`NativeDocumentPages` 默认启用 `scanOnlyVisualMode`，仅对扫描/低文本 PDF 页执行 4 页微批次视觉嵌入与 32 条批量 OCR；预览支持持久化 `--preview-stdio`、PDF `MemoryRandomAccessStream` 无锁加载、`BitmapEncoder.PngEncoderId` 零重编码直通、PowerPoint 单页 29 字节 IHDR 规范化及 `MarkdownHtmlRenderer` / `RichDocumentPreviewService` 离线去脚本沙盒 WebView2 富文本预览。`.wps/.et/.dps` 暂仅支持按文件名与路径检索。 |
| **图片与 OCR** | 基于 Windows Imaging Component (WIC) 硬件解码、`NativeRasterPreview` 缩放直出与 `Avx2` 打包两趟双三次缩放；单 `IDAT` PNG 零拷贝单遍校验与 `Avx2` 并行 Adler-32；独立子进程 `WinSight.OcrHost`（**ONNX Runtime `1.32.0`**）通过共享内存（`inspect-ocr-shm`）执行空白预门控、`uprightHint` 正向快路、`MaxSideLen=1600`、零 Skia `ArrayPool` 3×3 膨胀与 `RecBatchNum=8` / `ClsBatchNum=16` 批识别；`WarmOcrHostPool` 采用低槽位优先调度并 30s 回收冗余副槽，仅保留 EXIF 白名单元数据。 |
| **音视频片段** | 16 kHz PCM 音频采样（30 秒窗 / 5 秒步进）与视频关键帧采样；支持 `<10s` 短音频静态特征补零融合对齐，AMD Ryzen AI 平台通过 XDNA 2 NPU Conformer + DirectML FP16 三级流水加速。定位为片段检索，不提供离线语音全量转录。 |
| **混合检索与重排** | `BmpTables` 零分配简繁大小写归一化 LUT + `CollapseCjkSpaces`、`jieba-rs` 分词与 `Fts5PorterStemmer` 词干还原；Schema 6 统一 `fts(name,body,seg)`、`LexBinIndex`（`.lexbin` `WSLX` v2 `uint16` 词频、`MinDf=500` 扩展中低频词汇表、128-doc LEB128 Block-Max WAND 合取/长句选择性 OR、`prefix` 扩展与增量头修补）+ `SegmentMetaMmap`（`.metabin`）与有界 Top-K CTE 查询；`.pathbin` 持久化目录倒排 + `QueryIntent`（自适应 `RrfK 30..55`，保护标准号、双语 `CamelCase`、域斜杠与中文 `MultiTermEntity`）+ `SearchFrecencyStore`；`.vecbin` **v6 Group-32 SQ4** / v5 SQ4 / v4 `mmap` 引擎结合真 4 路 AVX2 寄存器复用内积、动态 IVF、工作窃取并行扫描、`HammingDistanceWithCutoff` 半程剪枝、`QueryEmbeddingLruCache`、`1024` 样本 4 路批校准、非媒体查询 `0.58x` 跨模态先验、Top-12 首选多样性打包、`LexHydrationCache` 延迟回表解码 `WSBR` Brotli；`Stage2Rescorer`（`WindowSize = 100`、`RerankerTopK = 8`、`280` 字符摘要预算、`750 ms` 超时与归一化缓存、`320..512`-token DirectML 动态分桶、唯一 `FileId` 去重与离散度阻尼校准）+ `BestMatchEvaluator` 决定性跳过门控与 Phase 3 零重检直达重排（`RefineHitsWithRerankerAsync`）；`DocumentVersionGrouper` 具备 4 KiB 首尾指纹缓存（4096 条上限）、云占位符跳过与中英文版本豁免词。 |
| **增量与存储治理** | `index_tasks` 持久任务队列（批量事务提交、8 次失败死信封顶、确定性失败跳过）与 `IndexRunLock` 跨进程互斥；支持同卷 USN Journal 离线追赶；`StorageTextCodec` 在写入期透明对 `>= 192 B` 的 `segments.excerpt` 与 `file_anchors.anchors_json` 启用 Brotli（`WSBR`）压缩；支持 `BackfillCoalescer` 分段聚合、`StreamingVecBinWriter` 与两阶段 `RefreshVecBinAsync` 安全替换、`.vecbin.delta` 实时增量链与空闲压实自愈、`.pathbin` / `.lexbin`（`lex_epoch` 增量合并、空闲维护重建与孤儿清理）、`.metabin` 原子构建及 `maintain --sq4` 一站式存量库升级压缩（自动升至 `.vecbin` v6 + `.lexbin MinDf=500` + `.metabin`）。 |
| **MCP 桥与安全性** | `winsight-mcp.exe` 提供 6 个只读工具，强制 `--pipe` 与 `--http-port` 互斥、`PRAGMA mmap_size=0`、`SafeFile` 祖先重解析点（Junction/Symlink）阻断与 `1 MiB` 请求体封顶；动态联邦挂载同级 `code.sqlite` 并支持 `read_document_anchor`（Brotli 解码 `file_anchors`/`excerpt`）与 `list_authorized_roots`（隐藏数据库物理路径）；桌面端在线时通过命名管道（`McpSearchHost`）按 `enableMcpServer` 开关鉴权执行 `mode=hybrid` 语义融合检索，离线自动回退为只读词法检索。 |
| **运行平台** | Windows 11 x64（Build `22000` 及以上）；向量与重排推理以 DirectML GPU、AMD XDNA 2 NPU 与 CPU AVX-512BW / AVX-VNNI / AVX2 为主。 |

---

## 3. 代码结构与进程模型

```text
WinSight/
├── desktop/
│   ├── src/
│   │   ├── WinSight.App/            # WinUI 3 桌面端（令牌搜索、IME 跟踪、原生 Markdown/HTML 预览、200% DPI 钳制、引文/诊断导出）
│   │   ├── WinSight.Bridge/         # 本地 MCP 桥接服务（winsight-mcp.exe，6 工具双库联邦 + HostSearchClient）
│   │   ├── WinSight.Cli/            # 原生命令行工具（winsight-native.exe，含 maintain / perf-gate / eval-quality / backfill / migrate-schema6）
│   │   ├── WinSight.Core/           # 共享契约、WinSightPaths、PathAuthorization、滚动日志与 SSRF 更新检查
│   │   └── WinSight.Infrastructure/ # 存储、检索、分词互操作、提取与后台协调分部类
│   │       ├── Runtime/             # DesktopBackend、HardwareTier/ResourceBudget、BackfillCoalescer 与 McpSearchHost/Ipc
│   │       ├── Search/              # SearchService、Stage2Rescorer、BestMatchEvaluator、InferenceHostReranker、QueryIntent 与 Frecency
│   │       ├── Storage/             # Schema 6 WAL 仓库、StorageTextCodec (Brotli)、.vecbin v6 SQ4、.lexbin (WSLX v2)、.metabin 与 .pathbin
│   │       ├── Indexing/            # USN 追赶、双库增量队列与长路径边界规范化
│   │       └── Media/               # 音视频采样、Office 互斥与共享内存 IPC 客户端
│   └── installer/                   # Inno Setup 7 Shape B 打包脚本（WinSight.iss）
├── evals/                           # 420 条检索契约与分级评测基准集（qrels-v2.jsonl）
├── inference/
│   ├── WinSight.InferenceHost/      # 多模态嵌入、jina-reranker-v3.5 DirectML 重排与 PDF/Office 预览宿主
│   ├── WinSight.OcrHost/            # RapidOCR 独立识别宿主
│   ├── WinSight.WinMlHost/          # 实验性 Windows ML 宿主
│   └── WinSight.FoundryHost/        # 可选硬件执行提供程序安装宿主
├── native/
│   ├── winsight-segmenter/          # jieba-rs 中文分词 Rust CDylib
│   └── winsight-tokenizer/          # HuggingFace Tokenizers Rust CDylib（支持批量编码 FFI）
└── scripts/                         # 发布打包、打包前性能门禁、UIA/DPI 校验、Reranker DirectML 优化与缓存清理脚本
```

* **进程树隔离**：推理、OCR 与硬件探测子进程均绑定 `KILL_ON_JOB_CLOSE` Job Object，后台运行默认处于 `BelowNormal` 优先级，用户触发交互检索或 NPU 静音回填时动态调度资源档位；Office 自动化预览通过 PID 差集仅管理由自身拉起的无界面实例，避免误关用户文档。
* **多写防冲突**：`DesktopBackend` 按生命周期、索引、检索、设备与维护拆分职责；App、CLI 与定时维护进程共享 `IndexRunLock` 文件锁串行化写库操作。

---

## 4. 核心技术栈

版本声明锚定于仓库根目录 [Directory.Build.props](Directory.Build.props)（由 `desktop/` 与 `inference/` 共同继承）、[global.json](global.json) 与各项目 `packages.lock.json`。

| 层次 | 选型与实现细节 |
| :--- | :--- |
| **运行时与框架** | **.NET 11 RC (`net11.0-windows10.0.26100.0`)** + **Windows App SDK 2.5.1 (WinUI 3)**，手写零反射 MVVM，原生 Mica Alt / DesktopAcrylic 材质与 Composition 动效。 |
| **嵌入与重排模型** | **EmbeddingGemma-2 ONNX**（`d256` / `fp16-dml` / `a16w8-npu` 768 维对齐图）+ 可选 **Younicorn/jina-reranker-v3.5-ONNX**（经 [optimize-reranker-v35.py](scripts/optimize-reranker-v35.py) 剥离 `lm_head` 并导出混合 FP16 DirectML 图）；支持 `OrtIoBinding`、`shm_v1`、`dual_lane_v1`、`npu_quiet` 与 3 分钟重排会话空闲回收。 |
| **向量检索引擎** | **`.vecbin` v6（Group-32 SQ4 4-bit 标量量化 + MRL-256 + 动态 IVF + 磁盘 CSR `fileIndex`，兼容 v1–v5）** `mmap` 零堆常驻直读（`StreamingVecBinWriter` + `RefreshVecBinAsync` + `.vecbin.delta`），配合 `Avx512BW` / `AvxVnni` / `Avx2` 4 路寄存器复用预量化内积及 `HammingDistanceWithCutoff` 半程剪枝。 |
| **词法与元数据存储** | **Microsoft.Data.Sqlite 10.0.13**（WAL + `busy_timeout=5000`）+ **FTS5 Schema 6**（`fts(name,body,seg)`、`ix_segments_vec_empty_excerpt`、外置 `file_anchors` 与 `StorageTextCodec` `WSBR` Brotli 压缩列），配套 `.pathbin` 持久化目录倒排、`.metabin` 段元数据 `mmap` 侧边文件与 `.lexbin`（`WSLX` v2 `uint16` 词频、`MinDf=500` 与 128-doc LEB128 Block-Max WAND 侧边索引）。 |
| **原生与媒体依赖** | Rust `winsight_segmenter.dll`（jieba-rs 0.11.0）+ `winsight_tokenizer.dll`；WIC COM ABI；`Windows.Data.Pdf`；`RapidOcrNet.WinSight 4.2.0-winsight.1`（ONNX Runtime `1.32.0`）。 |
| **打包安装** | **Inno Setup 7**（Shape B 统一安装包，并支持 `-Vendor app-only` 程序增量包与 `%PROGRAMDATA%\WinSight\Models` 分离部署），自动探测 AMD Ryzen AI / Intel 平台按需条件解压模型；CLI/MCP 通过 `{app}\bin\` 接入 `PATH`，用户数据与可丢弃缓存分离至 `%LOCALAPPDATA%\WinSight\{Data,Cache}`。 |

---

## 5. 索引与检索核心流水线

1. **增量索引与存储管线**：授权目录经 `FilePolicy` 与 USN Journal（或 `FileSystemWatcher`）变更检测进入双库队列 -> 提取正文/表格/OCR/音视频片段，按 Token 预算优先对齐句末与中文标点切块 -> `BackfillCoalescer` 分段聚合或后台游标/NPU 静音回填 -> `StorageTextCodec` 自动对正文与锚点启用 Brotli（`WSBR`）压缩并原子写入 `index.sqlite` / `code.sqlite`，文件级增删改自动追加 `.vecbin.delta`，空闲期与 `maintain --sq4` 执行全库页回收、`.vecbin` v6 Group-32 SQ4 流式刷新及 `.pathbin` / `.lexbin(MinDf=500)` / `.metabin`（`lex_epoch` 增量刷新与孤儿清理）维护。
2. **混合检索与列表重排管线**：`QueryTokenHelper` / `QueryIntent`（自适应 `RrfK 30..55`）与 `BmpTables` / `CollapseCjkSpaces` 解析查询 -> `.pathbin` 过滤目录作用域并合成文件夹命中 -> `FindWords` 联合 `.lexbin`（`WSLX` v2 合取 / 选择性 OR / `prefix` 前缀扩展）与 FTS5 增量表召回词法候选 -> 交互式向量经 `SemanticCompactAnn`（`.vecbin` v6 Group-32 SQ4 4 路 AVX2 工作窃取扫描 + 动态正态校准）召回相似片段 -> RRF 融合、跨模态先验调权与 Top-12 首选多样性打包后经 `LexHydrationCache` 延迟回表解码 `WSBR` 摘要 -> `Stage2Rescorer`（`WindowSize = 100`、`RerankerTopK = 8`、`280` 字符摘要预算、`320..512`-token DirectML 动态分桶）结合 `BestMatchEvaluator` 决定性跳过门控与 Phase 3 零重检直达重排输出最终排序，并由 `DocumentVersionGrouper` 完成版本与指纹校验跨目录副本归并。

---

## 6. 安装、构建与使用指南

### 终端用户安装包（v1.6.1 Shape B）

预编译安装包（`WinSight-1.6.1-x64-amd-setup.exe` / `WinSight-1.6.1-x64-app-setup.exe` 及分卷 `.bin` 文件，默认安装路径 `C:\Program Files\WinSight`，勾选 PATH 时仅注册 `{app}\bin`）体积较大且已从源码仓库排除（见 `.gitignore` 的 `/releases/`），可通过下方发布脚本在本地一键构建；`Prepare-NativeRelease.ps1` 会在检测到已优化的 `models/reranker-v3.5-ONNX/reranker-manifest.json`（如 `onnx/model_fp16_dml.onnx`）时自动剔除未裁剪的 718 MB `model_q8.onnx*`，并移除 `bridge/` 下未使用的文档解析程序集。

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
./scripts/Prepare-NativeRelease.ps1 -StageDirectory "D:\projects\WinSight\.dev\native-migration\release-1.6.1" -IncludePlatformModels
# Build-NativeInstaller.ps1 默认在打包前自动执行 Verify-PrePackagePerfGate.ps1 门禁（输出 logs/perf-gate-report.json）；仅特殊场景可用 -SkipPerfGate 跳过
./scripts/Build-NativeInstaller.ps1 -StageDirectory "D:\projects\WinSight\.dev\native-migration\release-1.6.1" -Vendor amd -OutputDirectory "D:\projects\WinSight\releases"
# 仅构建不含模型权重的轻量程序增量安装包（需提前使用 -AppOnlyPreview 暂存）：
# ./scripts/Prepare-NativeRelease.ps1 -AppOnlyPreview -StageDirectory "D:\projects\WinSight\.dev\native-migration\release-1.6.1-app"
# ./scripts/Build-NativeInstaller.ps1 -StageDirectory "D:\projects\WinSight\.dev\native-migration\release-1.6.1-app" -Vendor app-only -OutputDirectory "D:\projects\WinSight\releases"
# 校验 8 个 XAML 视图的 PerMonitorV2、中文 UIA 名称与实机 Windows UIA 树：
# ./scripts/Verify-UiA11yAndDpi.ps1
```

### 原生 CLI 常用命令

```powershell
winsight-native configure --data-dir "C:\MyData" --root "C:\Documents" `
    --host "C:\Program Files\WinSight\inference\WinSight.InferenceHost.exe" `
    --models "C:\Program Files\WinSight\models" --manifest "C:\Program Files\WinSight\inference\model-manifest.json" `
    --battery-npu-quiet false
winsight-native status --data-dir "C:\MyData"
winsight-native index --data-dir "C:\MyData" --root "C:\Documents"
winsight-native search --data-dir "C:\MyData" --query "电子病历六级评审" --mode hybrid --limit 10
winsight-native backfill --data-dir "C:\MyData"
winsight-native retry-failed --data-dir "C:\MyData"
winsight-native maintain --data-dir "C:\MyData" --sq4
winsight-native perf-gate --data-dir "C:\MyData" --mode hybrid --out "C:\MyData\perf-gate.json"
winsight-native eval-ranking --data-dir "C:\MyData"
winsight-native eval-quality --qrels evals/qrels-v2.jsonl --synthetic --mode keyword --min-contract-pass 1.0 --min-ndcg 0.80 --min-mrr 0.80
winsight-native diagnostics --data-dir "C:\MyData" --out "C:\MyData\diag.zip"
winsight-native migrate-schema6 --source "D:\WinSightIndex\index.sqlite" --target "D:\WinSightIndex\index.sqlite.schema6.staged"
```

---

## 7. 运维监控与质量门禁

* **日志、托盘降级与诊断脱敏**：GUI 向 `<data>\logs\winsight-app.log` 写入滚动日志（2 MiB × 8）；未处理异常落盘 `crash-*.txt`。`TrayIconService` 启动期或外壳重启后若遇 `Shell_NotifyIcon` 失败，自动短退避重试并转入后台恢复（无图标状态下关闭窗口自动安全退出）。导出诊断包时自动对用户名、计算机名与主目录路径做正则脱敏，不含正文与向量数据。
* **网络下载与 SSRF 防御**：可选模型组件下载默认关闭，开启后受 Windows Job Object 监管并在失败后按 `1h / 6h / 24h` 阶梯退避；自定义版本更新检查强制直连并通过 `SocketsHttpHandler.ConnectCallback` 拦截内网/环回/CGNAT 等非公网地址。
* **CI 与本地回归套件**：GitHub Actions (`.github/workflows/ci.yml`) 覆盖源码布局审计（`check-windows-source.py`）、Rust 单测、7 个交付目标构建及多套无模型测试；打包门禁（[Verify-PrePackagePerfGate.ps1](scripts/Verify-PrePackagePerfGate.ps1) + `winsight-native perf-gate`）与无障碍门禁（[Verify-UiA11yAndDpi.ps1](scripts/Verify-UiA11yAndDpi.ps1)）分别校验检索/预览/内存延迟与 XAML/UIA 契约；本地完整回归涵盖 `WinSight.DesktopPolicy.Tests`（含 `WS-TRAY-01`、`P1-THUMBNAIL-DISK-CACHE`、`PHASE2-SPREADSHEET-EXCERPT-PARSER`、`PHASE3-QUERY-TOKEN-AND-CITATION`、`PHASE4-FAILED-FILE-DIAGNOSTICS`、`PATHS-01-DATA-AND-CACHE-CONVENTIONS`、`SINGLE-INSTANCE-01-GRACEFUL-SHUTDOWN-SIGNAL` 与 `DPI200-CLAMP-AND-A11Y-XAML-CONTRACT`）、`WinSight.Storage.Tests`（含 `PERF-01..27`、`BESTMATCH-01..06`、`STAGEA/B/C/D`、`X1..X6`、`M3`/`M4`、`STAGED-VECBIN-V5-SQ4-SIMD-AND-ANN-RECALL`、`STAGEB-BROTLI-CODEC-COMPACT-AND-CSR-PATHINDEX`、`WAVE2-RETRIEVAL-INTELLIGENCE-REGRESSIONS`、`WAVE3-SIMD-SQ4-GROUP32-LEXBIN-METABIN`、`VECBIN-V6-GROUP32-SIMD-4X-AND-IVF-ROUNDTRIP` 与 `RETRIEVAL-CONTRACT-V161-FIXES`）、`WinSight.Runtime.Tests`、`WinSight.Inference.Tests`（含 `PERF-09`、`PERF-23-RERANKER-BUCKETED-DIRECTML-PARITY`、`P0-02`、`M1`/`M2` 与 `P2-RERANKER-V35-LIVE-DIRECTML`）、`WinSight.Indexing.Tests`、`WinSight.DocumentSearch.Tests`（含 `S3`/`S4`/`M1` 预览与重排回归）、`WinSight.Image.Tests`、`WinSight.MediaIndexing.Tests`、`WinSight.NativeMedia.Tests`、`OcrOracle`、`WinSight.Bridge.Tests`（含双库联邦与 `read_document_anchor`/`list_authorized_roots` 96 项契约）、`WinSight.Pause.Tests` 与 `WinSight.IndexingSettlement.Tests`。

---

## 8. 许可证与开源归属

* 本项目采用 [Apache-2.0 许可证](LICENSE)。
* 模型权重与第三方依赖遵循各自原始开源协议，分发包随附声明文件 [THIRD-PARTY-NOTICES.txt](desktop/THIRD-PARTY-NOTICES.txt)。
