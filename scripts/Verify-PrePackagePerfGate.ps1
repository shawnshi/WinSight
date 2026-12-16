#requires -Version 7.0
<#
.SYNOPSIS
Runs the pre-packaging performance, resource consumption, and thumbnail/preview verification gate.

.DESCRIPTION
Invokes `winsight-native.exe perf-gate` against the staged (or installed) WinSight payload before
Build-NativeInstaller.ps1 compiles an installer. Measures:
  1. Single-term, multi-term, and long-sentence search P50/P95/Max latencies (Keyword + Hybrid + Phase 3 Rerank)
  2. List thumbnail extraction (cold + warm disk cache) and source preview latency (cold + warm cache)
  3. Process & child InferenceHost WorkingSet, PrivateMemory, CPU/query, and GC pressure

If no populated local WinSight index exists (e.g. clean CI build agent) or -UseSyntheticCorpus is specified,
generates an ephemeral synthetic corpus (text, Markdown, PNG image, OOXML DOCX with embedded thumbnail),
indexes it into a temporary data directory, validates perf-gate, and cleans up afterwards.
#>
[CmdletBinding()]
param(
    [string]$StageDirectory,
    [string]$AppDirectory,
    [string]$DataDirectory,
    [string]$ModelsDirectory,
    [ValidateSet('auto', 'hybrid', 'keyword')][string]$Mode = 'auto',
    [ValidateRange(1, 20)][int]$Iterations = 2,
    [ValidateRange(0, 25)][int]$PreviewSamples = 8,
    [string]$ReportPath,
    [string]$QueriesFile,
    [string]$ThresholdsFile,
    [switch]$Strict,
    [switch]$UseSyntheticCorpus
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not $AppDirectory) {
    if (-not $StageDirectory) {
        throw 'Supply -StageDirectory or -AppDirectory to locate winsight-native.exe.'
    }
    $AppDirectory = Join-Path $StageDirectory 'app'
}
$AppDirectory = [IO.Path]::GetFullPath($AppDirectory)
$cliExe = Join-Path $AppDirectory 'winsight-native.exe'
if (-not (Test-Path -LiteralPath $cliExe -PathType Leaf)) {
    throw "winsight-native.exe not found at '$cliExe'."
}

function Test-HasPopulatedModels([string]$Dir) {
    if ([string]::IsNullOrWhiteSpace($Dir) -or -not (Test-Path -LiteralPath $Dir -PathType Container)) { return $false }
    return (Test-Path -LiteralPath (Join-Path $Dir 'RyzenAI') -PathType Container) -or
           (Test-Path -LiteralPath (Join-Path $Dir 'IntelOpenVINO') -PathType Container) -or
           (Test-Path -LiteralPath (Join-Path $Dir 'reranker-v3.5-ONNX') -PathType Container) -or
           (Test-Path -LiteralPath (Join-Path $Dir 'onnx\model_q4.onnx') -PathType Leaf)
}

function Resolve-ExistingDataDir {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'WinSight\Data'),
        (Join-Path $env:LOCALAPPDATA 'WinSight\NativePreview')
    )
    foreach ($cand in $candidates) {
        $settingsFile = Join-Path $cand 'settings.json'
        if (-not (Test-Path -LiteralPath $settingsFile -PathType Leaf)) { continue }
        try {
            $cfg = Get-Content -LiteralPath $settingsFile -Raw | ConvertFrom-Json
            $idxDir = if ($cfg.indexDirectory) { [string]$cfg.indexDirectory } else { Join-Path $cand 'index' }
            if (Test-Path -LiteralPath (Join-Path $idxDir 'index.sqlite') -PathType Leaf) {
                return $cand
            }
        } catch { }
    }
    return $null
}

$synthRoot = $null
try {
    $resolvedDataDir = $null
    if ($UseSyntheticCorpus) {
        $resolvedDataDir = $null
    } elseif ($DataDirectory) {
        if (-not (Test-Path -LiteralPath $DataDirectory -PathType Container)) {
            throw "Specified -DataDirectory does not exist: $DataDirectory"
        }
        $resolvedDataDir = [IO.Path]::GetFullPath($DataDirectory)
    } else {
        $resolvedDataDir = Resolve-ExistingDataDir
    }

    if (-not $resolvedDataDir) {
        $synthRoot = Join-Path ([IO.Path]::GetTempPath()) ('winsight-perfgate-synth-' + [Guid]::NewGuid().ToString('N'))
        $synthDocs = Join-Path $synthRoot 'docs'
        $synthData = Join-Path $synthRoot 'data'
        New-Item -ItemType Directory -Path $synthDocs, $synthData -Force | Out-Null

        # Minimal valid 1x1 RGBA PNG
        $pngBytes = [Convert]::FromBase64String('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==')
        [IO.File]::WriteAllBytes((Join-Path $synthDocs 'hospital_architecture_diagram.png'), $pngBytes)
        [IO.File]::WriteAllBytes((Join-Path $synthDocs 'report_preview_sample.png'), $pngBytes)

        Set-Content -LiteralPath (Join-Path $synthDocs 'emr_level6_plan.md') -Encoding utf8 -Value @"
# 公立医院高质量发展与电子病历应用水平分级评价实施方案
电子病历 六级 医院 信息化 规划 架构 方案 report pdf
基于大模型和智能体的三甲医院临床辅助决策系统建设方案。
如何通过DRG医保支付改革优化医院运营成本与医疗质量管理。
"@
        Set-Content -LiteralPath (Join-Path $synthDocs 'hospital_architecture_review.txt') -Encoding utf8 -Value @"
hospital digital transformation clinical decision support architecture plan
design architecture review report pdf
智慧医院 评审 标准 公立医院 高质量发展 评估 医院 方案 架构
"@

        # Minimal OOXML DOCX with embedded docProps/thumbnail.png for fast-path thumbnail benchmark
        Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction SilentlyContinue
        $docxPath = Join-Path $synthDocs 'clinical_decision_report.docx'
        $zip = [IO.Compression.ZipFile]::Open($docxPath, [IO.Compression.ZipArchiveMode]::Create)
        try {
            $entries = @{
                '[Content_Types].xml' = '<?xml version="1.0" encoding="UTF-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/xml"/><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="png" ContentType="image/png"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>'
                '_rels/.rels' = '<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>'
                'word/document.xml' = '<?xml version="1.0" encoding="UTF-8"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>公立医院高质量发展与电子病历六级建设方案 architecture review report</w:t></w:r></w:p></w:body></w:document>'
            }
            foreach ($kv in $entries.GetEnumerator()) {
                $e = $zip.CreateEntry($kv.Key)
                $s = $e.Open()
                try {
                    $b = [Text.Encoding]::UTF8.GetBytes($kv.Value)
                    $s.Write($b, 0, $b.Length)
                } finally { $s.Dispose() }
            }
            $thumbEntry = $zip.CreateEntry('docProps/thumbnail.png')
            $ts = $thumbEntry.Open()
            try { $ts.Write($pngBytes, 0, $pngBytes.Length) } finally { $ts.Dispose() }
        } finally { $zip.Dispose() }

        Write-Output "[perf-gate] No populated user index found; indexing ephemeral synthetic corpus in $synthRoot"
        & $cliExe configure --data-dir $synthData --root $synthDocs *> $null
        if ($LASTEXITCODE -ne 0) { throw "Synthetic configure failed (exit $LASTEXITCODE)." }
        & $cliExe index --data-dir $synthData --root $synthDocs *> $null
        if ($LASTEXITCODE -ne 0) { throw "Synthetic index failed (exit $LASTEXITCODE)." }
        $resolvedDataDir = $synthData
    }

    $repoRoot = Split-Path $PSScriptRoot -Parent
    $resolvedModelsDir = $ModelsDirectory
    if (-not $resolvedModelsDir) {
        $modelCandidates = @(
            (Join-Path $AppDirectory 'models'),
            (Join-Path $env:ProgramData 'WinSight\Models'),
            'C:\Program Files\WinSight\models',
            (Join-Path $repoRoot 'models')
        )
        $resolvedModelsDir = $modelCandidates | Where-Object { Test-HasPopulatedModels $_ } | Select-Object -First 1
    }

    $resolvedMode = $Mode
    if ($resolvedMode -eq 'auto') {
        $hostExe = Join-Path $AppDirectory 'inference\WinSight.InferenceHost.exe'
        $hasHost = Test-Path -LiteralPath $hostExe -PathType Leaf
        $resolvedMode = if ($hasHost -and $resolvedModelsDir -and -not $UseSyntheticCorpus) { 'hybrid' } else { 'keyword' }
    }

    if (-not $ReportPath) {
        $ReportPath = if ($StageDirectory) {
            Join-Path $StageDirectory 'logs\perf-gate-report.json'
        } else {
            Join-Path ([IO.Path]::GetTempPath()) 'winsight-perf-gate-report.json'
        }
    }
    $ReportPath = [IO.Path]::GetFullPath($ReportPath)
    $reportDir = Split-Path $ReportPath -Parent
    if ($reportDir) { New-Item -ItemType Directory -Path $reportDir -Force | Out-Null }

    $cliArgs = @(
        'perf-gate',
        '--data-dir', $resolvedDataDir,
        '--app-dir', $AppDirectory,
        '--mode', $resolvedMode,
        '--iterations', "$Iterations",
        '--preview-samples', "$PreviewSamples",
        '--out', $ReportPath
    )
    if ($resolvedModelsDir -and $resolvedMode -eq 'hybrid') { $cliArgs += @('--models', $resolvedModelsDir) }
    if ($QueriesFile) { $cliArgs += @('--queries-file', $QueriesFile) }
    if ($ThresholdsFile) { $cliArgs += @('--thresholds-file', $ThresholdsFile) }
    if ($Strict) { $cliArgs += '--strict' }

    Write-Output "[perf-gate] Running: winsight-native.exe $($cliArgs -join ' ')"
    $stdoutJson = & $cliExe @cliArgs
    $gateExit = $LASTEXITCODE
    if (-not (Test-Path -LiteralPath $ReportPath -PathType Leaf)) {
        throw "perf-gate did not produce report '$ReportPath' (exit $gateExit)."
    }

    $report = Get-Content -LiteralPath $ReportPath -Raw | ConvertFrom-Json
    Write-Output ("[perf-gate] corpus: {0:N0} files, {1:N0} segments, lexbin={2}, vecbin={3}, mode={4}" -f
        $report.totalIndexedFiles, $report.totalIndexedSegments, $report.hasLexBin, $report.hasVecBin, $report.mode)
    foreach ($b in $report.queryLatency) {
        Write-Output ("  {0,-12} {1,-10} P50={2,7:F2}ms P95={3,7:F2}ms Max={4,7:F2}ms AvgHits={5}" -f
            $b.bucket, $b.phase, $b.p50Ms, $b.p95Ms, $b.maxMs, $b.avgHits)
    }
    $tp = $report.thumbnailAndPreview
    Write-Output ("  thumbnail    samples={0} extracted={1} coldP95={2}ms warmP95={3}ms" -f
        $tp.sampledFiles, $tp.thumbnailsExtracted, $tp.thumbnailColdP95Ms, $tp.thumbnailWarmP95Ms)
    Write-Output ("  preview      succeeded={0} fastColdP95={1}ms officeColdP95={2}ms warmP95={3}ms" -f
        $tp.previewsSucceeded, $tp.previewColdFastP95Ms, $tp.previewColdOfficeP95Ms, $tp.previewWarmP95Ms)
    $r = $report.resources
    Write-Output ("  resources    peakWS={0:F1}MiB peakPriv={1:F1}MiB cpu/query={2:F1}ms infPeakWS={3:F1}MiB" -f
        $r.peakWorkingSetMiB, $r.peakPrivateMemoryMiB, $r.avgCpuMsPerQuery, $r.inferencePeakWorkingSetMiB)

    if ($gateExit -ne 0 -or -not $report.passed) {
        $reason = if ($report.violations) { $report.violations -join '; ' } else { "exit code $gateExit" }
        throw "Pre-package performance gate FAILED ($reason). Report: $ReportPath"
    }

    Write-Output "[perf-gate] PASSED -> $ReportPath"
}
finally {
    if ($synthRoot -and (Test-Path -LiteralPath $synthRoot)) {
        try { [IO.Directory]::Delete($synthRoot, $true) } catch { }
    }
}
