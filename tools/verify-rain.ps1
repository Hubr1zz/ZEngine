#requires -Version 7
<#
.SYNOPSIS
  Rain wetness verification (docs/雨淋潮湿.md) for the rainyard scene: weather sheets, debug view, determinism, GPU timing.
  One command.
.DESCRIPTION
  Builds ZTestbed (Release), writes params copies of testbed/assets/rainyard.params to <Out>/params (palette and particle
  type paths made absolute) with rain.state overrides, and renders rainyard headless at 1280x720:
  - <Out>/compare/<camera>.png, 3x2: dry / raining (soaked, puddles) / 30 s after the rain / 2 min after the rain /
    rain debug view (r rain wetness, g puddle, b droplets) / rain.enabled = 0. Cameras: default, close (droplets).
  - Determinism: raining twice must give byte-identical frames.
  - rain.enabled = 0 must match the scene with every rain key removed (the off path changes nothing), except for
    rain.moisture_*, which make the surface damp without rain (docs/渲染收尾.md 3.2).
  - GPU timing: --bench (300 frames) at 1920x1080, rain on (raining) vs off -> <Out>/bench.txt (lighting and particle
    pass; D15 budget ~3 ms for the whole frame).
  Exit 1 when a run or check fails.
#>
param([string]$Out = 'out/rain/verify')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'gpu-lock.ps1')
if (-not (Test-GpuLock)) { Invoke-WithGpuLock $PSCommandPath $PSBoundParameters }
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$Out = [IO.Path]::GetFullPath((Join-Path $root $Out))
$assets = Join-Path $root 'testbed/assets'
$yardParams = Join-Path $assets 'rainyard.params'
$paramsDir = Join-Path $Out 'params'
$compareDir = Join-Path $Out 'compare'
New-Item -ItemType Directory -Force $paramsDir, $compareDir | Out-Null
$failures = [Collections.Generic.List[string]]::new()

$build = & dotnet build (Join-Path $root 'testbed/ZTestbed/ZTestbed.csproj') -c Release -v q -nologo 2>&1
if ($LASTEXITCODE -ne 0) {
    $build | ForEach-Object { Write-Host "  $_" }
    Write-Host 'verify-rain: build failed'
    exit 1
}
$exe = Join-Path $root 'testbed/ZTestbed/bin/Release/net10.0/ZTestbed.exe'

function Set-Key([string]$Text, [string]$Key, [string]$Value) {
    $pattern = '(?m)^' + [regex]::Escape($Key) + ' = .*$'
    if ($Text -notmatch $pattern) { return $Text.TrimEnd() + "`n$Key = $Value`n" }
    return [regex]::Replace($Text, $pattern, "$Key = $Value")
}

function New-Params([string]$Name, [hashtable]$Overrides, [switch]$NoRain) {
    $text = [IO.File]::ReadAllText($yardParams)
    $text = Set-Key $text 'scene.palette_open' (Join-Path $assets 'palettes/a2_shaft.open.palette')
    $text = Set-Key $text 'scene.palette_closed' (Join-Path $assets 'palettes/a2_shaft.closed.palette')
    $text = Set-Key $text 'particle.types' (Join-Path $assets 'particles')
    if ($NoRain) { $text = [regex]::Replace($text, '(?m)^rain\.(?!moisture_).*\r?\n', '') }
    foreach ($key in $Overrides.Keys) { $text = Set-Key $text $key $Overrides[$key] }
    $path = Join-Path $paramsDir "$Name.params"
    [IO.File]::WriteAllText($path, $text)
    return $path
}

function Add-Failure([string]$Message, $Log) {
    $failures.Add($Message)
    Write-Host "FAIL $Message"
    $Log | ForEach-Object { Write-Host "  $_" }
}

# Runs ZTestbed headless into <Out>/<Name>; returns the directory, or $null on failure.
function Invoke-Run([string]$Name, [string]$Params, [string[]]$Arguments) {
    $dir = Join-Path $Out $Name
    if (Test-Path $dir) { Remove-Item -Recurse -Force $dir }
    New-Item -ItemType Directory -Force $dir | Out-Null
    $log = & $exe @(@('--headless', '--scene', (Join-Path $assets 'rainyard.scene'), '--params', $Params, '--out', $dir) + $Arguments) 2>&1
    $code = $LASTEXITCODE
    $log | Set-Content (Join-Path $dir 'log.txt')
    if ($code -ne 0 -or -not (Test-Path (Join-Path $dir 'frame.png'))) {
        Add-Failure "$Name (exit $code)" $log
        return $null
    }
    Write-Host "ok   $Name -> $dir"
    return $dir
}

$variants = [ordered]@{
    dry = New-Params 'dry' @{ 'rain.state' = '0 0 0 0' }
    raining = New-Params 'raining' @{ 'rain.state' = '1 1 0.8 0' }
    after30s = New-Params 'after30s' @{ 'rain.state' = '0 0.72 0.72 30' }
    after2min = New-Params 'after2min' @{ 'rain.state' = '0 0.26 0.55 120' }
    debug = New-Params 'debug' @{ 'rain.state' = '1 1 0.8 0'; 'debug.view' = 'rain' }
    off = New-Params 'off' @{ 'rain.enabled' = '0' }
}
$norain = New-Params 'norain' @{} -NoRain
$size = @('--size', '1280x720', '--frames', '30')
$report = [Collections.Generic.List[string]]::new()

foreach ($view in @(@{ Key = 'default'; Args = @() }, @{ Key = 'close'; Args = @('--cam', '0.5,1.3,13,10,-40') })) {
    $images = [ordered]@{}
    foreach ($name in $variants.Keys) {
        $dir = Invoke-Run "$($view.Key)/$name" $variants[$name] ($size + $view.Args)
        if ($dir) { $images[$name] = Join-Path $dir 'frame.png' }
    }
    if ($images.Count -ne $variants.Count) { continue }
    $sheet = Join-Path $compareDir "$($view.Key).png"
    $log = & python -I (Join-Path $root 'tools/montage.py') $sheet 3 '1280x720' @($images.Values) 2>&1
    if ($LASTEXITCODE -ne 0) {
        Add-Failure "compare $($view.Key)" $log
        continue
    }
    Write-Host "ok   compare $($view.Key) -> $sheet (top: dry, raining, 30 s after; bottom: 2 min after, debug, rain off)"
}

$a = Invoke-Run 'determinism/a' $variants['raining'] $size
$b = Invoke-Run 'determinism/b' $variants['raining'] $size
if ($a -and $b) {
    $hashA = (Get-FileHash (Join-Path $a 'frame.png')).Hash
    $hashB = (Get-FileHash (Join-Path $b 'frame.png')).Hash
    if ($hashA -ne $hashB) { Add-Failure "determinism: raining twice gave different frames ($hashA / $hashB)" @() }
    else { $report.Add("determinism: raining twice byte-identical ($($hashA.Substring(0, 12)))") }
}
$offRun = Invoke-Run 'offpath/off' $variants['off'] $size
$noneRun = Invoke-Run 'offpath/norain' $norain $size
if ($offRun -and $noneRun) {
    $hashOff = (Get-FileHash (Join-Path $offRun 'frame.png')).Hash
    $hashNone = (Get-FileHash (Join-Path $noneRun 'frame.png')).Hash
    if ($hashOff -ne $hashNone) { Add-Failure 'off path: rain.enabled = 0 differs from no rain keys' @() }
    else { $report.Add('off path: rain.enabled = 0 is byte-identical to no rain keys') }
}

$bench = [Collections.Generic.List[string]]::new()
$bench.Add('rainyard 1920x1080, 300 frames, GPU ms (D15 budget: ~3 ms for the whole frame on the target machine)')
$benchRuns = [ordered]@{}
foreach ($name in @('raining', 'off')) {
    $dir = Invoke-Run "bench_$name" $variants[$name] @('--size', '1920x1080', '--bench')
    if (-not $dir) { continue }
    $run = Get-Content (Join-Path $dir 'run.json') -Raw | ConvertFrom-Json
    if (-not $run.gpu_geometry_to_present_ms) {
        Add-Failure "bench_$name (no GPU timings: $($run.gpu_timing))" @()
        continue
    }
    $benchRuns[$name] = $run
    $particles = 0
    if ($run.gpu_particle_ms) { $particles = $run.gpu_particle_ms.avg }
    $bench.Add(('rain {0,-7}: lighting {1:F3}  particles {2:F3}  geometry..present {3:F3}  slots {4}' -f $name, $run.gpu_lighting_ms.avg, $particles, $run.gpu_geometry_to_present_ms.avg, $run.particle_slots))
}
if ($benchRuns['raining'] -and $benchRuns['off']) {
    $delta = $benchRuns['raining'].gpu_lighting_ms.avg - $benchRuns['off'].gpu_lighting_ms.avg
    $bench.Add(('lighting increase with rain: {0:F3} ms ({1:F1} % of 3 ms)' -f $delta, ($delta / 3 * 100)))
}
$bench | Set-Content (Join-Path $Out 'bench.txt')
$report | Set-Content (Join-Path $Out 'report.txt')
$report + $bench | ForEach-Object { Write-Host "       $_" }

if ($failures.Count -gt 0) {
    Write-Host "verify-rain: FAILED: $($failures -join ', ')"
    exit 1
}
Write-Host "verify-rain: pass -> $Out"
exit 0
