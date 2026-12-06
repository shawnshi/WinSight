# WinSight（智寻）

穿透图文，洞见桌面；智寻于毫秒，赋能本地智能体。
See Through Files, Instantly. Local Multimodal Search for Windows and Agents.



WinSight（智寻）是一款基于 .NET 11、WinUI 3 与多模态嵌入模型的 Windows 11 原生桌面检索中枢，在零云端依赖的纯本地环境下实现跨文档、代码与截图的毫秒级图文混搜，并通过标准化模型上下文协议（MCP）无缝挂载为本地 AI Agent 的全知外部记忆。
WinSight is a Windows 11-native desktop search hub powered by .NET 11, WinUI 3, and on-device multimodal embeddings—delivering millisecond-level semantic retrieval across documents, code, and images with 100% privacy, while exposing standard Model Context Protocol (MCP) endpoints for local AI agents.



WinSight 是面向 Windows 11 的本地多模态文件检索项目，用关键词与深度语义向量联合查找本机文档、代码、图片及媒体片段。项目以 .NET 11、WinUI 3 (Windows App SDK 2.5.1)、SQLite FTS5 和独立推理隔离进程实现，不依赖远程模型 API，所有索引与向量计算完全在本地完成。



> **当前状态（2026-12）：v1.5.1 正式里程碑，运行在 .NET 11 预览运行时上。** 在 v1.1.0 全链路多模态检索与 Fluent 2 UI 重构的基础上，v1.2.0–v1.5.1 完成十五大核心升级与全链路架构安全加固：
> 1. **即点即看高清预览**：主窗口与快捷搜索 HUD 共享 32 页解码位图 LRU + 128 项热预览结果缓存、邻近页后台自动预取（`PrefetchPreview`）、PDF `MemoryRandomAccessStream` 零临时文件内存渲染及 `--preview-stdio` 崩溃单次透明重连；
> 2. **增量索引与存储紧凑治理**：`ReadFileHeadersByPathsAsync` 路径级精准查询消除小批次全表扫描、未变更文件零重解析短路、AC 电源 + 5 分钟空闲自动触发后台向量回填（`RunIdleBackfillTickAsync`）、`ix_segments_pending_vec` 覆盖部分索引加速游标回填，以及 `VACUUM` + `wal_checkpoint(TRUNCATE)` 物理回收 `.sqlite` 与 `.sqlite-wal` 磁盘空间；
> 3. **语义向量生成全链路强化**：`RyzenAI` / `IntelOpenVINO` 静态图 `>256` token 重叠滑窗（保留 16 token 提示词头、步长 192）加权池化对齐 `1..8192` token 契约、`LegacyQ4` 动态轴符号签名保障硬件 EP 持续生效、`IHostEmbeddingService` 已验证身份缓存将热态检索 IPC 往返从 3 次降至 1 次、`WindowsChildJob.SetInteractiveBoost` 交互查询动态提升至 `Normal` 优先级、`[ThreadStatic]` 静态缓冲与 `MediaAudio.FillStaticAudioWindow` 静音尾帧掩码修复消除多模态 LOH 分配与尾部失真；
> 4. **Phase 1–3 全量架构与安全加固（v1.5.0）**：收敛 ZIP/OOXML/ODF 真实解压封顶、精确收窄 `AllowUnsafeBlocks` 至 `SearchText` 调用方、`UpdateChecker` 直连防代理绕过 SSRF 拦截、`NativeLegacyOffice` IFilter STA/`TaskCompletionSource` 异步超时与代理对安全截断、`LegacyOffice` 重复 FAT/多 SST 边界防护、`RapidOcr` 顺序单核间线程策略、`DesktopBackend` 迁移/重构/压缩互斥序列化、`UiErrorGuard` 64 MiB 无锁位图预览、MCP 桥 `--pipe`/`--http-port` 互斥校验以及 Inno Setup 7 `INT_PTR`/`DWORD_PTR` 32/64 位自适应注册表 ABI 修复；
> 5. **热进程索引流水线与吞吐优化（v1.5.1）**：新增持久化 `--image-stdio` 预热图像/OCR/PDF 渲染工作进程（`WarmImageServer` + `WarmOcrHostClient`，请求上限提升至 1000、`DesktopBackend` 30 秒空闲回收）与 `StdioServer` 多模态图像流水线批量嵌入（`EmbedImageBatchPipelined`）；SQLite 引入 `AckTasksWithUpsertsAsync`/`UpsertPendingFilesAsync` 批量事务提交；文本内联嵌入上限调优至 8 段（兼容旧 64/16 段回填）、嵌入批大小与流水线通道扩容至 32、`NativeDocumentPages` 默认启用 `scanOnlyVisualMode: true`（仅对扫描/低文本 PDF 页执行 4 页微批次视觉嵌入与 32 条批量 OCR 文本嵌入，跳过富文本页冗余渲染）；`IncrementalIndexQueue` 新增 `IsDeterministicFileFailure` 跳过未变更确定性失败文件防 15 分钟对账死循环；
> 6. **Word/Excel/PPT/PDF 预览修复与诊断增强（v1.5.1）**：`NativeOfficeComGuard.AcquireInteractiveOfficeApp` 支持已打开 Office 时只读附着预览（批处理仍保持独占防冲突）；补齐 `.doc`/`.ppt`/`.xls` 与 >32 MiB PDF 源码指纹并打通 `.ppt` 交互渲染；Word 通过 `ComputeStatistics(2)` 返回真实总页数，PDF/Word/Excel 统一使用 `LoadPdfSafeAsync` 内存流加载消除 `slice.pdf` 句柄锁；非选中命中预取仅限 `.pdf`，新增 PDF 页码越界自动回退第 1 页、失败告警日志与 `HeroPreviewNotice` 诊断横幅；
> 7. **Windows Search 风格搜索界面与文件夹检索升级（v1.5.1）**：全面重构 `SearchPage` 与 `QuickSearchWindow`（`920×580`），引入胶囊搜索框、带返回栈（`CanGoBack` / `DrillIntoKind` / `GoBack`）的横向可滚动胶囊筛选条及分组下钻；将 `"folder"` 提升为一等检索实体（`SearchService` `Kind: "folder"`、`type:folder` 操作符及受控目录打开/定位/复制），在“全部”模式下零额外 RPC 合成匹配文件夹并按 `最佳匹配`、`文件夹`、`文档与 PDF`、`图片与媒体`、`代码` 分组；新增结构化文件/文件夹身份兜底信息卡、固定底栏平铺动作按钮、原生 Win11 系统分享面板（`WindowsShareService`）以及单行极简底栏配快捷键浮层。
> 8. **全链路索引、向量化与存储性能改造 S1–S5 及运行时加固（v1.5.1）**：
>    - **S1（只读隔离与覆盖计数）**：`SqliteIndexRepository` 新增只读构造模式（供 CLI `status`/`search`/`model-info` 使用，跳过恢复/任务清理写事务）；`GetSegmentVectorCountsAsync` 改用 `ix_segments_pending_vec` 与 `total - pending` 索引差值统计；`StorageModelViewModel` 按进度内存推算覆盖率并将计数反查节流至 `30s`。
>    - **S2（队列扩容与前台让路）**：新增 `ReconcileFileHeader` 用 SQL `instr()` 替代全量 `info` 解析；持久化队列上限提升至 `250,000`；`SaveBackfilledVectorsAsync` 收敛为单条 `GROUP BY file` 提升状态；后台回填感知 `activeNewFileIndexWaiting` 自动让路前台增量索引并扩大批大小（查询 `512` / 落库 `128`）。
>    - **S3（动态分桶文本推理）**：RyzenAI 新增动态 `[batch_size, sequence_length]` 文本图 `onnx/model_text_d256.onnx`（消除原静态 `s256` 在 DirectML 上的数值退化，相对 CPU FP32 余弦相似度 `1.0`），结合 `MaxBatchSize = 8` 与 `32..256` 序列分桶、批内异常单项降级防宿主退出、补齐 AMD 驱动目录发布者信任名并跳过退化 NPU 文本图（Batch=8 DirectML 实测 `14.91 seg/s` / 4.28x 加速，CPU `38.79 seg/s`）。
>    - **S4（Office 提取与表格合并）**：`<= 16 MiB` 可寻址 Office 文档改为单次 `MemoryStream` 缓冲读；`GuardPackage` 对溢出安全倍率校验通过的 `word/media/`、`xl/media/`、`ppt/media/` 免解压扫描；`ReadSheets` 将无结构化字段 Excel 普通文本行按 `800` 字符 / `16` 行合并，并限制 `FieldsFromText` 横向空白匹配（`[^\S\r\n]*`）保持结构化字段按行隔离。
>    - **S5（外置锚点表与 `mmap` 向量缓存）**：新增 `file_anchors` 外置表剥离 `files.info` 内 `_sourceAnchorsV1`（兼容只读双读、纯字段检索、`FindWords`、`CompactStorageAsync` 迁移与 `user_version=5` / MCP 桥）；引入引用计数安全的 `.vecbin` 内存映射存储（`MmapVectorStore` / `MmapLease`）、CoW 批量驱逐与 `vec_epoch` 失效校验（50,000 向量实测冷加载 `995.0 ms -> 23.7 ms`，托管堆留存 `39.52 MB -> 0.03 MB`）。
>    - **预览与安装器/FFI 配套加固**：`SourcePreviewPane` 与 `PreviewGeometry` 支持适应整页/适应宽度双模式缩放；安装器（`WinSight.iss` / `Build-NativeInstaller.ps1`）升级与卸载前置终止残留后台进程并对锁定宿主/桥二进制自动改名替换；Rust `winsight-segmenter` / `winsight-tokenizer` FFI 释放边界增加 `catch_unwind` 与 64 MiB 词典上限校验。
> 9. **AMD XDNA 2 NPU（VitisAI `target: X2`, `A16W8`）真机硬件执行与只读路径缓存暂存（v1.5.1）**：
>    - `scripts/build-ryzenai-x2-npu-assets.py` 基于 RyzenAI FP32 权重生成自包含 opset 21 `A16W8` QDQ 静态图（`model_text_s256_npu_a16w8.onnx` 146 个 MatMul、`cos >= 0.997`；三段拆分视觉图 `vision_pre_140.onnx` + `vision_trunk_140_npu_a16w8.onnx` 112/112 MatMul、`cos >= 0.996` + `vision_post_140.onnx`），配套 WinML `1.8.62.0` 预编译 `X2` `.xmodel` 磁盘缓存（`eg2_text_s256_x2`、`eg2_vis_trunk_140_x2`）；
>    - 新增 `EpPlacementPolicy` 统一图级放置策略：`auto` 模式保持 DirectML GPU 批量文本/融合 + XDNA 2 NPU 视觉主干异构并行，`npu` 模式将文本与视觉主干双路切换至 `VitisAI NPU (XDNA 2 X2 A16W8: 6128)`；
>    - `ExecutionProviderManager.ResolveVitisX2Options` 自动将 `Program Files` 含空格/只读安装路径下的 `vaip_cache` 暂存至 `%LOCALAPPDATA%\WinSight\vaip_cache_stage`，设置页（`SettingsViewModel` / `SettingsPage`）同步提供 NPU/GPU 分工说明，已通过安装态 Windows PDH（`0x00016799`）硬件占用实测；
> 10. **排除文件扩展名（`SkipTypes`）全链路修复与文档提取/存储健壮性加固（v1.5.1）**：
>    - 新增共享规则 `SkipTypesPolicy` 统一扩展名规范化并将其严格限定于文档与媒体（隔离 `code:` 代码仓库），设置页保存实时生效并在清理期间抢占让路后台回填；`SqliteIndexRepository.PurgeExcludedExtensionsAsync` 自动清除已入库受排除文件及其待办任务，取消排除后由增量协调器自动恢复索引；
>    - `OfficeDocumentExtractor` 引入 `XmlControlScrubStream` 清洗畸形控制字符与字符引用、`IsXmlContentType` 严格过滤内嵌 SVG（`image/svg+xml`）与二进制 `oleObject`、提升包解压与嵌入式媒体上限（`128 MiB` / `256 MiB`）；`SqliteIndexRepository.CompactStorageAsync` 支持并发只读连接下的 NTFS 物理文件截断、`contentless` FTS 与回填后 `.vecbin` 增量刷新；
> 11. **DirectML GPU + AMD Ryzen AI 深度硬件优化（P0-A–P2）与短音频（`<10s`）静态融合修复（v1.5.1）**：
>    - **DirectML 硬件与精度修复**：`SelectDirectMlDevice` 过滤 Microsoft Basic Render Driver（`0x1414` WARP），多模态融合图启用 `ORT_ENABLE_ALL` 并禁用 `ConstantFolding` 修复融合数值漂移；引入 `OrtIoBinding`、`EpPlacementPolicy.BucketBatchSize`（`1..32` 2 的幂次分桶）+ `ArrayPool` 零分配补齐、异构长窗 NPU 协处理开关（`WINSIGHT_AUTO_NPU_TEXT_COPROC=1`）及共享 `model_fp16.onnx_data` 的 `model_image_s144_fp16.onnx` / `model_audio_10s_fp16.onnx`（`auto` 模式单条文本 p50 `-46.6%`、图像批 `-24.3%`、音频 `-38.8%`、多模态工作集降低 `1.39 GiB`）；
>    - **短音频（`<10s`）与多 Token 融合修复**：`MediaAudio.PrepareStaticAudioFusionInputs` 按 `[250, 512]` 零填充静态特征张量并注入完整 `[2, 256000, 258881 × nValid, 258883, 1]` 序列（`0.2s–10.5s` 实测 DirectML FP16 相对 CPU FP32 余弦相似度均 `>= 0.999996`）；
>    - **OCR / 分词 / 图像预处理加速与 P2 文件锁收窄**：`WarmOcrHostClient` 与 `WinSight.OcrHost` 打通 `MemoryMappedFile`（`inspect-ocr-shm`）BGRA 零拷贝 IPC、`RecBatchNum=8` 宽分桶批识别、`ClsBatchNum=16` 与 `ORT_ENABLE_EXTENDED`（密集页 `2.02×`）；Rust 新增 `ws_tokenizer_encode_batch` 批量编码 FFI，配合位精确 `Vector<int>` SIMD 两趟双三次缩放与 3 阶段有界 `Channel` 图像流水线；P2 `ModelManifest` 按平台与设备模式收窄 `FileShare.Read` 锁定范围并清理废弃旧 BF16 `.rai` 缓存与中间产物（发布包精简 `213 MiB / 15 文件`）。
> 12. **Phase 1–2 全栈检索、索引与跨进程推理深度性能优化（v1.5.1）**：
>    - **路径倒排与检索零分配快路径**：`SearchText.Normalize` 新增 `Ascii.IsValid` 零分配快路径；新增不可变快照级 n-gram 倒排索引 `PathSearchIndex`（英文 3-gram + CJK unigram/bigram，20 万文件目录/文件名/未命中检索 `33x–55,550x` 加速）与 `SqliteIndexRepository` 只读头缓存 `headerCache`；`CalibrateCosineStats` 以 $O(N)$ IntroSelect `MedianInPlace` 替换双次排序；混合/语义查询支持 `earlyEmbedTask` 与快照读取并发重叠。
>    - **MRL-256 + 1-bit Binary `.vecbin` v3 与 SIMD 内核**：保留 SQLite `schema5` 与 768 维 `VectorContract`，为 `EmbeddingGemma-2` 自动启用 `.vecbin` v3 MRL-256 L2 归一化 Int8 前缀存储 + 完整 768-bit Binary Sign Matrix（50 万向量体积 `448 MB -> 192 MB` 压缩 **57.1%**，向下兼容 v1/v2 与 768d 增量 delta），结合 `DotInt8PreQuantized`（`Avx512BW` / 4 路 `Avx2`）、`SemanticCompactAnn`（50 万向量 P50 `3.296 ms`、内存分配 `-98.1%`）与 $O(k)$ 链表式 `MarkFileRemoved`（CoW 隔离、`batch50Files` `58.8x` 加速）。
>    - **全量索引流水线统一与 SQLite 事务批提交**：`IndexAsync` 并入并发生产-消费流水线 `ProcessPipelineBatchAsync`，引入单事务 `PreparedUpsertStatements`（`RETURNING id`）与 `UpsertFilesBatchAsync`、64-item 批提交（`EmbeddingBatchSize = 64`）与 4,096 条 SHA256 段文本去重缓存（2,000 文件 `IndexAsync` `19.46x` 加速，IPC 减少 `37x`）。
>    - **共享内存向量环（`shm_v1`）与双通道并发推理（`dual_lane_v1`）**：`InferenceHostClient` 与 `StdioServer` 通过 `Local\WinSight_VecShm_*`（2 × 1 MiB 槽位）实现向量二进制零拷贝传输（`Batch64` 吞吐达 `100.77 seg/s`，对比 Base64 JSONL 提升 `+73.4%`）；引入 `bulkChannel` / `interactiveChannel` 双通道多路复用，配合 `ExecutionProviderManager.BeginWarmCpuSlot` 后台加载及首帧预推理预热 `model_text_d256.onnx`（空闲超时自动释放），GPU 满载 `Batch64` 期间交互查询经由 `RunOnCpuDirect` 并发绕行（`B7` P50 `280.58 ms`，余弦相似度 `0.9999993`）并叠加 256 条交互式向量 LRU 缓存。
> 13. **存量 `.vecbin` v1/v2 → v3 空闲静默升级与 6 项高频解析缺陷修复（v1.5.1）**：
>    - **`.vecbin` v1/v2 → v3 零重建流式升级与空闲后台静默迁移**：新增 `CompactVectorIndex.UpgradeFileToV3` 从现有 `.vecbin` v1/v2 流式直转为 v3（MRL-256 L2 归一化 Int8 + 768-bit Binary），免重新跑深度学习推理即可收回 57.1% 向量体积并解锁 SIMD MRL 检索；`DesktopBackend.Maintenance` 空闲定时器新增 `TryUpgradeLegacyVecbinToV3Async` 与 `BackfillEmbeddingInfoIfMissingAsync`，对仅存 `profile_id` 缺失 `embedding_info` 的存量索引库在确认当前推理宿主模型为 `EmbeddingGemma-2` 且 `ProfileId` 一致后通过 `VectorEffect.None` 自动补写元数据并静默迁移至 v3；
>    - **6 项高发文件解析缺陷修复**：`MediaWic.Orientation` 兼容 EXIF `orientation=0` 等非标准标签值默认正向读取；`ContentExtractor` 前置短路 `0` 字节文件为 `skipped`（`Empty file.`）；`LegacyOffice`、`NativeLegacyOfficeTextProtocol`、`NativeMediaProcessClient` 与 `NativeLegacyOffice` 统一 `.dot`/`.pps` 与 OLE2 伪装 `.docx`/`.pptx`/`.xlsx` 规范格式映射与路由放行；`ContentExtractor.ReadPdf` 实施逐页异常隔离保留正常页文本并写入 `failed_pages`（全页损坏仍上抛）；`OfficeDocumentExtractor` 在维持 `GuardPackage` 安全门禁前置的前提下补充 Word/PPT/Excel 部件级隔离及缺失可选部件（如 `customUI.xml`、悬空工作表/幻灯片关系）ZIP 容错降级，并同步修正 `64 MiB`/`128 MiB`/`256 MiB` 上限报错文案。
> 14. **Schema 6 统一检索结构、全链路性能突破（M1–M4）、形式化不变量加固与无损迁移工具（v1.5.1）**：
>    - **Schema 6 统一 FTS5、增量向量日志与全链路性能突破（M1–M4）**：升级索引格式为 Schema 6（`user_version=6`、`winsight-native-schema6-v1`），将双路表合并为单一无内容表 `fts(name,body,seg)` 并保留对存量 Schema 5（`fts` + `fts_seg`）的只读兼容；引入 `.vecbin.delta` 增量向量段文件与独立辅助只读连接 `RefreshVecBinAsync`；`PathSearchIndex.FilterScope` 提供 $O(D)$ 目录过滤与 `AuthorizedScopeCache`、`CompactVectorIndex` 新增文件槽位链表（`GetFirstSlotForFile` / `GetNextSlot`）实现 4× SIMD 窄作用域扫描，`FindWords` 支持 `scopedFidsJson` 裁剪及 `emptyExcerptVecCache`/`anchorFlagsCache` 缓存；回填管线合入精确提示词去重（`promptVecCache`）、预取、1024 条批落库与 DirectML `<= 64` 序列分桶 + `ArrayPool`；`ExecutionProviderManager` 拆出轻量 `routeSnapshotLock` 解除 `PerformanceIdentity`/`Status` 对 `slot.Gate` 争用（实机并发交互查询延时从 `1026.6–1038.8 ms` 降至 `62.8 ms`，同期 DirectML `batch64` 为 `933.2 ms`）；预览链路合入单遍 `ExactZlibInput` + Slice-by-8 CRC32（`NativeMediaPng`/`NativePowerPoint`）、`GetFilePreviewSnapshotAsync` 有限段读取及 `RasterLruCache` 前置命中（20 核 `PerfBench` 实测：热态 4K 图像预览 `132.56 ms -> 1.16 ms` 达 **114.28×**、冷态 4K 预览 `10649.81 ms -> 435.55 ms` 达 **24.45×**，50k 向量库 `literalStrict` `46.99 ms -> 2.55 ms` **18.43×**、`keywordOnly` `945.16 ms -> 56.74 ms` **16.66×**、`hybridUnfiltered` `981.11 ms -> 62.79 ms` **15.63×**、`filtered8PctScope` `364.94 ms -> 48.12 ms` **7.58×**）；
>    - **Fluent 2 设计令牌与显式不变量形式化加固**：提取 `DesignTokens.xaml`、`TextHighlightHelper` 与 `ObservableObject`；新增 `PathAuthorization` 并统一收窄 ADS/尾点/DOS 设备路径、`IndexRebuildCoordinator` 与 `MaintenanceJobStore` 容限、USN 重入与范围防护、CAS 任务确认更新、零范数 Int8 拒绝、`UpdateChecker` 重定向/用户信息 SSRF 拦截、诊断脱敏与 `CLI` 参数边界；
>    - **无损离线 Schema 5 → Schema 6 迁移器**：新增 `SqliteIndexRepository.MigrateSchema5ToSchema6Async` 与 `winsight-native migrate-schema6 --source <ABS> --target <ABS>`，以只读不改源库方式复制并并行分词重建统一 `fts(name,body,seg)`，完整保留全部既有向量、`.vecbin` v3 指纹及元数据并通过全量对账与 `PRAGMA quick_check` 门禁（14.27 GB / 4,655,909 段 / 2,271,274 向量现网库实测 768.289 秒无损完成）。
> 15. **AMD XDNA 2 NPU 音频 Conformer、非阻塞异构 Work-Stealing 调度与 Windows 超长路径修复（v1.5.1）**：
>    - **XDNA 2 NPU A16W8 音频 Conformer 与批文本扩展**：`scripts/build-ryzenai-x2-npu-assets.py` 新增 `model_text_b4_s128_npu_a16w8.onnx`（`B=4, S=128` / `eg2_text_b4_s128_x2` 122 子图）与 `audio_encoder_10s_npu_a16w8.onnx`（剥离动态 `NonZero`/`GatherND` 尾节点、将 216 个 Conformer `Clip` 无损拆解为 `Max+Min`，WinML `1.8.62.0` 编译 `123/123` DPU 子图 `eg2_audio_10s_x2`）；`StdioServer.EmbedAudioBatchPipelined` 打通 CPU 解码 → XDNA 2 NPU Conformer → DirectML GPU FP16 融合三级流水线（实机 10s 单条 `920.63 ms -> 386.48 ms` `auto` **2.38×** / `354.64 ms` `npu` **2.60×**，8 条批处理 `7285.88 ms -> 2574.14 ms` `auto` **2.83×** / `1964.11 ms` `npu` **3.71×**，余弦 `0.9991–0.9998`）；
>    - **非阻塞后台预热与异构 Work-Stealing 收口**：`ExecutionProviderManager.BeginWarmActiveSlot` 引入非阻塞后台预热消除 `--device auto` 6–9 秒冷加载尖峰，`EpPlacementPolicy.LargestPowerOfTwoAtMost` 消除 DirectML 2 次幂零填充浪费，`WorkStealingTextQueue` 优先为 NPU 分派 `S=256` 长窗并收窄 `auto` 下 `B4x128` 适用条件（纯 `<=128` 且 `>=96` 条）及协处理门限（`longJobs >= 16 || totalJobs >= 96`）；实机热态交错 A/B 压测 `auto` 在 `batch128_mixed` 达 `36.25 seg/s`（`3531.2 ms`，较 `gpu` **+19.5%**、波动 `±0.6%`），`batch128_long` 达 `18.94 seg/s`（`6759.6 ms`，较 `npu` **+13.2%**，余弦 `>= 0.9948`）；
>    - **Windows 超长路径（`>248/260` 字符）后台监听与枚举修复**：`FilePolicy` 保留严格外部边界 `Normalize`（持续拦截 `\\.\`、`\??\`、`\\?\Volume{...}`、`\\?\GLOBALROOT\...`），新增 `NormalizeEnumeratedPath` / `TryNormalizeEnumeratedPath` 仅剥离 `FileSystemEntry.ToFullPath()` 合法 `\\?\X:\` 与 `\\?\UNC\` 扩展路径前缀，同步接入 `IncrementalIndexQueue` 与 `IndexingService`，并在 `BackgroundIndexCoordinator.RunAsync` 捕获 `ArgumentException` 防非致命路径异常终止后台监听（补齐 353 字符超长路径实盘端到端回归）。
> 采用 Inno Setup 7 标准交付统一形态 B 安装包（Shape B），自动感知 CPU 架构（`AuthenticAMD` vs `GenuineIntel`）按需条件安装。

> **预览运行时与已知限制。** 本版本构建于 .NET 11 RC（`global.json`、`desktop/global.json` 与 `inference/global.json` 锚定 `11.0.100-rc.2.26504.105` 并配置 `rollForward: latestFeature` / `allowPrerelease: true`，项目属性配置 `<RollForward>LatestPatch</RollForward>`）：在 .NET 11 正式版发布并完成升级验证之前，请按预览版使用；`docs/native-migration/status.json` 的 `releaseApproved` 仍为 `false`。
> - **规模与内存**：向量引擎支持引用计数安全的 `.vecbin` 内存映射直读（零托管堆常驻，支持 v3 MRL-256 + 768-bit Binary 与 v1/v2 向下兼容）及增量 delta 用的 64 槽位 LOH-free 分块 Int8 标量量化紧凑池（单块 49,152 B；支持 `Avx512BW` / `Avx2.MultiplyAddAdjacent` 预量化 SIMD 内积与 `vec_epoch` 写前版本隔离），`files.info` 内的结构化来源锚点拆入独立 `file_anchors` 外置表并通过按需 SQLite 主键回表水合（`HydrateSemanticHitsAsync`），配合推理宿主多模态图与辅助 CPU Fast-Lane 会话闲置自动卸载及内存压力联动回收；索引期间单文档内联嵌入上限为 8 段（兼容旧版 64/16 段 `partial` 索引回填），超长文档标为 `partial`，支持通过 `winsight-native backfill` CLI 命令、桌面端“一键后台补全向量”或 AC 空闲自动回填游标断点补齐（文本分段与回填统一 4,000 字符提示词上限）。
> - **文档格式**：`.docx/.xlsx/.pptx/.odt/.rtf/.pdf/.txt/.csv/.html` 直接抽取正文；非 UTF-8 文本会按字节结构识别 GBK/GB18030。旧版 `.doc/.xls/.ppt`（及 `.dot/.xlt/.pot/.pps`）由隔离的推理宿主进程解析：只取正文、表格单元格与幻灯片/备注文字，加密文件会被跳过并说明原因。WPS 专有格式 `.wps/.et/.dps` 暂不抽取，仅可按文件名检索。
> - **MCP 桥**：只读且不加载嵌入模型，`mode=hybrid` 与 `keyword` 同为词法检索；`index_directory` 需要先在应用的 MCP 控制台创建维护授权。强制执行 `--pipe` 与 `--http-port` 互斥校验（混用直接退出码 `2`）、`SafeFile` 祖先重解析点（Junction/Symlink）穿透阻断、句柄级修改时间复核及环回 HTTP Chunked `1 MiB` 请求体上限（超限返回 `413`）；返回的文件内容一律视为不可信数据。
> - **USN 追赶**：需要卷读取权限；无权限或日志不可用时回退到 FileSystemWatcher + 定期对账，实际状态见“存储与模型”页的 `USN` 字段。

---

## 1. 项目定位与核心特性

* **面向谁**：需要在海量本机资料、扫描件、多模态媒体和代码中快速查找内容，并精确回跳到来源片段的 Windows 用户与开发者。
* **解决什么问题**：文件名无法完全概括文档主旨，传统关键词匹配无法命中语义相近的表达或图片中的文字。WinSight 将正文提取、OCR 文字、位置单元与 768 维向量嵌入纳入统一的混合检索链路。
* **用户形态**：

  * **WinUI 3 桌面主控制台**：`LeftCompact` 紧凑导航 + `Ctrl+1..5` 全局切页且页面状态全程保活；支持胶囊搜索输入、横向可滚动胶囊类型筛选与下钻返回栈（含 `文件夹`、`文档`、`PDF`、`图片`、`代码` 等分组与 `最佳匹配` 高亮）、检索模式切换（混合/语义/关键词，纯关键词故障明确提示错误而非空列表）、结构化文件/文件夹身份兜底信息卡、文档页内翻页、`SourcePreviewPane` 滚轮缩放与 OCR 蓝框点击复制、平铺底部动作区与原生 Win11 系统分享及快捷键浮层；目录管理支持文档/代码仓库 (`code:`) 双视图与文件夹拖拽授权；存储页集成向量覆盖率进度、一键后台补全、缓存清理与数据库空闲页回收；设置页支持开关即改即存、快捷键录制器与原生 24 小时制 `TimePicker`。
  * **HUD 快捷搜索栏 (`QuickSearchWindow`)**：`920×580` 无边框圆角 Acrylic Spotlight 悬浮框，自动在鼠标所在显示器弹出；提供胶囊筛选条与下钻返回栈、全部模式下按类别自动分组折叠（支持 `←`/`→` 展开或折叠多处命中）、右侧滚动预览 + 结构化信息兜底卡与固定底栏动作按钮（打开、打开位置、复制路径、`Win11` 系统分享），`Ctrl+C` 复制完整路径、`Ctrl+Shift+C` 复制摘要，与主窗口快捷键心智完全统一。
  * **返回 JSON 的原生 CLI (`winsight-native.exe`)**：支持脚本化配置、全量/增量建库、单次检索、后台原位向量补全 (`backfill`) 与脱敏诊断。
  * **本地 Agent MCP 桥接器 (`winsight-mcp.exe`)**：随应用内置提供，支持标准 Stdio 管道与环回 HTTP，控制台支持一键导出 Claude Desktop / Cursor / Windsurf / VS Code & Pi 客户端配置并内置桥接器健康探针。
* **纯正本地与隐私承诺**：默认不全盘遍历扫描；不向任何云端上传个人文件或检索词；不包含用户行为遥测。

---

## 2. 核心功能与技术边界

|能力|当前范围与实现机制|
|-|-|
|**文档与代码提取**|支持 DOCX/DOC 段落/表格、PPTX/PPT 幻灯片/正文/备注、XLSX/XLS 工作表/单元格上下文；另有纯文本、PDF 文本、HTML 与独立代码文件索引。`NativeDocumentPages` 默认启用 `scanOnlyVisualMode: true`，仅对扫描页或低文本 PDF 页通过持久化 `--image-stdio` 热进程与 4 页微批次视觉嵌入执行渲染和 OCR 行框标定（上限 32 页/180 秒），富文本页直接走高效文本抽取；内置持久化 `--preview-stdio` 预热预览服务、双层热缓存（32 页解码位图 LRU + 128 项预览结果缓存 + 200 文件 / 150 MB 磁盘 LRU，含仅针对 `.pdf` 的邻近页预取与崩溃单次透明重连）、`LoadPdfSafeAsync` 无句柄锁内存加载及 `NativeOfficeComGuard.AcquireInteractiveOfficeApp` 已打开 Office 只读附着预览，配合 PDF 页码越界回退第 1 页与 `HeroPreviewNotice` 诊断横幅，实现 Word/Excel/PPT/PDF 即点即看高清预览与只读来源定位。|
|**图片与多模态**|基于 Windows Imaging Component (WIC) 硬件加速解码与位精确 `Vector<int>` SIMD 两趟双三次缩放（配合 `StdioServer` 3 阶段有界 `Channel` 图像流水线）；独立进程 `WinSight.OcrHost`（`ORT_ENABLE_EXTENDED`）通过 `MemoryMappedFile`（`inspect-ocr-shm`）BGRA 零拷贝共享内存接收图像并执行 `RecBatchNum=8` 宽分桶批识别与 `ClsBatchNum=16` 分类；提取 EXIF 白名单元数据，杜绝个人隐私泄露；推理侧使用 `[ThreadStatic]` / 复用静态缓冲与 `ArrayPool` 避免视觉/音频多模态大对象堆（LOH）分配。|
|**音视频片段**|原生音频 16kHz PCM 采样（30 秒窗口、5 秒步进跳跃，FFT 旋转因子预计算 + `Vector<float>` 向量化 Mel 滤波）与视频关键帧采样嵌入；AMD Ryzen AI 平台通过 `audio_encoder_10s_npu_a16w8.onnx` 与 `StdioServer.EmbedAudioBatchPipelined` 在 XDNA 2 NPU A16W8 上执行 Conformer 编码并与 DirectML GPU FP16 融合流水并行；静态融合阶段通过 `MediaAudio.PrepareStaticAudioFusionInputs` 支持 `<10s` 短音频 `[250, 512]` 补零与完整 `<|audio|>` 多 Token 对齐；定位为片段检索，不作为离线语音全量转录服务。|
|**混合检索与排序**|中文简繁归一化（FormKC）、多词中文分词召回优化、中英混排、精确编号与字段过滤；支持 `PathSearchIndex` $O(D)$ 作用域过滤与目录/文件夹倒排检索。Schema 6 默认写入统一三列无内容 `fts(name,body,seg)`（`name`/`body` 承接 porter + unicode61，`seg` 承接 jieba-rs 分词与真实 BM25 词频），同时保持对历史 Schema 5（`fts` + `fts_seg`）的只读兼容，并在二阶段混合检索中复用词法快照、`headerCache` 与 `scopedFidsJson` 过滤。热态语义检索支持 256 条交互向量 LRU 缓存、`earlyEmbedTask` 与快照并发重叠、窄作用域文件槽位链表 4× SIMD 扫描、`.vecbin.delta` 增量段读、`shm_v1` 零拷贝传输、`dual_lane_v1` 后台批量并发绕行（`routeSnapshotLock` 隔离快照锁消除 GPU 锁阻塞）及动态交互优先级提升，融合层结合文件名、目录与语义通道按位置单元执行 RRF 融合打分。|
|**增量与后台索引**|基于 SQLite 持久任务队列（`index_tasks`，Prepared 批量入队、`AckTasksWithUpsertsAsync` 批量事务提交、CAS 状态确认与 `Attempts == 8` 死信封顶）与 `index.sqlite` / `code.sqlite` 双库双队列隔离；按路径精准读取文件头（`ReadFileHeadersByPathsAsync`）、未变更文件零重解析短路、并通过 `IsDeterministicFileFailure` 在定期对账中跳过未变更的确定性失败项；按同卷分组执行单趟 NTFS USN Journal 离线追赶，无权限或日志溢出时平滑降级；四类并发预算（交互查询/新文件/历史补建/复杂解析）配合持久化 `--image-stdio` 热渲染/OCR 工作进程、时间段、AC 电源与 5 分钟空闲自动向量回填（`promptVecCache` 精确去重 + 预取）调度，支持 `VACUUM` + `wal_checkpoint(TRUNCATE)` 物理回收空闲页与 WAL 体积。|
|**命令行工具**|`configure`、`status`、`index`、`search`、`backfill`、`model-info`、`diagnostics`、`migrate-schema6`；支持绝对路径 `--data-dir` 隔离与存量 Schema 5 库离线无损迁移。|
|**平台支持**|Windows 11 x64（最低运行版本 Windows 11 21H2 Build 22000）；模型计算以 CPU (SIMD AVX2) 和 DirectML/NPU 为主。|

---

## 3. 核心架构与模块划分

```
WinSight/
├── desktop/
│   ├── src/
│   │   ├── WinSight.App/            # WinUI 3 桌面端主程序 (XAML, 8 个全汉化视图, 托盘与热键)
│   │   ├── WinSight.Bridge/         # 本地 MCP 桥 (编译输出: winsight-mcp.exe)
│   │   ├── WinSight.Cli/            # 命令行管理工具 (编译输出: winsight-native.exe)
│   │   ├── WinSight.Core/           # 核心契约、PathAuthorization、实体模型、AppLog 滚动日志、更新检查
│   │   └── WinSight.Infrastructure/ # 存储、检索、分词封装、提取、调度解耦分部类
│   │       ├── Runtime/             # DesktopBackend 拆解为 Indexing/Search/Devices/Maintenance
│   │       ├── Storage/             # Schema6 SQLite WAL 读写分离、FTS5、.vecbin v3 + delta、无损迁移与代际重建
│   │       ├── Search/              # SearchService (AVX-512BW/AVX2 Int8 点积, SemanticCompactAnn, IntroSelect 校准)
│   │       ├── Indexing/            # USN 同卷追赶、双库增量队列、死信与任务状态机
│   │       └── Media/               # 进程通信、音视频采样、Office 安全互斥策略
│   └── installer/                   # 主线安装脚本 (WinSight.iss) 与历史契约归档 (legacy/)
├── inference/
│   ├── WinSight.InferenceHost/      # 默认多模态嵌入 Worker (Windows ML 2.4.89 / ORT 1.27.1，含签名锁定 EP 加载)
│   ├── WinSight.OcrHost/            # 隔离的 RapidOCR 识别 Worker
│   ├── WinSight.WinMlHost/          # 可选实验性 Windows ML 嵌入宿主
│   └── WinSight.FoundryHost/        # 可选硬件提供程序注册管理器 (Foundry Local)
└── native/
    ├── winsight-segmenter/          # jieba-rs 中文分词 C ABI 动态库
    └── winsight-tokenizer/          # HuggingFace Tokenizers C ABI 动态库
```

* **高聚合拆解**：`DesktopBackend` 拆分为生命周期、索引管线、混合检索、硬件探测与运维调度 5 个单一职责的分部文件，消解了单文件上帝类；后台监控通过 `BackgroundIndexCoordinator` 的 `inflightOps` 与 `queueWorkGate` 保障卸载零泄漏。
* **进程树隔离与 Office 安全策略**：推理、OCR 与硬件探测子进程均绑定 Windows Job Object（`KILL_ON_JOB_CLOSE`）并默认在 `BelowNormal` 优先级下运行（用户发起交互检索时通过 `WindowsChildJob.SetInteractiveBoost` 动态提升至 `Normal` 优先级，完成后恢复），父进程退出或超时自动回收进程树；持久化 Office 预览通过 **PID 差集**仅托管其独占拉起的无界面实例（`Visible == false && openCount == 0` 才关闭），结合跨进程 `PowerPointPolicy.AutomationMutex`、发布者签名校验及无界面失效密码哨兵，不误关用户既有文档窗口。
* **并发互斥安全**：引入 `IndexRunLock` 独占文件锁，在 App、CLI 和后台定时补建/轮询任务之间建立跨进程互斥栅栏，防止 SQLite 数据库多写争用。

---

## 4. 技术栈总览

技术栈与依赖版本以 `desktop/Directory.Build.props`、`inference/Directory.Build.props`、各项目 `.csproj` 与 `packages.lock.json` 为准。

|层次|当前实现与版本选型|
|-|-|
|**运行时与 SDK**|**.NET 11 RC (`net11.0-windows10.0.26100.0`)**；桌面端、桥接器与推理宿主统一面向 Windows 11 RTM (`10.0.22000.0`) 及以上版本，构建开启 `RestorePackagesWithLockFile` 与 `<RollForward>LatestPatch</RollForward>`。|
|**桌面 UI**|**Windows App SDK 2.5.1 (WinUI 3)**；原生 Mica Alt 与 DesktopAcrylic 材质合成，手写轻量 MVVM（零反射开销）。|
|**向量嵌入模型**|**EmbeddingGemma-2 ONNX (q4 / fp16-dml / fp32-static / int8-fp32 / d256 / a16w8-npu)**；768 维单向量空间多模态对齐（`1..8192` token 契约，`RyzenAI` 采用 `EpPlacementPolicy.LargestPowerOfTwoAtMost` 零填充批调度驱动的 `model_text_d256_fp16.onnx` / `model_text_d256.onnx` 与共享 `model_fp16.onnx_data` 权重的 `model_image_s144_fp16.onnx` / `model_audio_10s_fp16.onnx`，配合 `OrtIoBinding`、`ConstantFolding` 精确禁用及 XDNA 2 `X2` `A16W8` 文本（`S=256`、`B=4×S=128`）/视觉主干/音频 Conformer（`audio_encoder_10s_npu_a16w8.onnx`）四组预编译图、`ExecutionProviderManager.BeginWarmActiveSlot` 非阻塞预热及 `vaip_cache` 只读路径暂存；跨进程通信支持 `shm_v1` 2 × 1 MiB 共享内存零拷贝环与 `dual_lane_v1` 双通道多路复用（GPU 批满载时交互查询路由至后台预热的独立 CPU Fast-Lane `model_text_d256.onnx`），静态 256 图支持重叠滑窗池化，动态轴采用符号签名持续启用硬件 EP，按平台与设备模式精确收窄 `FileShare.Read` 资产锁）。|
|**向量检索引擎**|`.vecbin` `mmap` 内存映射直读（`MmapVectorStore`/`MmapLease` 引用计数生命周期、`vec_epoch` 校验与 v3 MRL-256 + 768-bit Binary Sign Matrix 分层压缩存储，向下兼容 v1/v2）配合 64 槽位 LOH-free 分块紧凑 Int8 标量量化增量向量池（`CompactVectorIndex`，链表化 $O(k)$ 删槽、Copy-on-Write 隔离 + **`Avx512BW`/`Avx2` 预量化 Int8 内积与 `SemanticCompactAnn` 两阶段检索**、`MedianInPlace` $O(N)$ 校准及 `inflightVectorWrites`/`vectorCacheSeq` 并发事务防陈旧缓存），按需回表水合仅提取 Top-K 命中上下文。|
|**词法与倒排检索**|**Microsoft.Data.Sqlite 10.0.13** (WAL 模式，**`ReadWrite` / `ReadOnly` / 辅助只读连接及纯只读 CLI 模式隔离** + `PRAGMA busy_timeout=5000`) + **FTS5**；`file_anchors` 外置表承接结构化来源锚点（兼容历史 `_sourceAnchorsV1` 双读），Schema 6 默认写入统一无内容表 `fts(name,body,seg)`（兼容历史 Schema 5 `fts` + `fts_seg` 只读查询）。|
|**双原生分词库**|**Rust CDylib 原生库**：`winsight_segmenter.dll` (jieba-rs 0.11.0) + `winsight_tokenizer.dll` (HuggingFace tokenizers rev `3012770`，新增 `ws_tokenizer_encode_batch` 批量编码 FFI)。|
|**多媒体与图像解码**|**Windows Imaging Component (WIC COM ABI)** 硬件加速解码与方向旋转，Windows.Data.Pdf 页面矢量渲染。|
|**OCR 文字识别**|**`RapidOcrNet.WinSight 4.2.0-winsight.1`**；隔离进程加载 PaddleOCR ONNX 权重，内存完全独立。|
|**Agent MCP 桥**|**`winsight-mcp.exe`**；自研轻量 JSON-RPC 2.0 协议引擎（禁用 `PRAGMA mmap_size`），支持 Stdio 与 Bearer 令牌鉴权的环回 HTTP（1 MiB Chunked 请求体封顶），强制 `SafeFile` 祖先重解析点校验。|
|**安装与发布系统**|**Inno Setup 6/7** 标准安装包；默认安装至 Program Files（亦支持 `/CURRENTUSER` 单用户模式），开启 `ChangesEnvironment=yes` 与 `REG_EXPAND_SZ` 写入 `PATH`，卸载保留 `{localappdata}\WinSight\NativePreview` 用户数据交互确认。|

---

## 5. 业务流程与检索流水线

### 索引生成管线

1. **授权与作用域过滤**：用户在“目录管理”页或 CLI 明确添加扫描目录，应用数据目录与索引目录天然处于排除列表。
2. **增量比对与 USN 追赶**：按 NTFS 卷聚合根目录执行单趟 NTFS USN Journal 增量追赶并共享检查点；无权限或日志溢出时平滑降级为受控目录树差集比对，单文件失败累计 8 次进入终端死信（不再盲目唤醒轮询）。
3. **分块与边界自适应**：

   * 采用 **Token 估算预算切块**（英文约 4 字符/Token，中文约 1.5 字符/Token，单块上限约 ~450 Token）；
   * 优先对齐段落、换行、句末标点（`。！？；`）与逗号，解决传统空白切块导致的中文跨词截断。
4. **多模态批处理嵌入**：

   * 文本段落添加 `title: {文件名} | text: {切块}` 提示词；
   * 图像生成 280-token 视觉嵌入，PDF 页面通过 `NativeDocumentPages`（默认 `scanOnlyVisualMode: true` 跳过富文本页冗余渲染）结合持久化 `--image-stdio` 热渲染与 4 页微批次视觉嵌入 + 32 条批量 OCR 文本嵌入生成多级切块（单文档内联超 8 段时标记为 `partial` 交由游标式 `backfill` 补全）；
   * 写入前校验有限值、非零与 768 维 L2 归一化规范。
5. **持久化与代际隔离**：文档写入 `index.sqlite`，代码写入 `code.sqlite`。向量默认采用 Int8 标量量化存储（兼容读取历史 FP16 BLOB，紧凑压缩同步归并成 `.vecbin` `mmap` 缓存），结构化来源锚点落盘至外置 `file_anchors` 表，更新操作采用原子事务。

### 混合检索流水线

1. **查询分析**：解析 `type:folder`、`kind:`、`root:`、`project:`、`amount:` 等结构化过滤字段，分离拉丁词与中文词汇（`folder` 类目直接进入受控目录实体匹配，零额外文本/向量库开销）。
2. **统一全文匹配**：

   * 拉丁词与精确标识符匹配 `fts(name,body)` 通道，支持 Porter 词干还原与通配符；
   * 中文词由 `winsight_segmenter.dll` 分词后匹配 `fts(seg)` 通道（历史 Schema 5 只读库自动路由 `fts_seg`），获得真实 BM25 分值。
3. **向量语义召回**：

   * 查询经交互 LRU 缓存及 `shm_v1` / `dual_lane_v1` 生成向量后，通过 `QuantizeQuery` / `QuantizeQueryPrefix` 与 `DotInt8PreQuantized` / `DotInt8PreQuantized256`（`Avx512BW` / `Avx2` 整数乘加及二值 Hamming 初筛）计算候选片段的余弦相似度；
   * **动态误报率显著性门槛**：基于通道单元总量动态计算标准正态分位数，结合 $O(N)$ `MedianInPlace` 无偏分布校准（控制每个通道每次查询预期误报仅 ~1 条），彻底消除传统固定 $z \ge 2$ 在大语料下固定放行 2% 噪声的缺陷；样本少于 5 个时退回 $\text{cosine} \ge 0.5$ 小样本底线。
4. **RRF 倒数排名融合**：

   * 关键词通道（权重 2.0）、语义通道（权重 1.0）、文件名（权重 1.5）、目录路径（权重 0.7）按来源单元做 RRF 融合打分，取 Top-K 返回结果。

---

## 6. 部署、安装与运行指南

### 1. 终端用户安装使用

* **现成安装包直接安装**：
可以直接运行仓库中已编译打包好的完整安装包：[**`releases/WinSight-1.5.1-x64-setup.exe`**](releases/WinSight-1.5.1-x64-setup.exe)（全模态完整安装包形态 B，主安装程序 `WinSight-1.5.1-x64-setup.exe` 配合 `WinSight-1.5.1-x64-setup-1.bin`、`WinSight-1.5.1-x64-setup-2.bin` 双数据卷；跨宿主共享运行时与模型去重单存 `7,606 MiB`，安装展开 `9,444 MiB`（491 文件），经 Inno Setup 7 固态压缩后总分发体积约 2.88 GiB / 3.09 GB）。自动探测底层 CPU 芯片平台（AMD Ryzen AI vs Intel Core Ultra / OpenVINO），根据硬件环境**仅解压安装目标平台所需的最优模型与微码**，非目标平台文件完全跳过，实现真正的开箱即用且零磁盘冗余。
* **分卷校验和**：
  * 主程序：`c8721f95f9c8e6d06b121177012151b20b37224ce25ab9ee57009e973bde627d  WinSight-1.5.1-x64-setup.exe`（`2,292,994` 字节）
  * 数据卷 1：`9a667c00bf2b3b5829e18c95cbdf45e372eb1d92823d9922dec5c16f73732ad0  WinSight-1.5.1-x64-setup-1.bin`（`2,097,706,752` 字节）
  * 数据卷 2：`82f07afb3632d51c2cb547c8cf70f233628f62d50c8aecdd3f5df9333067a2d1  WinSight-1.5.1-x64-setup-2.bin`（`990,067,374` 字节）
* **标准安装路径**：双击运行安装向导，默认安装至 **`C:\Program Files\WinSight`**。
* **安装包特性与可选任务**：

  * [x] **全模态模型开箱即用**：完整内置打包 EmbeddingGemma-2 向量权重文件（含 AMD Ryzen AI 平台的 XDNA 2 `X2` `A16W8` 文本/视觉主干/音频 Conformer 图及预编译 `.xmodel` 缓存）+ 4 个 RapidOCR 文字定位与识别模型，安装即可直接体验毫秒级图文混搜与 DirectML GPU / AMD XDNA 2 NPU 异构硬件加速，无需任何额外模型下载配置；
  * [x] 注入官方高保真多分辨率图标 (`WinSight.ico`)；
  * [x] 创建桌面快捷方式（默认不勾选，保持桌面整洁）；
  * [x] 将 WinSight 命令行工具自动添加至系统 PATH（勾选后可直接在任何终端键入 `winsight-native` 或 `winsight-mcp`）；
  * [x] 智能占用防护：安装与覆盖升级前自动检测并提示优雅关闭 7 类运行中进程，杜绝文件锁死。
* **开始菜单与秒级冷启动**：快捷方式直接原生拉起 `WinSight.App.exe`，启动时间 < 300ms，无控制台黑框弹出。

* **卸载清洁度**：卸载程序自动清理注册表 Run 自启动项与 PATH 环境变量；卸载时交互弹窗友好询问是否保留个人已建立的索引数据库与设置（默认安全保留）。

### 2. 开发者环境准备与构建

1. **环境依赖**：

   * 操作系统：Windows 11 x64 (Build 22000+)；
   * .NET SDK：11.0.100 RC（参阅 `desktop/global.json` 及 `Directory.Build.props`）；
   * Rust 工具链：`stable-x86_64-pc-windows-msvc`（包含 cargo）；
   * Inno Setup 6/7：用于本地编译打包（可选）。
2. **编译原生动态库**（含 MSBuild 源哈希绑定回执）：

```powershell
cargo build --release --locked --manifest-path native/winsight-segmenter/Cargo.toml
cargo fetch --locked --manifest-path native/winsight-tokenizer/Cargo.toml
./scripts/build-native-tokenizer.ps1
```

3. **锁定恢复、构建与运行合成测试套件**（仓库采用 `WinSight.slnx` 统一组织方案，各组件与测试均为独立项目；完整 CI 矩阵见 `.github/workflows/ci.yml` 与 `scripts/Test-NativeCI.ps1`）：

```powershell
# 示例：锁定还原并构建桌面主程序与 MCP 桥接器
dotnet restore desktop/src/WinSight.App/WinSight.App.csproj -r win-x64 --locked-mode
dotnet build desktop/src/WinSight.App/WinSight.App.csproj -r win-x64 --no-restore -c Release
dotnet restore desktop/src/WinSight.Bridge/WinSight.Bridge.csproj -r win-x64 --locked-mode
dotnet build desktop/src/WinSight.Bridge/WinSight.Bridge.csproj -r win-x64 --no-restore -c Release

# 示例：运行核心合成测试套件
dotnet run --project desktop/tests/WinSight.Storage.Tests/WinSight.Storage.Tests.csproj -c Debug
dotnet run --project desktop/tests/WinSight.Runtime.Tests/WinSight.Runtime.Tests.csproj -c Debug
dotnet run --project desktop/tests/WinSight.Bridge.Tests/WinSight.Bridge.Tests.csproj -c Debug -- "$env:TEMP\winsight-bridge-test"
```

4. **打包发布暂存包**：

```powershell
# 准备完整发布目录 (包含全平台模型与固定 OCR 资产)
./scripts/Prepare-NativeRelease.ps1 -StageDirectory "D:\projects\WinSight\.dev\native-migration\release-1.5.1" -IncludePlatformModels -OcrModelDirectory "<ocr-dir>"
# 生成统一 Shape B 安装包（支持 -Vendor all|amd|intel）
./scripts/Build-NativeInstaller.ps1 -StageDirectory "D:\projects\WinSight\.dev\native-migration\release-1.5.1" -Vendor all -OutputDirectory "D:\projects\WinSight\releases"
```

### 3. 原生 CLI 使用示例

```powershell
# 1. 配置监控根目录与模型路径
winsight-native configure --data-dir "C:\MyData" --root "C:\Documents" `
    --host "C:\Program Files\WinSight\inference\WinSight.InferenceHost.exe" `
    --models "C:\Program Files\WinSight\models" --manifest "C:\Program Files\WinSight\inference\model-manifest.json"

# 2. 查看当前状态与索引指标
winsight-native status --data-dir "C:\MyData"

# 3. 执行单次索引建立
winsight-native index --data-dir "C:\MyData" --root "C:\Documents"

# 4. 执行多模态混合检索
winsight-native search --data-dir "C:\MyData" --query "2026年政府采购方案" --mode hybrid --limit 10

# 5. 对历史未嵌入文本片段执行原位向量补全（支持中断续传）
winsight-native backfill --data-dir "C:\MyData"

# 6. 导出脱敏的系统诊断包（供故障排查）
winsight-native diagnostics --data-dir "C:\MyData" --out "C:\MyData\diag.zip"

# 7. 将存量 Schema 5 索引离线无损迁移至 Schema 6（保留全部已有向量与 .vecbin）
winsight-native migrate-schema6 --source "D:\WinSightIndex\index.sqlite" --target "D:\WinSightIndex\index.sqlite.schema6.staged"
```

---

## 7. 运维、诊断与稳定性设计

* **滚动日志与崩溃自愈**：

  * GUI 进程向 `<data>\logs\winsight-app.log` 写入滚动日志（单文件 2 MiB，保留 8 个）；
  * 注册了 `AppDomain.UnhandledException` 与 `WinUI.UnhandledException` 全局捕获器，未处理崩溃独立输出为 `crash-*.txt`（保留 10 个）；
  * CLI 操作向 `winsight-cli.log` 记录执行流水。
* **脱敏诊断包一键导出**：

  * 在设置页“关于”卡片中点击“导出诊断日志包”，或通过 CLI 执行 `diagnostics`；
  * 导出的 zip 包仅包含系统环境信息、日志、设置和文件结构清单；用户名、计算机名与个人主目录路径在打包时**自动正则脱敏替换**，严禁包含任何文档全文或向量内容。
* **开机自启动与死链自纠**：

  * 设置页勾选“开机自动启动”后，写入 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`；
  * 携带 `--autostart` 参数启动时仅安静驻留托盘，手动启动始终显示主窗口；应用启动时会自动纠偏因升级或路径变化导致的自启死链。
* **网络下载防御与退避**：

  * 硬件执行提供程序（Foundry Local）的在线下载默认关闭（`installExecutionProviders = false`）；
  * 开启后下载全程挂载 Windows Job Object，超时强制终止子进程树；下载失败自动触发 **1小时 / 6小时 / 24小时 阶梯退避**，杜绝死循环消耗流量。
* **可选版本更新检查**：

  * 用户可配置私有 HTTPS JSON 规范源（`{"version":"x.y.z","url":"https://..."}`）；
  * 内置 `SocketsHttpHandler.ConnectCallback` SSRF 防御与禁用代理直连（拦截环回、私网、CGNAT、链路本地、`::/96` 与 `64:ff9b:1::/48` 等非公网地址）；点击“检查更新”仅做无痕只读拉取对比，绝不在后台静默下载或替换二进制。

---

## 8. 自动化测试与质量门禁

项目在 GitHub Actions (`.github/workflows/ci.yml`) 的每次推送与 PR 中，自动执行源码布局安全扫描（`check-windows-source.py` + Rust `winsight-tokenizer` 测试）、全部 7 个交付可执行目标的锁定 Release 构建验证，以及下列合成桌面与无模型媒体测试运行（本地全量发布前另结合 `scripts/Test-NativeCI.ps1` 与 `WinSight.NativeMedia.Tests` 覆盖共 14 套独立测试）：

1. **`WinSight.DesktopPolicy.Tests`**：验证热键语法解析、注册防冲突回滚、命令行参数解析（`--autostart`、`--data-dir`）以及设置页加速设备选项与 NPU/GPU 分工说明。
2. **`WinSight.Inference.Tests`**：验证推理子进程生命周期、BelowNormal 优先级控制、崩溃优雅重连、取消结算、`EpPlacementPolicy` 异构批分流、2 的幂次分桶（`BucketBatchSize`）与 `LargestPowerOfTwoAtMost` 零填充调度、`WorkStealingTextQueue` 长窗优先及协处理门限、`TextWindowing` 滑窗与 `ExtractWindows` 分桶签名对齐、位精确 SIMD `MediaBicubic`、`MediaAudio` SIMD 等价性、`FillStaticAudioWindow` 静态掩码、`PrepareStaticAudioFusionInputs` 短音频（`<10s`）与多 Token 静态融合对齐，以及 `PERF-07` 256 条交互查询 LRU 缓存与 `PERF-09` 实机 `shm_v1` 共享内存零拷贝 + `dual_lane_v1` 并发交互超车与 CPU-vs-DirectML FP16 余弦一致性。
3. **`WinSight.Runtime.Tests`**：验证滚动日志轮转、崩溃脱敏导出、`UpdateChecker` 重定向与用户凭据 SSRF 阻断、硬件提供程序退避与 Job 清理、开机自启纠偏、文件锁互斥、设置持久化、`MigrateIndexAsync` 序列化互斥、`SkipTypes` 文档/媒体排查范围隔离、清理与回填抢占、`PERF-12` 精确提示词去重与 `PERF-13` 单遍 PNG 校验、`InvariantRegressionCases`，以及内建四阶段性能压测驱动 `PerfBench`（`--perf-bench`）。
4. **`WinSight.Pause.Tests`**：验证索引暂停/恢复状态机、USN 日志补齐收敛、并发取消与句柄释放。
5. **`WinSight.Storage.Tests`**：验证 SQLite WAL 事务原子性与 `VACUUM` / NTFS 物理截断读锁门控、Schema 6 `fts(name,body,seg)` 与 `.vecbin` `mmap` + `.vecbin.delta` 增量持久化、`file_anchors` 双读与迁移、只读模式零写入与索引计数、64 槽位 LOH-free CoW 向量池、AVX2 预量化 Int8 点积等价性、`ReconcileFileHeader`、`FilePolicy.NormalizeEnumeratedPath` 与超过 `MAX_PATH` 真实长路径增量对账、`NeedsRebuild` 空指纹识别、死信封顶（`Attempts == 8`）与 `MIN(due_utc)` 回填调度、`InvariantRegressionCases`，以及 `PERF-01`~`PERF-14`（含 `PERF-11` Schema 6 + `.vecbin.delta`、`PERF-12` 槽位链表作用域扫描与空摘要缓存、`PERF-13` `GetFilePreviewSnapshotAsync` 边界与 `PERF-14` Schema 5→6 无损离线迁移）。
6. **`WinSight.Indexing.Tests`**：验证 Token 估算预算切块、CJK 标点自适应重叠、Unicode 代理对安全、OLE CFB/BIFF8/WordBinary 畸形边界与 Git 忽略过滤。
7. **`WinSight.IndexingSettlement.Tests`**：验证任务队列状态机、注入故障结算与持久化。
8. **`WinSight.DocumentSearch.Tests`**：验证 Office 结构化字段提取、Excel 无字段行合并与结构化字段按行隔离、Word 坐标定位、`.dot`/`.pps` 与 OLE2 伪装 OOXML 规范格式映射，以及 `Kind: "folder"` 授权目录检索边界。
9. **`WinSight.DocumentSearch.Tests --review-cases`**：验证深层复杂富媒体排版回归与 `DS01-R07`~`R10`（0 字节短路、PDF 单页坏块隔离、OOXML 缺失可选部件 ZIP 降级与 `vbaProject.bin` 宏拦截、实机 EXIF 0 方向/OLE2 `.docx` 端到端链路）。
10. **`WinSight.Bridge.Tests`**：验证 MCP 客户端 Stdio 与命名管道协议契约、`JsonValueKind.Null`/数值校验、祖先重解析点（Junction）阻断、Chunked `1 MiB` 超限拦截（`413`）及只读 `PRAGMA mmap_size=0` 隔离。
11. **无模型媒体合成套件（CI 4 项）**：`WinSight.MediaProcess.Tests`、`WinSight.MediaMetadata.Tests`、`WinSight.MediaIndexing.Tests`、`WinSight.MediaBackend.Tests`（验证独立媒体/Office 子进程启停、元数据协议及退避链路）。

---

## 9. 许可证与开源归属

* 本仓库采用 [Apache-2.0 许可证](LICENSE)。
* 模型权重及第三方依赖遵循各自开源授权，分发时自动附带第三方声明文件 [THIRD-PARTY-NOTICES.txt](desktop/THIRD-PARTY-NOTICES.txt)。

