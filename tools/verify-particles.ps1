#requires -Version 7
<#
.SYNOPSIS
  D23 particle verification for a2_shaft: on/off comparison sheets, seed determinism, GPU timing. One command.
.DESCRIPTION
  Builds ZTestbed (Release), writes params copies to <Out>/params (palette and particle type paths made absolute) and
  renders a2_shaft headless at 1280x720:
  - Comparisons at the default camera and k2_look_up: particles off / on / drips only / dust only, laid out 2x2 with
    tools/montage.py -> <Out>/compare/<camera>.png (top: off, on; bottom: drips, dust), with the mean difference to off.
  - Determinism: on at --seed 7 twice (the same frame up to the blending order, tools/frame-diff.py) and --seed 8 (must differ).
  - GPU timing: --bench (300 frames) at 1920x1080 with particles on and off -> <Out>/bench.txt (particle pass avg / p95 /
    first frame incl. prewarm, slot count, geometry..present with and without particles; D15 budget ~3 ms in total).
  Exit 1 when a run or check fails.
#>
param([string]$Out = 'out/particles/verify')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'gpu-lock.ps1')
if (-not (Test-GpuLock)) { Invoke-WithGpuLock $PSCommandPath $PSBoundParameters }
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$Out = [IO.Path]::GetFullPath((Join-Path $root $Out))
$assets = Join-Path $root 'testbed/assets'
$shaft = Join-Path $assets 'a2_shaft.scene'
$shaftParams = Join-Path $assets 'a2_shaft.params'
$paramsDir = Join-Path $Out 'params'
$compareDir = Join-Path $Out 'compare'
New-Item -ItemType Directory -Force $paramsDir, $compareDir | Out-Null
$failures = [Collections.Generic.List[string]]::new()

$build = & dotnet build (Join-Path $root 'testbed/ZTestbed/ZTestbed.csproj') -c Release -v q -nologo 2>&1
if ($LASTEXITCODE -ne 0) {
    $build | ForEach-Object { Write-Host "  $_" }
    Write-Host 'verify-particles: build failed'
    exit 1
}
$exe = Join-Path $root 'testbed/ZTestbed/bin/Release/net10.0/ZTestbed.exe'

function Set-Key([string]$Text, [string]$Key, [string]$Value) {
    $pattern = '(?m)^' + [regex]::Escape($Key) + ' = .*$'
    return [regex]::Replace($Text, $pattern, "$Key = $Value")
}

function New-Params([string]$Name, [hashtable]$Overrides) {
    $text = [IO.File]::ReadAllText($shaftParams)
    $text = Set-Key $text 'scene.palette_open' (Join-Path $assets 'palettes/coal_ceramic.open.palette')
    $text = Set-Key $text 'scene.palette_closed' (Join-Path $assets 'palettes/coal_ceramic.closed.palette')
    $text = Set-Key $text 'scene.atmosphere' (Join-Path $assets 'atmos')
    $text = Set-Key $text 'particle.types' (Join-Path $assets 'particles')
    foreach ($key in $Overrides.Keys) { $text = Set-Key $text $key $Overrides[$key] }
    $path = Join-Path $paramsDir "$Name.params"
    [IO.File]::WriteAllText($path, $text)
    return $path
}

function New-Scene([string]$Name, [string]$ZeroKey) {
    $text = [IO.File]::ReadAllText($shaft)
    $changed = Set-Key $text $ZeroKey '0'
    if ($changed -eq $text) { throw "$ZeroKey is not in $shaft" }
    $path = Join-Path $paramsDir "$Name.scene"
    [IO.File]::WriteAllText($path, $changed)
    # Materials are the file of the same name beside the scene.
    Copy-Item ([IO.Path]::ChangeExtension($shaft, '.materials')) ([IO.Path]::ChangeExtension($path, '.materials'))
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
    $scene = $scenes[[IO.Path]::GetFileNameWithoutExtension($Params)] ?? $shaft
    $log = & $exe @(@('--headless', '--scene', $scene, '--params', $Params, '--out', $dir) + $Arguments) 2>&1
    $code = $LASTEXITCODE
    $log | Set-Content (Join-Path $dir 'log.txt')
    if ($code -ne 0 -or -not (Test-Path (Join-Path $dir 'frame.png'))) {
        Add-Failure "$Name (exit $code)" $log
        return $null
    }
    Write-Host "ok   $Name -> $dir"
    return $dir
}

# Mean absolute difference per channel (0..255) with tools/concept-compare.py's PNG decoder.
function Get-MeanDifference([string]$A, [string]$B) {
    $script = @'
import sys
source = open(sys.argv[1], encoding='utf-8').read().rsplit('main()', 1)[0]
cc = {}
exec(source, cc)
wa, ha, a = cc['load_png'](sys.argv[2])
wb, hb, b = cc['load_png'](sys.argv[3])
assert (wa, ha) == (wb, hb), 'size mismatch'
diffs = [abs(x - y) for ra, rb in zip(a, b) for x, y in zip(ra, rb)]
print(sum(diffs) / len(diffs), max(diffs))
'@
    $file = Join-Path $paramsDir 'meandiff.py'
    [IO.File]::WriteAllText($file, $script)
    $value = & python -I $file (Join-Path $root 'tools/concept-compare.py') $A $B 2>&1
    if ($LASTEXITCODE -ne 0) { return 'n/a' }
    $parts = ($value | Select-Object -Last 1) -split ' '
    return ('mean {0:F3}/255, max {1}' -f [double]$parts[0], $parts[1])
}

$variants = [ordered]@{
    off = New-Params 'off' @{ 'particle.enabled' = '0' }
    on = New-Params 'on' @{}
    drips = New-Params 'drips' @{}
    dust = New-Params 'dust' @{}
}
# Emitters are entities of the scene: drips and dust render a copy of it with the other emitter at rate 0.
$scenes = @{
    drips = New-Scene 'drips' 'entity.shaft_dust.emitter.rate'
    dust = New-Scene 'dust' 'entity.shaft_drips.emitter.rate'
}
$size = @('--size', '1280x720')
$report = [Collections.Generic.List[string]]::new()

foreach ($view in @(@{ Key = 'default'; Args = @() }, @{ Key = 'k2_look_up'; Args = @('--camera', 'k2_look_up') })) {
    $images = [ordered]@{}
    foreach ($name in $variants.Keys) {
        $dir = Invoke-Run "$($view.Key)/$name" $variants[$name] ($size + $view.Args)
        if ($dir) { $images[$name] = Join-Path $dir 'frame.png' }
    }
    if ($images.Count -ne 4) { continue }
    $sheet = Join-Path $compareDir "$($view.Key).png"
    $log = & python -I (Join-Path $root 'tools/montage.py') $sheet 2 '1280x720' @($images.Values) 2>&1
    if ($LASTEXITCODE -ne 0) {
        Add-Failure "compare $($view.Key)" $log
        continue
    }
    Write-Host "ok   compare $($view.Key) -> $sheet (top: off, on; bottom: drips, dust)"
    foreach ($name in @('on', 'drips', 'dust')) { $report.Add("$($view.Key): $name vs off: $(Get-MeanDifference $images[$name] $images['off'])") }
}

$seedA = Invoke-Run 'seed/7a' $variants['on'] ($size + @('--seed', '7'))
$seedB = Invoke-Run 'seed/7b' $variants['on'] ($size + @('--seed', '7'))
$seedC = Invoke-Run 'seed/8' $variants['on'] ($size + @('--seed', '8'))
if ($seedA -and $seedB -and $seedC) {
    $frames = @($seedA, $seedB, $seedC) | ForEach-Object { Join-Path $_ 'frame.png' }
    $twice = & python -I (Join-Path $root 'tools/frame-diff.py') $frames[0] $frames[1] 2>&1
    $isSame = $LASTEXITCODE -eq 0
    $other = & python -I (Join-Path $root 'tools/frame-diff.py') $frames[0] $frames[2] 2>&1
    $isOtherSame = $LASTEXITCODE -eq 0
    if (-not $isSame) { Add-Failure 'determinism: --seed 7 twice gave different frames' $twice }
    elseif ($isOtherSame) { Add-Failure 'determinism: --seed 7 and --seed 8 gave the same frame' $other }
    else { $report.Add("determinism: --seed 7 twice $twice; --seed 8 $other") }
}

$bench = [Collections.Generic.List[string]]::new()
$bench.Add('1920x1080, 300 frames, GPU ms (D15 budget: ~3 ms for the whole frame on the target machine)')
$benchRuns = @{}
foreach ($name in @('on', 'off')) {
    $dir = Invoke-Run "bench_$name" $variants[$name] @('--size', '1920x1080', '--bench')
    if (-not $dir) { continue }
    $run = Get-Content (Join-Path $dir 'run.json') -Raw | ConvertFrom-Json
    if (-not $run.gpu_geometry_to_present_ms) {
        Add-Failure "bench_$name (no GPU timings: $($run.gpu_timing))" @()
        continue
    }
    $benchRuns[$name] = $run
}
if ($benchRuns['on'] -and $benchRuns['on'].gpu_particle_ms) {
    $p = $benchRuns['on'].gpu_particle_ms
    $sim = $benchRuns['on'].gpu_particle_sim_ms.avg
    $draw = $benchRuns['on'].gpu_particle_draw_ms.avg
    $bench.Add(('particles: avg {0:F3} (sim {5:F3}, draw {6:F3})  p95 {1:F3}  max {2:F3}  first frame (prewarm) {3:F3}  slots {4}' -f $p.avg, $p.p95, $p.max, $p.first, $benchRuns['on'].particle_slots, $sim, $draw))
}
foreach ($name in @('on', 'off')) {
    if (-not $benchRuns[$name]) { continue }
    $run = $benchRuns[$name]
    $bench.Add(('particles {0,-3}: shadow {1:F3}  geometry..present {2:F3}  lighting {3:F3}  froxel+fog+bloom {4:F3}  taa {5:F3}' -f $name, $run.gpu_shadow_ms.avg, $run.gpu_geometry_to_present_ms.avg, $run.gpu_lighting_ms.avg, $run.gpu_froxel_fog_apply_bloom_ms.avg, $run.gpu_taa_ms.avg))
}
$bench | Set-Content (Join-Path $Out 'bench.txt')
$report | Set-Content (Join-Path $Out 'report.txt')
$report + $bench | ForEach-Object { Write-Host "       $_" }

if ($failures.Count -gt 0) {
    Write-Host "verify-particles: FAILED: $($failures -join ', ')"
    exit 1
}
Write-Host "verify-particles: pass -> $Out"
exit 0
