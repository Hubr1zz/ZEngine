#requires -Version 7
<#
.SYNOPSIS
  Shadow + texture verification renders for one ZTestbed build (JIT or AOT), written to <Out>/<name>/.
.DESCRIPTION
  a2_shaft headless: default camera, k3_close_lamp (amber lamp), a sunlit walkway view (--cam), debug.view shadow and
  cascade, light.main_cookie = 1; louver.openness hot reload in a window (log + window.png); DamagedHelmet headless
  (auto camera and a front view, skipped with a note when .cache/samples/DamagedHelmet.glb is missing); window mode
  --frames 120 for both scenes. Generated params files go to <Out>/params. Exit 1 when any run fails.
#>
param(
    [string]$Exe = 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe',
    [string]$Out = 'out/s1-shadow/jit',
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
$shaft = Join-Path $root 'testbed/assets/a2_shaft.scene'
$shaftParams = Join-Path $root 'testbed/assets/a2_shaft.params'
$helmet = Join-Path $root '.cache/samples/DamagedHelmet.glb'
$sunCamera = '12,16,-24,120,-25'
$helmetCamera = '0.45,0.2,1.95,13,-6'
$paramsDir = Join-Path $Out 'params'
New-Item -ItemType Directory -Force $paramsDir | Out-Null
$failures = [Collections.Generic.List[string]]::new()

function New-Params([string]$Name, [hashtable]$Overrides) {
    $text = [IO.File]::ReadAllText($shaftParams)
    # The copy lives in <Out>/params: paths relative to the original are made absolute.
    $text = [regex]::Replace($text, '(?m)^(scene\.palette_open|scene\.palette_closed|scene\.atmosphere|particle\.types) = (.*?)(\r?)$', { param($m) "$($m.Groups[1].Value) = $(Join-Path (Split-Path -Parent $shaftParams) $m.Groups[2].Value)$($m.Groups[3].Value)" })
    foreach ($key in $Overrides.Keys) {
        $pattern = '(?m)^' + [regex]::Escape($key) + ' = .*$'
        $text = [regex]::Replace($text, $pattern, "$key = $($Overrides[$key])")
    }
    $path = Join-Path $paramsDir "$Name.params"
    [IO.File]::WriteAllText($path, $text)
    return $path
}

function Invoke-Run([string]$Name, [string[]]$Arguments) {
    $dir = Join-Path $Out $Name
    if (Test-Path $dir) { Remove-Item -Recurse -Force $dir }
    New-Item -ItemType Directory -Force $dir | Out-Null
    $log = & $Exe @(@('--out', $dir) + $Arguments) 2>&1
    $code = $LASTEXITCODE
    $log | Set-Content (Join-Path $dir 'log.txt')
    $png = Get-ChildItem $dir -Filter '*.png' | Select-Object -First 1
    if ($code -ne 0 -or -not $png) {
        $failures.Add("$Name (exit $code)")
        Write-Host "FAIL $Name (exit $code)"
        $log | ForEach-Object { Write-Host "  $_" }
        return
    }
    Write-Host "ok   $Name -> $($png.FullName)"
}

$shadowParams = New-Params 'debug_shadow' @{ 'debug.view' = 'shadow' }
$cascadeParams = New-Params 'debug_cascade' @{ 'debug.view' = 'cascade' }
$cookieParams = New-Params 'cookie' @{ 'light.main_cookie' = '1' }

Invoke-Run 'a2_default' @('--headless', '--scene', $shaft, '--params', $shaftParams)
Invoke-Run 'a2_k3_close_lamp' @('--headless', '--scene', $shaft, '--params', $shaftParams, '--camera', 'k3_close_lamp')
Invoke-Run 'a2_sun' @('--headless', '--scene', $shaft, '--params', $shaftParams, '--cam', $sunCamera)
Invoke-Run 'a2_debug_shadow' @('--headless', '--scene', $shaft, '--params', $shadowParams)
Invoke-Run 'a2_debug_cascade' @('--headless', '--scene', $shaft, '--params', $cascadeParams)
Invoke-Run 'a2_sun_debug_shadow' @('--headless', '--scene', $shaft, '--params', $shadowParams, '--cam', $sunCamera)
Invoke-Run 'a2_sun_debug_cascade' @('--headless', '--scene', $shaft, '--params', $cascadeParams, '--cam', $sunCamera)
Invoke-Run 'a2_cookie' @('--headless', '--scene', $shaft, '--params', $cookieParams, '--cam', $sunCamera)

# louver.openness hot reload: window run with the cookie params, openness 0.6 -> 0.2 while it runs.
$reloadParams = New-Params 'cookie_hotreload' @{ 'light.main_cookie' = '1' }
$reloadDir = Join-Path $Out 'a2_cookie_hotreload'
if (Test-Path $reloadDir) { Remove-Item -Recurse -Force $reloadDir }
New-Item -ItemType Directory -Force $reloadDir | Out-Null
$stdout = Join-Path $reloadDir 'log.txt'
$stderr = Join-Path $reloadDir 'stderr.txt'
$arguments = @($visibility, '--scene', "`"$shaft`"", '--params', "`"$reloadParams`"", '--cam', $sunCamera, '--frames', '1600', '--out', "`"$reloadDir`"")
$process = Start-Process -FilePath $Exe -ArgumentList $arguments -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru -NoNewWindow
# The file is watched once the window line is out; an edit while the scene still loads would go unnoticed.
for ($i = 0; $i -lt 300 -and -not $process.HasExited -and -not (Select-String -Path $stdout -SimpleMatch 'window: ' -Quiet); $i++) { Start-Sleep -Milliseconds 100 }
Start-Sleep -Seconds 1
[IO.File]::WriteAllText($reloadParams, ([IO.File]::ReadAllText($reloadParams) -replace '(?m)^louver\.openness = .*$', 'louver.openness = 0.2'))
$process.WaitForExit()
$regenerated = @(Get-Content $stdout | Select-String -SimpleMatch 'openness 0.2').Count -gt 0
if ($process.ExitCode -ne 0 -or -not $regenerated -or -not (Test-Path (Join-Path $reloadDir 'window.png'))) {
    $failures.Add("a2_cookie_hotreload (exit $($process.ExitCode), regenerated=$regenerated)")
    Write-Host "FAIL a2_cookie_hotreload (exit $($process.ExitCode), regenerated=$regenerated)"
    Get-Content $stdout, $stderr | ForEach-Object { Write-Host "  $_" }
}
else {
    Write-Host "ok   a2_cookie_hotreload -> $(Join-Path $reloadDir 'window.png')"
    Get-Content $stdout | Select-String -SimpleMatch 'cookie:', 'params reloaded' | ForEach-Object { Write-Host "       $($_.Line)" }
}

Invoke-Run 'a2_window' @($visibility, '--scene', $shaft, '--params', $shaftParams, '--frames', '120')
if (Test-Path $helmet) {
    Invoke-Run 'helmet' @('--headless', '--scene', $helmet)
    Invoke-Run 'helmet_front' @('--headless', '--scene', $helmet, '--cam', $helmetCamera)
    Invoke-Run 'helmet_window' @($visibility, '--scene', $helmet, '--cam', $helmetCamera, '--frames', '120')
}
else {
    Write-Host "skip helmet: $helmet not found (run tools/fetch-samples.ps1)"
}

if ($failures.Count -gt 0) {
    Write-Host "verify-shadow-texture: FAILED: $($failures -join ', ')"
    exit 1
}
Write-Host "verify-shadow-texture: pass -> $Out"
exit 0
