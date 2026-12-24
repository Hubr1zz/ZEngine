#requires -Version 7
<#
.SYNOPSIS
  Hot reload layer 2 and 重启并回放 check (the window is hidden without -Show; takes a few minutes for the dotnet watch builds):
    1. starts tools/watch.ps1 --play --scene triangle;
    2. edits a method body (Renderer.Render: clear color forced to green) -> an "L2 ok 类型" record and the frame changes;
    3. adds a field to a struct (FrameStats, a rude edit)               -> an "L2 restart 代码 ... ENC####" record with
       file and line (the orange state), recorded verbatim below;
    4. clicks 重启并回放 (UI script)                                     -> the launcher rebuilds and restarts; the new
       instance logs "L4 info 重启 ... 已冷启动并回放到 tick N".
  Renderer.cs is always restored. Results stay in out/hotreload-code (hotreload.log, watch.log, before/after PNGs).
#>
param(
    [string]$Out = 'out/hotreload-code',
    [int]$BuildTimeoutSeconds = 300,
    # Watch it: opens the windows, which are hidden otherwise (docs/离线测试与检查入口.md, 4.1).
    [switch]$Show
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'gpu-lock.ps1')
if (-not (Test-GpuLock)) { Invoke-WithGpuLock $PSCommandPath $PSBoundParameters }
$visibility = $Show ? '--show' : '--hidden'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
. (Join-Path $PSScriptRoot 'png-probe.ps1')
$Out = [IO.Path]::GetFullPath((Join-Path $root $Out))
$rendererPath = Join-Path $root 'src/ZEngine.Render/Renderer.cs'
$journal = Join-Path $Out 'hotreload.log'
$uiScript = Join-Path $Out 'verify-hotreload-code.ui'
$launcherLog = Join-Path $Out 'launcher.log'
New-Item -ItemType Directory -Force $Out | Out-Null
Get-ChildItem $Out -Filter '*.png' | Remove-Item
Remove-Item $journal -ErrorAction SilentlyContinue

function Journal-Lines { if (Test-Path $journal) { @(Get-Content $journal -Encoding utf8) } else { @() } }
function Shot([int]$n) { Join-Path $Out ('screenshot-{0:D3}.png' -f $n) }
function Wait-For([scriptblock]$condition, [int]$seconds, [string]$what) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        if (& $condition) { return }
        if ($launcher.HasExited) { throw "tools/watch.ps1 exited while waiting for: $what" }
        Start-Sleep -Milliseconds 200
    }
    throw "timed out waiting for: $what"
}

# First instance: two screenshots, then 重启并回放 (the button exists once the rude edit is reported).
@'
4s key F12
8s key F12
18s click hotreload.restart
'@ | Set-Content -LiteralPath $uiScript -Encoding utf8

$original = [IO.File]::ReadAllText($rendererPath)
$bodyEdit = $original.Replace('ClearColor = settings.ClearColor,', 'ClearColor = settings.ClearColor * 0f + new Vector3(0.05f, 0.6f, 0.1f),')
$rudeEdit = $bodyEdit.Replace('public readonly record struct FrameStats(bool Rendered, double CpuMs, double SubmitToReadbackMs, GpuTimings? Gpu = null);', 'public readonly record struct FrameStats(bool Rendered, double CpuMs, double SubmitToReadbackMs, GpuTimings? Gpu = null) { public int HotReloadProbe { get; init; } }')
if ($bodyEdit -eq $original -or $rudeEdit -eq $bodyEdit) { throw 'Renderer.cs no longer contains the lines this check edits' }
$failures = @()
try {
    $env:ZTESTBED_UI_SCRIPT = $uiScript
    $watchArgs = @('-NoProfile', '-File', "`"$(Join-Path $PSScriptRoot 'watch.ps1')`"", $visibility, '--max-seconds', '300', '--play', '--scene', 'triangle', '--size', '480x270', '--out', "`"$Out`"")
    $launcher = Start-Process -FilePath 'pwsh' -ArgumentList $watchArgs -RedirectStandardOutput $launcherLog -PassThru -NoNewWindow
    $env:ZTESTBED_UI_SCRIPT = $null

    Wait-For { Test-Path (Shot 1) } $BuildTimeoutSeconds 'first window screenshot (dotnet watch build)'
    Copy-Item (Shot 1) (Join-Path $Out 'before.png')
    [IO.File]::WriteAllText($rendererPath, $bodyEdit)
    Write-Host 'verify-hotreload-code: Renderer.Render body edited (clear color)'
    Wait-For { (Journal-Lines) -match "`tL2`tok`t类型`t" } 60 'L2 ok record from MetadataUpdateHandler'

    Wait-For { Test-Path (Shot 2) } 30 'second screenshot (after the body edit)'
    Copy-Item (Shot 2) (Join-Path $Out 'after.png')
    # The restarted instance runs this script instead: one screenshot, then quit (the launcher then ends).
    "4s key F12`n2s quit now" | Set-Content -LiteralPath $uiScript -Encoding utf8
    [IO.File]::WriteAllText($rendererPath, $rudeEdit)
    Write-Host 'verify-hotreload-code: field added to struct FrameStats (rude edit)'
    Wait-For { (Journal-Lines) -match "`tL2`trestart`t代码`t" } 90 'L2 restart record (rude edit)'

    Wait-For { (Journal-Lines) -match "`tL4`tinfo`t重启`t.*已冷启动" } $BuildTimeoutSeconds 'restarted instance (L4 resume record)'
    [IO.File]::WriteAllText($rendererPath, $original)
    Write-Host 'verify-hotreload-code: Renderer.cs restored'
    Wait-For { $launcher.HasExited } 120 'launcher end after the restarted instance quit'
}
finally {
    [IO.File]::WriteAllText($rendererPath, $original)
    if ($launcher -and -not $launcher.HasExited) { $launcher.Kill($true) }
}

$lines = Journal-Lines
$changed = [PngProbe]::MeanDelta((Join-Path $Out 'before.png'), (Join-Path $Out 'after.png'))
Write-Host ("verify-hotreload-code: mean channel delta before/after body edit {0:F2}" -f $changed)
if ($changed -lt 2) { $failures += 'the method body edit did not change the frame' }
$rude = @($lines -match "`tL2`trestart`t") | Select-Object -First 1
if (-not $rude) { $failures += 'no restart record' }
elseif ($rude -notmatch 'Renderer\.cs:\d+:\d+.*ENC\d+') { $failures += "restart record lacks file:line or ENC code -> $rude" }
if (-not ($lines -match "`tL4`tinfo`t重启`t.*回放到 tick [1-9]")) { $failures += 'no resume record with tick > 0' }
Write-Host 'verify-hotreload-code: hotreload.log'
$lines | ForEach-Object { Write-Host "  $_" }
if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Host "verify-hotreload-code: FAILED: $_" }
    Write-Host "  launcher output: $launcherLog"
    exit 1
}
Write-Host "verify-hotreload-code: pass -> $journal"
exit 0
