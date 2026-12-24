#requires -Version 7
<#
.SYNOPSIS
  Hot reload layer 1 check (Debug build; the window is hidden without -Show): runs ZTestbed --scene triangle and, while it runs,
    1. changes a constant in present.wgsl  -> the frame changes, out/hotreload/hotreload.log has an "ok" shader record;
    2. breaks present.wgsl (syntax error)  -> the log has a "failed" record with present.wgsl:<line>, rendering goes on
       with the previous version (the next screenshot equals the one before the break), no wgpu error counts at exit;
    3. restores present.wgsl               -> "ok" again;
    4. changes clear.color in testbed.params -> "params reloaded" and an "ok" params record, new background.
  The edited files are always restored. F12 screenshots come from a UI script (ZTESTBED_UI_SCRIPT).
#>
param(
    [string]$Exe = 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe',
    [string]$Out = 'out/hotreload',
    # Watch it: opens the windows, which are hidden otherwise (docs/离线测试与检查入口.md, 4.1).
    [switch]$Show
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'gpu-lock.ps1')
if (-not (Test-GpuLock)) { Invoke-WithGpuLock $PSCommandPath $PSBoundParameters }
$visibility = $Show ? '--show' : '--hidden'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$Exe = [IO.Path]::GetFullPath((Join-Path $root $Exe))
$Out = [IO.Path]::GetFullPath((Join-Path $root $Out))
$paramsPath = Join-Path $root 'testbed/assets/testbed.params'
$shaderPath = Join-Path $root 'src/ZEngine.Render/Shaders/present.wgsl'
$journal = Join-Path $Out 'hotreload.log'
New-Item -ItemType Directory -Force $Out | Out-Null
Get-ChildItem $Out -Filter 'screenshot-*.png' | Remove-Item
Remove-Item $journal -ErrorAction SilentlyContinue
$stdout = Join-Path $Out 'stdout.log'
$stderr = Join-Path $Out 'stderr.log'
$uiScript = Join-Path $Out 'verify-hotreload.ui'

. (Join-Path $PSScriptRoot 'png-probe.ps1')

function Wait-For([scriptblock]$condition, [int]$seconds, [string]$what) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        if (& $condition) { return }
        if ($process.HasExited) { throw "ZTestbed exited while waiting for: $what" }
        Start-Sleep -Milliseconds 100
    }
    throw "timed out waiting for: $what"
}

function Journal-Lines { if (Test-Path $journal) { @(Get-Content $journal -Encoding utf8) } else { @() } }
function Shot([int]$n) { Join-Path $Out ('screenshot-{0:D3}.png' -f $n) }

# Screenshots every 3 s (F12, no tool UI); the script below edits files between them.
@'
3s key F12
3s key F12
3s key F12
3s key F12
3s key F12
1s quit now
'@ | Set-Content -LiteralPath $uiScript -Encoding utf8

$originalParams = [IO.File]::ReadAllText($paramsPath)
$originalShader = [IO.File]::ReadAllText($shaderPath)
$constantShader = $originalShader.Replace('x <= vec3f(0.0031308)', 'x <= vec3f(1.0)')
if ($constantShader -eq $originalShader) { throw 'present.wgsl no longer contains the constant this check edits (0.0031308)' }
$brokenShader = $originalShader.Replace('return vec4f(srgb_encode(c), 1.0);', 'return vec4f(srgb_encode(c), 1.0) +;')
if ($brokenShader -eq $originalShader) { throw 'present.wgsl no longer contains the line this check breaks' }
$brokenLine = ($originalShader -split "`n").IndexOf(($originalShader -split "`n" | Where-Object { $_ -match 'return vec4f\(srgb_encode\(c\), 1\.0\);' } | Select-Object -First 1)) + 1
$failures = @()
try {
    $env:ZTESTBED_UI_SCRIPT = $uiScript
    $process = Start-Process -FilePath $Exe -ArgumentList @($visibility, '--scene', 'triangle', '--size', '480x270', '--out', "`"$Out`"") -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru -NoNewWindow
    $env:ZTESTBED_UI_SCRIPT = $null

    Wait-For { Test-Path (Shot 1) } 30 'screenshot 1 (before)'
    [IO.File]::WriteAllText($shaderPath, $constantShader)
    Write-Host 'verify-hotreload: present.wgsl constant changed'
    Wait-For { (Journal-Lines) -match "`tok`t着色器`tsrc/ZEngine.Render/Shaders/present.wgsl" } 10 'ok record for present.wgsl'

    Wait-For { Test-Path (Shot 2) } 10 'screenshot 2 (after the constant edit)'
    [IO.File]::WriteAllText($shaderPath, $brokenShader)
    Write-Host "verify-hotreload: present.wgsl broken at line $brokenLine"
    Wait-For { (Journal-Lines) -match "`tfailed`t" } 10 'failed record for the broken shader'

    Wait-For { Test-Path (Shot 3) } 10 'screenshot 3 (shader broken)'
    [IO.File]::WriteAllText($shaderPath, $originalShader)
    Write-Host 'verify-hotreload: present.wgsl restored'
    Wait-For { @((Journal-Lines) -match "`tok`t着色器`t").Count -ge 2 } 10 'second ok record (restored shader)'

    Wait-For { Test-Path (Shot 4) } 10 'screenshot 4 (shader restored)'
    [IO.File]::WriteAllText($paramsPath, ($originalParams -replace 'clear\.color = .*', 'clear.color = 0.5 0.08 0.08'))
    Write-Host 'verify-hotreload: clear.color changed to 0.5 0.08 0.08'
    Wait-For { (Journal-Lines) -match "`tok`t参数文件`t" } 10 'ok record for testbed.params'

    $process.WaitForExit()
    $code = $process.ExitCode
}
finally {
    [IO.File]::WriteAllText($shaderPath, $originalShader)
    [IO.File]::WriteAllText($paramsPath, $originalParams)
    Write-Host 'verify-hotreload: present.wgsl and testbed.params restored'
    if ($process -and -not $process.HasExited) { $process.Kill($true) }
}

$log = Get-Content $stdout -Encoding utf8
$journalText = Journal-Lines
$failed = @($journalText | Where-Object { $_ -match "`tfailed`t" }) | Select-Object -First 1
$changed = [PngProbe]::MeanDelta((Shot 1), (Shot 2))
$kept = [PngProbe]::MeanDelta((Shot 2), (Shot 3))
$restored = [PngProbe]::MeanDelta((Shot 1), (Shot 4))
$background = [PngProbe]::MeanDelta((Shot 4), (Shot 5))
Write-Host ("verify-hotreload: mean channel delta  edit {0:F2}  broken-vs-edit {1:F2}  restored-vs-original {2:F2}  params {3:F2}  (shot 3 mean value {4:F1})" -f $changed, $kept, $restored, $background, [PngProbe]::MeanValue((Shot 3)))
if ($code -ne 0) { $failures += "exit code $code (wgpu errors that hot reload did not handle?)" }
if ($changed -lt 2) { $failures += 'the WGSL constant edit did not change the frame' }
if ($kept -gt 0.5) { $failures += 'the frame changed while the shader was broken (previous version not kept)' }
if ($restored -gt 0.5) { $failures += 'restoring the shader did not bring the original frame back' }
if ($background -lt 2) { $failures += 'the clear.color edit did not change the frame' }
if (-not $failed) { $failures += 'no failed record in hotreload.log' }
elseif ($failed -notmatch "present\.wgsl:$brokenLine(:\d+)?`t") { $failures += "failed record does not point at present.wgsl:$brokenLine -> $failed" }
if (-not ($log | Select-String -SimpleMatch 'params reloaded')) { $failures += 'no "params reloaded" in stdout' }
Write-Host 'verify-hotreload: hotreload.log'
$journalText | ForEach-Object { Write-Host "  $_" }
if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Host "verify-hotreload: FAILED: $_" }
    Get-Content $stderr | ForEach-Object { Write-Host "  stderr: $_" }
    exit 1
}
Write-Host "verify-hotreload: pass -> $journal, screenshots in $Out"
exit 0
