#requires -Version 7.0
<#
.SYNOPSIS
Builds the per-machine WinSight installers (one per CPU vendor) from a staged payload (see Prepare-NativeRelease.ps1).

.DESCRIPTION
Canonical mainline installer builder for WinSight.
Uses desktop/installer/WinSight.iss: each installer requires elevation and installs into
C:\Program Files\WinSight ({autopf64}) with direct Exe shortcuts, optional PATH task, full process
termination handling, and uninstallation cleanup.
One installer is produced per CPU vendor (-Vendor amd, intel): WinSight-<version>-x64-<vendor>-setup.exe
carries the common payload plus only that vendor's model directory (models\RyzenAI or
models\IntelOpenVINO), and refuses to run on the other vendor's CPU.
The payload uses one shared private .NET runtime (app\runtime) for every host. The [Files] list is
generated per file and content-identical files are stored once. [InstallDelete] removes the per-host
.NET runtime copies left behind by earlier self-contained releases when upgrading in place.
The product version comes from desktop/Directory.Build.props.
Optional Authenticode signing runs Sign-NativeArtifacts.ps1 on the payload binaries first and then
signs each installer executable through an Inno Setup "SignTool" definition.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$StageDirectory,
    [ValidateSet('all', 'amd', 'intel', 'app-only')][string[]]$Vendor = @('all'),
    [ValidateSet('AppDir', 'ProgramData')][string]$ModelsDestination = 'AppDir',
    [string]$OutputDirectory,
    [string]$CompilerPath,
    [string]$CertificateThumbprint,
    [string]$PfxPath,
    [switch]$RequireSigned,
    [string]$TimestampUrl = 'https://timestamp.digicert.com',
    [switch]$SkipPerfGate,
    [string]$PerfGateDataDirectory,
    [ValidateSet('auto', 'hybrid', 'keyword')][string]$PerfGateMode = 'auto'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($TimestampUrl -notmatch '^https://[^\s"'']+$') { throw 'TimestampUrl must be an https:// RFC 3161 URL without spaces or quotes.' }
if (-not $CertificateThumbprint -and -not $PfxPath) {
    if ($env:WINSIGHT_SIGN_THUMBPRINT) { $CertificateThumbprint = $env:WINSIGHT_SIGN_THUMBPRINT }
    elseif ($env:WINSIGHT_SIGN_PFX) { $PfxPath = $env:WINSIGHT_SIGN_PFX }
}
$signing = [bool]($CertificateThumbprint -or $PfxPath)
if ($RequireSigned -and -not $signing) {
    throw 'Authenticode signing is required (-RequireSigned), but neither -CertificateThumbprint/-PfxPath nor WINSIGHT_SIGN_THUMBPRINT/WINSIGHT_SIGN_PFX was provided.'
}
if ($signing) {
    if ($CertificateThumbprint -and $CertificateThumbprint -notmatch '^[0-9A-Fa-f]{40}$') { throw 'CertificateThumbprint must be a 40-character hex SHA-1 thumbprint.' }
    if ($PfxPath -and -not (Test-Path -LiteralPath $PfxPath -PathType Leaf)) { throw "PFX not found: $PfxPath" }
}
$root = Split-Path $PSScriptRoot -Parent
$Vendor = @($Vendor | Sort-Object -Unique)

$payload = Join-Path $StageDirectory 'app'
$allRequired = @(
    'WinSight.App.exe',
    'winsight-native.exe',
    'bridge\winsight-mcp.exe',
    'inference\WinSight.InferenceHost.exe',
    'inference\ocr\WinSight.OcrHost.exe'
)
foreach ($required in $allRequired) {
    if (-not (Test-Path -LiteralPath (Join-Path $payload $required) -PathType Leaf)) {
        throw "Payload is incomplete, missing required host: $required"
    }
}
if (-not (Get-ChildItem -LiteralPath $payload -Recurse -Filter winsight_segmenter.dll -File)) {
    throw 'Payload lacks winsight_segmenter.dll; indexing would fail at run time.'
}
$runtimeDir = Join-Path $payload 'runtime'
if (-not (Test-Path -LiteralPath (Join-Path $runtimeDir 'host\fxr') -PathType Container) -or
    -not (Get-ChildItem -LiteralPath (Join-Path $runtimeDir 'host\fxr') -Recurse -Filter hostfxr.dll -File) -or
    -not (Get-ChildItem -LiteralPath (Join-Path $runtimeDir 'shared\Microsoft.NETCore.App') -Recurse -Filter coreclr.dll -File -ErrorAction SilentlyContinue)) {
    throw 'Payload lacks the shared .NET runtime (app\runtime\host\fxr and shared\Microsoft.NETCore.App); re-run Prepare-NativeRelease.ps1.'
}
$hostDirs = @(Get-ChildItem -LiteralPath $payload -Recurse -Filter '*.runtimeconfig.json' -File |
    Where-Object { $_.FullName -notlike "$runtimeDir*" } |
    ForEach-Object { $_.DirectoryName } | Sort-Object -Unique)
foreach ($hostDir in $hostDirs) {
    if (Test-Path -LiteralPath (Join-Path $hostDir 'coreclr.dll')) {
        throw "Host directory still carries its own .NET runtime (self-contained publish): $hostDir; re-run Prepare-NativeRelease.ps1."
    }
}
$modelDirs = @{ amd = 'models\RyzenAI'; intel = 'models\IntelOpenVINO'; reranker = 'models\reranker-v3.5-ONNX' }
$vendorsToCheck = @($Vendor | ForEach-Object {
    if ($_ -eq 'all') { 'amd'; 'intel' }
    elseif ($_ -ne 'app-only') { $_ }
} | Sort-Object -Unique)
foreach ($v in $vendorsToCheck) {
    $dir = Join-Path $payload $modelDirs[$v]
    if (-not (Test-Path -LiteralPath $dir -PathType Container) -or -not (Get-ChildItem -LiteralPath $dir -Recurse -File)) {
        throw "Payload lacks $($modelDirs[$v]); the installer would ship without its models (stage with -IncludePlatformModels)."
    }
}
$payloadFiles = @(Get-ChildItem -LiteralPath $payload -Recurse -File)
if (Get-ChildItem -LiteralPath $payload -Recurse -Directory | Where-Object { -not (Get-ChildItem -LiteralPath $_.FullName -Force) }) {
    throw 'Payload contains empty directories; the generated per-file [Files] list would not create them.'
}

if (-not $SkipPerfGate) {
    $perfGateScript = Join-Path $PSScriptRoot 'Verify-PrePackagePerfGate.ps1'
    if (-not (Test-Path -LiteralPath $perfGateScript -PathType Leaf)) {
        throw "Pre-package performance gate script missing: $perfGateScript"
    }
    $gateArgs = @{
        StageDirectory = $StageDirectory
        Mode = $PerfGateMode
        ReportPath = (Join-Path $StageDirectory 'logs\perf-gate-report.json')
    }
    if ($PerfGateDataDirectory) { $gateArgs['DataDirectory'] = $PerfGateDataDirectory }
    & $perfGateScript @gateArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Pre-package performance gate failed (exit $LASTEXITCODE); aborting installer build."
    }
} else {
    Write-Warning 'Pre-package performance gate bypassed via -SkipPerfGate.'
}

# Inno Setup merges entries only when they share a Source path, never by content, so every copy of an
# identical file points at one canonical source.
$payloadRoot = [IO.Path]::GetFullPath($payload).TrimEnd('\')
$records = foreach ($file in $payloadFiles) {
    $rel = $file.FullName.Substring($payloadRoot.Length + 1)
    # Braces are Inno constants in DestDir/DestName and ISPP inline syntax; refuse rather than mis-escape.
    if ($rel.IndexOfAny([char[]]'{}') -ge 0) { throw "Payload path contains '{' or '}': $rel" }
    $owner = if ($rel -like "$($modelDirs.amd)\*") { 'amd' }
             elseif ($rel -like "$($modelDirs.intel)\*") { 'intel' }
             elseif ($rel -like "$($modelDirs.reranker)\*") { 'reranker' }
             else { 'common' }
    [pscustomobject]@{ Rel = $rel; Owner = $owner; Length = $file.Length; Extension = $file.Extension.ToLowerInvariant(); Name = $file.Name.ToLowerInvariant(); Key = $null }
}
# Only files whose size collides can be duplicates; hash just those.
foreach ($sizeGroup in $records | Group-Object Length) {
    foreach ($r in $sizeGroup.Group) {
        $r.Key = if ($sizeGroup.Count -eq 1) { "unique:$($r.Rel)" }
                 else { (Get-FileHash -LiteralPath (Join-Path $payloadRoot $r.Rel) -Algorithm SHA256).Hash }
    }
}

# Upgrades over earlier releases: Inno never deletes files that the new version no longer
# ships, so remove the retired winml host and every .NET runtime file name from each host directory.
$payloadRelSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($r in $records) { [void]$payloadRelSet.Add($r.Rel) }
$runtimeNames = @(Get-ChildItem -LiteralPath $runtimeDir -Recurse -File | ForEach-Object Name | Sort-Object -Unique)
$installDelete = [Collections.Generic.List[string]]::new()
if (-not (Test-Path -LiteralPath (Join-Path $payload 'inference\winml\WinSight.WinMlHost.exe') -PathType Leaf)) {
    $installDelete.Add('Type: filesandordirs; Name: "{app}\inference\winml"')
}
foreach ($hostDir in $hostDirs) {
    $relDir = if ($hostDir.Length -gt $payloadRoot.Length) { $hostDir.Substring($payloadRoot.Length + 1) } else { '' }
    foreach ($name in $runtimeNames) {
        $rel = if ($relDir) { "$relDir\$name" } else { $name }
        if (-not $payloadRelSet.Contains($rel)) { $installDelete.Add("Type: files; Name: `"{app}\$rel`"") }
    }
}
foreach ($oldPattern in @('{app}\*.old', '{app}\bridge\*.old', '{app}\inference\*.old', '{app}\inference\ocr\*.old')) {
    $installDelete.Add("Type: files; Name: `"$oldPattern`"")
}
if (-not ($payloadRelSet.Contains('bridge\DocumentFormat.OpenXml.dll'))) {
    $installDelete.Add('Type: files; Name: "{app}\bridge\DocumentFormat.OpenXml*.dll"')
    $installDelete.Add('Type: files; Name: "{app}\bridge\UglyToad.PdfPig*.dll"')
    $installDelete.Add('Type: files; Name: "{app}\bridge\System.IO.Packaging.dll"')
}

$propsPath = Join-Path $root 'Directory.Build.props'
if (-not (Test-Path -LiteralPath $propsPath)) { $propsPath = Join-Path $root 'desktop/Directory.Build.props' }
[xml]$props = Get-Content -LiteralPath $propsPath -Raw
$prefix = $props.Project.PropertyGroup.VersionPrefix | Where-Object { $_ } | Select-Object -First 1
$suffix = $props.Project.PropertyGroup.VersionSuffix | Where-Object { $_ } | Select-Object -First 1
if ($prefix -notmatch '^\d+\.\d+\.\d+$') { throw "VersionPrefix in $propsPath must be major.minor.patch." }
$version = if ($suffix) { "$prefix-$suffix" } else { $prefix }

$iscc = $CompilerPath
if (-not $iscc) {
    $candidates = @(
        'C:\Program Files\Inno Setup 7\ISCC.exe',
        "$env:ProgramW6432\Inno Setup 7\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 7\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 7\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe",
        'C:\Program Files\Inno Setup 6\ISCC.exe',
        "$env:ProgramW6432\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Antigravity IDE\resources\app\node_modules\innosetup\bin\ISCC.exe"
    )
    $iscc = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if (-not $iscc) { throw 'ISCC.exe (Inno Setup 6/7) was not found; install it or pass -CompilerPath.' }

if (-not $OutputDirectory) { $OutputDirectory = Join-Path $StageDirectory 'installer' }
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null

# Signing rewrites payload binaries; the duplicate map above was taken first, so identical copies still
# collapse to one (signed) canonical source.
if ($signing) {
    & (Join-Path $PSScriptRoot 'Sign-NativeArtifacts.ps1') -Path $payload -CertificateThumbprint $CertificateThumbprint -PfxPath $PfxPath -TimestampUrl $TimestampUrl
}

$issFile = Join-Path $root 'desktop/installer/WinSight.iss'
if (-not (Test-Path -LiteralPath $issFile)) { throw "Canonical Inno Setup script missing: $issFile" }

function Resolve-DestDir([string]$RelPath, [string]$ModelsDest) {
    $dir = Split-Path $RelPath -Parent
    if (-not $dir) { return '{app}' }
    if ($ModelsDest -eq 'ProgramData' -and ($dir -ieq 'models' -or $dir.StartsWith('models\', [StringComparison]::OrdinalIgnoreCase))) {
        $sub = if ($dir.Length -gt 6) { $dir.Substring(6) } else { '' }
        return "{commonappdata}\WinSight\Models$sub"
    }
    return "{app}\$dir"
}

foreach ($v in $Vendor) {
    $lines = [Collections.Generic.List[string]]::new()
    $lines.Add("; Generated by scripts/Build-NativeInstaller.ps1 for vendor/mode '$v'; do not edit.")
    $lines.Add('[InstallDelete]')
    foreach ($entry in $installDelete) { $lines.Add($entry) }
    $lines.Add('[Files]')

    $selected = @()
    $storedBytes = 0
    $installedBytes = 0

    if ($v -eq 'all') {
        # Shape B unified installer: stores common, shared, amd and intel streams with solidbreak so each CPU vendor skips the other stream.
        $selected = $records
        $streamOrder = @('common', 'shared', 'amd', 'intel')
        $contents = foreach ($g in $records | Group-Object Key) {
            $copies = @($g.Group | Sort-Object Rel)
            $owners = @($copies.Owner | Sort-Object -Unique)
            $stream = if ($owners -contains 'common' -or $owners -contains 'reranker') { 'common' }
                      elseif ($owners.Count -gt 1) { 'shared' }
                      else { $owners[0] }
            [pscustomobject]@{
                Stream = $stream; Order = $streamOrder.IndexOf($stream);
                Extension = $copies[0].Extension; Name = $copies[0].Name; Copies = $copies
            }
        }
        $checks = @{ common = $null; reranker = $null; amd = 'IsAmdCpu'; intel = 'IsIntelCpu' }
        $currentStream = $null
        foreach ($c in $contents | Sort-Object Order, Extension, Name, { $_.Copies[0].Rel }) {
            $source = Join-Path $payloadRoot $c.Copies[0].Rel
            foreach ($copy in $c.Copies) {
                $destDir = Resolve-DestDir $copy.Rel $ModelsDestination
                $isHostExe = $copy.Extension -eq '.exe'
                $isManagedDll = $copy.Extension -eq '.dll' -and (-not $copy.Rel.Contains('\') -or $copy.Rel.StartsWith('runtime\', [StringComparison]::OrdinalIgnoreCase))
                $isBridgeBinary = $copy.Rel.StartsWith('bridge\', [StringComparison]::OrdinalIgnoreCase) -and ($copy.Extension -in @('.exe', '.dll'))
                $flags = 'ignoreversion'
                if ($isBridgeBinary -or $isManagedDll) { $flags += ' restartreplace' }
                if ($c.Stream -ne $currentStream) { $flags += ' solidbreak'; $currentStream = $c.Stream }
                $line = "Source: `"$source`"; DestDir: `"$destDir`"; DestName: `"$(Split-Path $copy.Rel -Leaf)`""
                if ($checks[$copy.Owner]) { $line += "; Check: $($checks[$copy.Owner])" }
                if ($isHostExe -or $isBridgeBinary -or $isManagedDll) { $line += '; BeforeInstall: PrepareTargetFileForReplace' }
                $lines.Add("$line; Flags: $flags")
            }
        }
        $storedBytes = ($contents | ForEach-Object { $_.Copies[0].Length } | Measure-Object -Sum).Sum
    } else {
        # Single-vendor or app-only lightweight installer.
        $selected = if ($v -eq 'app-only') {
            @($records | Where-Object { $_.Owner -eq 'common' })
        } else {
            @($records | Where-Object { $_.Owner -in @('common', 'reranker', $v) })
        }
        $contents = foreach ($g in $selected | Group-Object Key) {
            $copies = @($g.Group | Sort-Object Rel)
            [pscustomobject]@{ Extension = $copies[0].Extension; Name = $copies[0].Name; Copies = $copies }
        }
        foreach ($c in $contents | Sort-Object Extension, Name, { $_.Copies[0].Rel }) {
            $source = Join-Path $payloadRoot $c.Copies[0].Rel
            foreach ($copy in $c.Copies) {
                $destDir = Resolve-DestDir $copy.Rel $ModelsDestination
                $isHostExe = $copy.Extension -eq '.exe'
                $isManagedDll = $copy.Extension -eq '.dll' -and (-not $copy.Rel.Contains('\') -or $copy.Rel.StartsWith('runtime\', [StringComparison]::OrdinalIgnoreCase))
                $isBridgeBinary = $copy.Rel.StartsWith('bridge\', [StringComparison]::OrdinalIgnoreCase) -and ($copy.Extension -in @('.exe', '.dll'))
                $flags = 'ignoreversion'
                if ($isBridgeBinary -or $isManagedDll) { $flags += ' restartreplace' }
                $line = "Source: `"$source`"; DestDir: `"$destDir`"; DestName: `"$(Split-Path $copy.Rel -Leaf)`""
                if ($isHostExe -or $isBridgeBinary -or $isManagedDll) { $line += '; BeforeInstall: PrepareTargetFileForReplace' }
                $lines.Add("$line; Flags: $flags")
            }
        }
        $storedBytes = ($contents | ForEach-Object { $_.Copies[0].Length } | Measure-Object -Sum).Sum
    }

    $filesInclude = Join-Path $StageDirectory "WinSight.Files.$v.generated.iss"
    Set-Content -LiteralPath $filesInclude -Value $lines -Encoding utf8BOM

    $installedBytes = ($selected | Measure-Object -Property Length -Sum).Sum
    Write-Output ("[{0}] installs {1:N0} MiB in {2} files; stored once: {3:N0} MiB; stale-runtime deletes: {4}" -f
        $v, ($installedBytes / 1MB), $selected.Count, ($storedBytes / 1MB), @($installDelete).Count)

    $arguments = @(
        "/DPayloadDir=$payload",
        "/DAppVersion=$version",
        "/DNumericVersion=$prefix.0",
        "/DOutputDir=$OutputDirectory",
        "/DFilesInclude=$filesInclude",
        "/DVendor=$v"
    )
    if ($signing) {
        $pwshExe = (Get-Command pwsh.exe -ErrorAction SilentlyContinue)?.Source
        if (-not $pwshExe) { $pwshExe = (Get-Process -Id $PID).Path }
        $signScript = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'Sign-NativeArtifacts.ps1'))
        $signCmd = "`"$pwshExe`" -NoProfile -ExecutionPolicy Bypass -File `"$signScript`" -Path `$f -TimestampUrl `"$TimestampUrl`""
        if ($CertificateThumbprint) { $signCmd += " -CertificateThumbprint $CertificateThumbprint" }
        else { $signCmd += " -PfxPath `"$([IO.Path]::GetFullPath($PfxPath))`"" }
        $arguments += @('/DSignToolName=winsightsign', "/Swinsightsign=$signCmd")
    }
    & $iscc @arguments $issFile
    if ($LASTEXITCODE -ne 0) { throw "ISCC compilation failed for mode '$v' (exit $LASTEXITCODE)." }

    $baseName = switch ($v) {
        'all'      { "WinSight-$version-x64-setup" }
        'app-only' { "WinSight-$version-x64-app-setup" }
        default    { "WinSight-$version-x64-$v-setup" }
    }
    $installer = Get-ChildItem -LiteralPath $OutputDirectory -Filter "$baseName.exe" | Select-Object -First 1
    if (-not $installer) { throw "The $v installer was not produced." }
    $hash = (Get-FileHash -LiteralPath $installer.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $hashContent = "$hash  $($installer.Name)`n"
    Get-ChildItem -LiteralPath $OutputDirectory -Filter "$baseName-*.bin" | ForEach-Object {
        $binHash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $hashContent += "$binHash  $($_.Name)`n"
    }
    Set-Content -LiteralPath ($installer.FullName + '.sha256') -Value $hashContent.TrimEnd() -Encoding ascii
    Write-Output "Built $($installer.FullName) ($([math]::Round($installer.Length / 1MB, 1)) MiB, sha256 $hash, installs $([math]::Ceiling($installedBytes / 1KB)) KB)$(if (-not $signing) { '; UNSIGNED' })"
}
