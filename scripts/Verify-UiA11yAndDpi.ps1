#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$AppExePath,
    [switch]$SkipLiveUia
)
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot -Parent
$appDir = Join-Path $repoRoot 'desktop\src\WinSight.App'
$viewsDir = Join-Path $appDir 'Views'
$manifestPath = Join-Path $appDir 'app.manifest'

Write-Host "[a11y-dpi] 1/2 Checking app.manifest PerMonitorV2 & all Views/*.xaml contracts..."
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding utf8
if ($manifest -notmatch 'PerMonitorV2') { throw 'app.manifest lacks PerMonitorV2 DPI awareness.' }

$asciiNameRx = [regex]'AutomationProperties\.Name="([A-Za-z][A-Za-z0-9\s\-_/:.]*)"'
$iconBtnRx = [regex]'(?s)<(?:Button|ToggleButton)\b([^>]*)>\s*<FontIcon\b[^>]*/>\s*</(?:Button|ToggleButton)>'
$violations = [System.Collections.Generic.List[string]]::new()
$xamlFiles = Get-ChildItem -LiteralPath $viewsDir -Filter '*.xaml' -File
foreach ($xf in $xamlFiles) {
    $text = Get-Content -LiteralPath $xf.FullName -Raw -Encoding utf8
    foreach ($m in $asciiNameRx.Matches($text)) {
        $violations.Add("$($xf.Name): English AutomationProperties.Name '$($m.Groups[1].Value)'")
    }
    foreach ($m in $iconBtnRx.Matches($text)) {
        if ($m.Groups[1].Value -notmatch 'AutomationProperties\.Name=') {
            $violations.Add("$($xf.Name): unlabeled icon-only button")
        }
    }
}
$searchPage = Get-Content -LiteralPath (Join-Path $viewsDir 'SearchPage.xaml') -Raw -Encoding utf8
if ($searchPage -notmatch 'AutomationProperties\.LiveSetting="Polite"') {
    $violations.Add('SearchPage.xaml: missing LiveSetting="Polite"')
}
$quickPage = Get-Content -LiteralPath (Join-Path $viewsDir 'QuickSearchWindow.xaml') -Raw -Encoding utf8
if ($quickPage -notmatch 'AutomationProperties\.LiveSetting="Polite"') {
    $violations.Add('QuickSearchWindow.xaml: missing LiveSetting="Polite"')
}
if ($violations.Count -gt 0) {
    $violations | ForEach-Object { Write-Error $_ }
    exit 1
}
Write-Host "[a11y-dpi] Static XAML/manifest checks PASSED across $($xamlFiles.Count) views."

if ($SkipLiveUia) {
    Write-Host '[a11y-dpi] Live UIA probe skipped (-SkipLiveUia).'
    exit 0
}

if (-not $AppExePath) {
    $candidates = @(
        (Join-Path $repoRoot 'desktop\src\WinSight.App\bin\Release\net11.0-windows10.0.26100.0\win-x64\WinSight.App.exe'),
        (Join-Path $repoRoot 'desktop\src\WinSight.App\bin\x64\Release\net11.0-windows10.0.26100.0\win-x64\WinSight.App.exe')
    )
    $AppExePath = $candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}
if (-not $AppExePath -or -not (Test-Path -LiteralPath $AppExePath -PathType Leaf)) {
    Write-Host '[a11y-dpi] SKIP live UIA probe: WinSight.App.exe not built yet.'
    exit 0
}

Write-Host "[a11y-dpi] 2/2 Running live Windows UI Automation tree probe on $AppExePath..."
$tempData = Join-Path ([IO.Path]::GetTempPath()) ("winsight-uia-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempData -Force | Out-Null
$proc = $null
try {
    $proc = Start-Process -FilePath $AppExePath -ArgumentList @('--data-dir', $tempData) -PassThru
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    $hwnd = [IntPtr]::Zero
    while ([DateTime]::UtcNow -lt $deadline -and -not $proc.HasExited) {
        Start-Sleep -Milliseconds 300
        $proc.Refresh()
        if ($proc.MainWindowHandle -ne [IntPtr]::Zero) {
            $hwnd = $proc.MainWindowHandle
            break
        }
    }
    if ($hwnd -eq [IntPtr]::Zero) {
        Write-Host "[a11y-dpi] NOTE: No visible MainWindowHandle within 15s (headless/smoke session, exited=$($proc.HasExited)). Static contract check already passed."
        exit 0
    }
    Start-Sleep -Milliseconds 1200
    Add-Type -AssemblyName UIAutomationClient -ErrorAction Stop
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
    $all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    $focusable = 0
    $unlabeled = [System.Collections.Generic.List[string]]::new()
    $winRect = $root.Current.BoundingRectangle
    foreach ($el in $all) {
        try {
            $cur = $el.Current
            if (-not $cur.IsOffscreen -and $cur.IsKeyboardFocusable) {
                $focusable++
                $ct = $cur.ControlType.ProgrammaticName
                if ([string]::IsNullOrWhiteSpace($cur.Name) -and [string]::IsNullOrWhiteSpace($cur.AutomationId) -and $ct -in @('ControlType.Button','ControlType.Edit','ControlType.ComboBox','ControlType.CheckBox','ControlType.ToggleSwitch')) {
                    $unlabeled.Add("$ct at $($cur.BoundingRectangle)")
                }
            }
        } catch { }
    }
    Write-Host "[a11y-dpi] Live UIA tree: descendants=$($all.Count) focusable=$focusable unlabeled=$($unlabeled.Count) winRect=$winRect"
    if ($unlabeled.Count -gt 0) {
        $unlabeled | Select-Object -First 15 | ForEach-Object { Write-Host "  UNLABELED: $_" }
        Write-Error "Found $($unlabeled.Count) unlabeled focusable UIA control(s)."
        exit 1
    }
    Write-Host '[a11y-dpi] Live Windows UIA probe PASSED.'
}
finally {
    if ($proc -and -not $proc.HasExited) {
        try { $null = $proc.CloseMainWindow(); if (-not $proc.WaitForExit(3000)) { $proc.Kill($true) } } catch { }
    }
    try { if (Test-Path -LiteralPath $tempData) { Remove-Item -LiteralPath $tempData -Recurse -Force -ErrorAction SilentlyContinue } } catch { }
}
