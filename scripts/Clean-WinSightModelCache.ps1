[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [switch]$IncludeProgramFiles
)

$ErrorActionPreference = 'Stop'

$legacyRaiDirs = @('eg2_vis_140', 'eg2_aud_fuse_10s', 'eg2_text_s256', 'eg2_img_fuse_s144')
$candidates = [System.Collections.Generic.List[object]]::new()

function Add-Candidate {
    param([string]$Path, [string]$Category)
    if (-not (Test-Path -LiteralPath $Path)) { return }
    $item = Get-Item -LiteralPath $Path -Force
    $bytes = if ($item.PSIsContainer) {
        (Get-ChildItem -LiteralPath $Path -Recurse -File -Force -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum
    } else {
        $item.Length
    }
    if ($null -eq $bytes) { $bytes = 0L }
    $candidates.Add([pscustomobject]@{
        Category = $Category
        Path     = $Path
        IsDir    = $item.PSIsContainer
        Bytes    = [int64]$bytes
    })
}

$localAppData = [Environment]::GetFolderPath('LocalApplicationData')
$stageRoot = if (-not [string]::IsNullOrWhiteSpace($localAppData)) {
    Join-Path $localAppData 'WinSight\vaip_cache_stage'
} else {
    ''
}

if (-not [string]::IsNullOrWhiteSpace($stageRoot) -and (Test-Path -LiteralPath $stageRoot)) {
    Get-ChildItem -LiteralPath $stageRoot -Recurse -File -Filter '*.tmp' -ErrorAction SilentlyContinue | ForEach-Object {
        Add-Candidate -Path $_.FullName -Category 'user-stage-tmp'
    }
    foreach ($dirName in $legacyRaiDirs) {
        Add-Candidate -Path (Join-Path $stageRoot $dirName) -Category 'user-stage-legacy-rai'
    }
}

if ($IncludeProgramFiles) {
    $pfRyzen = 'C:\Program Files\WinSight\models\RyzenAI'
    $pfOnnx = Join-Path $pfRyzen 'onnx'
    $pfCache = Join-Path $pfRyzen 'vaip_cache'
    if (Test-Path -LiteralPath $pfOnnx) {
        Get-ChildItem -LiteralPath $pfOnnx -File -Filter '*.tmp' -ErrorAction SilentlyContinue | ForEach-Object {
            Add-Candidate -Path $_.FullName -Category 'program-files-onnx-tmp'
        }
    }
    if (Test-Path -LiteralPath $pfCache) {
        Get-ChildItem -LiteralPath $pfCache -Recurse -File -Filter '*.tmp' -ErrorAction SilentlyContinue | ForEach-Object {
            Add-Candidate -Path $_.FullName -Category 'program-files-cache-tmp'
        }
        foreach ($dirName in $legacyRaiDirs) {
            Add-Candidate -Path (Join-Path $pfCache $dirName) -Category 'program-files-legacy-rai'
        }
    }
}

if ($candidates.Count -eq 0) {
    Write-Output 'No redundant WinSight model cache or temp artifacts found in selected scope.'
    return
}

[int64]$totalBytes = 0
foreach ($c in $candidates) {
    $totalBytes += $c.Bytes
    $mb = [math]::Round($c.Bytes / 1MB, 2)
    $actionText = if ($c.IsDir) { 'Remove directory' } else { 'Remove file' }
    if ($PSCmdlet.ShouldProcess($c.Path, "$actionText ($($c.Category), $mb MB)")) {
        try {
            if ($c.IsDir) {
                Remove-Item -LiteralPath $c.Path -Recurse -Force -ErrorAction Stop
            } else {
                Remove-Item -LiteralPath $c.Path -Force -ErrorAction Stop
            }
            Write-Output ("REMOVED [{0}] {1} ({2:N2} MB)" -f $c.Category, $c.Path, $mb)
        }
        catch {
            Write-Warning ("FAILED  [{0}] {1}: {2}" -f $c.Category, $c.Path, $_.Exception.Message)
        }
    } else {
        Write-Output ("PREVIEW [{0}] {1} ({2:N2} MB)" -f $c.Category, $c.Path, $mb)
    }
}

$totalMb = [math]::Round($totalBytes / 1MB, 2)
Write-Output ("SUMMARY count={0} total_mb={1:N2} include_program_files={2}" -f $candidates.Count, $totalMb, [bool]$IncludeProgramFiles)
