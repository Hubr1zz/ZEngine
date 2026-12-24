#requires -Version 7
<#
.SYNOPSIS
  Atmosphere (froxel fog, bloom, shoulder tone map, probes) verification renders for one ZTestbed build (JIT or AOT),
  written to <Out>/<name>/.
.DESCRIPTION
  a2_shaft headless with testbed/assets/a2_shaft.params at 1280x720:
  - k2_look_up, k1 (default camera), k3_close_lamp, the sunlit walkway view (--cam 12,16,-24,120,-25); k2 at
    louver.openness 0; debug.view fog, volumetric, indirect and probe_validity at k2.
  - Style sweep (spec 13.5): k2 at 836x470 for edge softness (shadow.edge_softness = vol.edge_softness) 0 / 0.5 / 1
    (rows) x stepping (palette.stepping = vol.sun_stepping = vol.lamp_stepping) 0 / 0.5 / 1 (columns), other params
    default, laid out with tools/montage.py -> <CompareOut>/sweep_k2.png (cells in <Out>/sweep/e<edge>_s<stepping>).
  - Temporal reprojection: --cam at k2 to --cam-to 1 m along +X and 10 deg of yaw, --frames 60 --save-every 20
    (frame_0020/40/60.png), plus a single converged frame at the end pose (temporal_end). The mean absolute difference
    between frame_0060 and temporal_end must stay below 2/255 per channel (history follows the camera, no ghost).
  - Bake: a2_k2 with a fresh --bake-dir (uncached bake) and again (cache hit); both times are printed.
  - Window --frames 120 at k2; fog.density hot reload: a window run at k2 on a params copy, fog.density raised after
    3 s (log "params reloaded", window.png must differ from the plain k2 window capture), the copy restored afterwards.
  - --bench (300 frames, GPU timestamps) at k1, k2, k3: per-pass GPU ms written to <Out>/bench.txt.
  - TAA (<Out>/taa): k2 with taa.enabled 1 and 0, zoom sheet crops_k2.png (railings, louver, lamp wall dither, stair
    edge, shadowed wall; left = off, right = on, x3) via tools/taa-crops.py; the temporal run above with TAA on and off
    (taa/temporal_on|off + converged end poses: ghosting = mean |frame_0060 - end|, must stay below 2/255 with TAA on);
    a fast variant (same move in 10 frames, reported); static flicker = |frame 23 - frame 24| at k2 (reported); TAA off
    byte identity: when out/s1-atmos/taa_identity/reference exists (renders of the build before TAA), k1/k2/k3 and the
    6-frame moving run are re-rendered with its params (no taa.* keys = TAA off) and compared. Since stage D (spec 13:
    r03 palette files referenced by those params, soft stair instead of floor steps, per-component fog hue) the output
    differs on purpose, so the comparison is reported, not enforced. (The reference is a JIT build on an AVX2 CPU; Native
    AOT CPU float math differs in the last bits anyway.)
    Results in <Out>/taa/taa.txt.
  Generated params go to <Out>/params. Exit 1 when any run fails.
#>
param(
    [string]$Exe = 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe',
    [string]$Out = 'out/s1-atmos/jit',
    [string]$CompareOut = 'out/s1-atmos',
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
$CompareOut = [IO.Path]::GetFullPath((Join-Path $root $CompareOut))
$shaft = Join-Path $root 'testbed/assets/a2_shaft.scene'
$shaftParams = Join-Path $root 'testbed/assets/a2_shaft.params'
$sunCamera = '12,16,-24,120,-25'
# k2_look_up as a --cam pose (glTF node: position 12.5, 1.2, -6, yaw -10.12, pitch 44.14).
$k2Pose = '12.5,1.2,-6,-10.12,44.14'
$k2MovedPose = '13.5,1.2,-6,-0.12,44.14'
$size = @('--size', '1280x720')
$paramsDir = Join-Path $Out 'params'
New-Item -ItemType Directory -Force $paramsDir, $CompareOut | Out-Null
$failures = [Collections.Generic.List[string]]::new()

function Set-Key([string]$Text, [string]$Key, [string]$Value) {
    $pattern = '(?m)^' + [regex]::Escape($Key) + ' = .*$'
    return [regex]::Replace($Text, $pattern, "$Key = $Value")
}

# Params copies live in <Out>/params, so palette paths are made absolute.
function New-Params([string]$Name, [hashtable]$Overrides) {
    $text = [IO.File]::ReadAllText($shaftParams)
    $assets = Join-Path $root 'testbed/assets'
    $text = Set-Key $text 'scene.palette_open' (Join-Path $assets 'palettes/coal_ceramic.open.palette')
    $text = Set-Key $text 'scene.palette_closed' (Join-Path $assets 'palettes/coal_ceramic.closed.palette')
    $text = Set-Key $text 'scene.atmosphere' (Join-Path $assets 'atmos')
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

# Runs ZTestbed into <Out>/<Name>; returns the directory, or $null on failure.
function Invoke-Run([string]$Name, [string[]]$Arguments) {
    $dir = Join-Path $Out $Name
    if (Test-Path $dir) { Remove-Item -Recurse -Force $dir }
    New-Item -ItemType Directory -Force $dir | Out-Null
    $log = & $Exe @(@('--out', $dir) + $Arguments) 2>&1
    $code = $LASTEXITCODE
    $log | Set-Content (Join-Path $dir 'log.txt')
    $png = Get-ChildItem $dir -Filter '*.png' | Select-Object -First 1
    if ($code -ne 0 -or -not $png) {
        Add-Failure "$Name (exit $code)" $log
        return $null
    }
    Write-Host "ok   $Name -> $dir"
    return $dir
}

# Difference of two same-size PNGs with tools/concept-compare.py's PNG decoder: mean absolute difference per channel
# (0..255), largest channel difference, percentage of channels differing by more than 8; $null on failure.
function Get-DifferenceStats([string]$A, [string]$B) {
    $script = @'
import sys
source = open(sys.argv[1], encoding='utf-8').read().rsplit('main()', 1)[0]
cc = {}
exec(source, cc)
load_png = cc['load_png']
wa, ha, a = load_png(sys.argv[2])
wb, hb, b = load_png(sys.argv[3])
assert (wa, ha) == (wb, hb), 'size mismatch'
diffs = [abs(x - y) for ra, rb in zip(a, b) for x, y in zip(ra, rb)]
print(sum(diffs) / len(diffs), max(diffs), 100 * sum(1 for d in diffs if d > 8) / len(diffs))
'@
    $file = Join-Path $paramsDir 'meandiff.py'
    [IO.File]::WriteAllText($file, $script)
    $value = & python -I $file (Join-Path $root 'tools/concept-compare.py') $A $B 2>&1
    if ($LASTEXITCODE -ne 0) { return $null }
    $parts = ($value | Select-Object -Last 1) -split ' '
    return [pscustomobject]@{ Mean = [double]$parts[0]; Max = [int]$parts[1]; Over8 = [double]$parts[2] }
}

function Get-MeanDifference([string]$A, [string]$B) {
    $stats = Get-DifferenceStats $A $B
    if ($null -eq $stats) { return $null }
    return $stats.Mean
}

function Format-Difference($Stats) {
    if ($null -eq $Stats) { return 'n/a' }
    return ('mean {0:F3}/255, max {1}, {2:F3}% of channels > 8' -f $Stats.Mean, $Stats.Max, $Stats.Over8)
}

$a2 = @('--headless', '--scene', $shaft, '--params', $shaftParams) + $size
$closed = New-Params 'closed' @{ 'louver.openness' = '0' }

Invoke-Run 'a2_k2' ($a2 + @('--camera', 'k2_look_up')) | Out-Null
Invoke-Run 'a2_k1' $a2 | Out-Null
Invoke-Run 'a2_k3_close_lamp' ($a2 + @('--camera', 'k3_close_lamp')) | Out-Null
Invoke-Run 'a2_sun' ($a2 + @('--cam', $sunCamera)) | Out-Null
Invoke-Run 'a2_k2_closed' (@('--headless', '--scene', $shaft, '--params', $closed, '--camera', 'k2_look_up') + $size) | Out-Null
foreach ($view in @('fog', 'volumetric', 'indirect', 'probe_validity')) {
    $viewParams = New-Params "debug_$view" @{ 'debug.view' = $view }
    Invoke-Run "a2_k2_debug_$view" (@('--headless', '--scene', $shaft, '--params', $viewParams, '--camera', 'k2_look_up') + $size) | Out-Null
}

# Style sweep: rows = edge softness, columns = stepping.
$sweepCells = [Collections.Generic.List[string]]::new()
foreach ($edge in @('0', '0.5', '1')) {
    foreach ($stepping in @('0', '0.5', '1')) {
        $name = "e$($edge)_s$($stepping)"
        $overrides = @{ 'shadow.edge_softness' = $edge; 'vol.edge_softness' = $edge; 'palette.stepping' = $stepping; 'vol.sun_stepping' = $stepping; 'vol.lamp_stepping' = $stepping }
        $sweepParams = New-Params "sweep_$name" $overrides
        $dir = Invoke-Run "sweep/$name" @('--headless', '--scene', $shaft, '--params', $sweepParams, '--camera', 'k2_look_up', '--size', '836x470')
        if ($dir) { $sweepCells.Add((Join-Path $dir 'frame.png')) }
    }
}
if ($sweepCells.Count -eq 9) {
    $target = Join-Path $CompareOut 'sweep_k2.png'
    $log = & python -I (Join-Path $root 'tools/montage.py') $target 3 '836x470' @sweepCells 2>&1
    if ($LASTEXITCODE -ne 0) { Add-Failure 'sweep_k2' $log }
    else { Write-Host "ok   sweep_k2 -> $target (rows: edge softness 0 / 0.5 / 1, columns: stepping 0 / 0.5 / 1)" }
}

# Temporal reprojection: a 1 m move plus a 10 deg turn over 60 frames, compared with a converged frame at the end pose.
$temporal = Invoke-Run 'a2_temporal' ($a2 + @('--cam', $k2Pose, '--cam-to', $k2MovedPose, '--frames', '60', '--save-every', '20'))
$temporalEnd = Invoke-Run 'a2_temporal_end' ($a2 + @('--cam', $k2MovedPose))
if ($temporal -and $temporalEnd) {
    $last = Join-Path $temporal 'frame_0060.png'
    $difference = $null
    if (Test-Path $last) { $difference = Get-MeanDifference $last (Join-Path $temporalEnd 'frame.png') }
    if ($null -eq $difference -or $difference -ge 2.0) {
        Add-Failure "a2_temporal (mean difference to the converged end frame: $difference)" @()
    }
    else {
        Write-Host ("ok   a2_temporal: frame_0060 vs converged end pose, mean |diff| {0:F3}/255 per channel" -f $difference)
    }
}

# Probe bake: uncached into a fresh folder, then the cache hit.
$bakeDir = Join-Path $Out 'bake'
if (Test-Path $bakeDir) { Remove-Item -Recurse -Force $bakeDir }
foreach ($name in @('a2_bake_uncached', 'a2_bake_cached')) {
    $dir = Invoke-Run $name ($a2 + @('--camera', 'k2_look_up', '--bake-dir', $bakeDir))
    if ($dir) { Get-Content (Join-Path $dir 'log.txt') | Select-String '^probes: (baked .* in|cache hit)' | ForEach-Object { Write-Host "       $($_.Line)" } }
}

$window = Invoke-Run 'a2_k2_window' @($visibility, '--scene', $shaft, '--params', $shaftParams, '--camera', 'k2_look_up', '--frames', '120')

# fog.density hot reload on a params copy: raised while it runs, the copy restored after the run.
$reloadParams = New-Params 'fog_hotreload' @{}
$original = [IO.File]::ReadAllText($reloadParams)
$reloadDir = Join-Path $Out 'a2_fog_hotreload'
if (Test-Path $reloadDir) { Remove-Item -Recurse -Force $reloadDir }
New-Item -ItemType Directory -Force $reloadDir | Out-Null
$stdout = Join-Path $reloadDir 'log.txt'
$stderr = Join-Path $reloadDir 'stderr.txt'
$arguments = @($visibility, '--scene', "`"$shaft`"", '--params', "`"$reloadParams`"", '--camera', 'k2_look_up', '--frames', '1600', '--out', "`"$reloadDir`"")
$process = Start-Process -FilePath $Exe -ArgumentList $arguments -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru -NoNewWindow
# The file is watched once the window line is out; an edit while the scene still loads would go unnoticed.
for ($i = 0; $i -lt 300 -and -not $process.HasExited -and -not (Select-String -Path $stdout -SimpleMatch 'window: ' -Quiet); $i++) { Start-Sleep -Milliseconds 100 }
Start-Sleep -Seconds 1
[IO.File]::WriteAllText($reloadParams, (Set-Key $original 'fog.density' '0.02'))
$process.WaitForExit()
[IO.File]::WriteAllText($reloadParams, $original)
$reloaded = @(Get-Content $stdout | Select-String -SimpleMatch 'params reloaded').Count -gt 0
$reloadPng = Join-Path $reloadDir 'window.png'
# With TAA the two captures differ slightly anyway (other jitter / IGN phase), so the reload must change the image clearly.
$changed = $false
$reloadDifference = $null
if ((Test-Path $reloadPng) -and $window) {
    $reloadDifference = Get-MeanDifference $reloadPng (Join-Path $window 'window.png')
    $changed = $null -ne $reloadDifference -and $reloadDifference -ge 2.0
}
if ($process.ExitCode -ne 0 -or -not $reloaded -or -not $changed) {
    Add-Failure "a2_fog_hotreload (exit $($process.ExitCode), reloaded=$reloaded, changed=$changed, mean |diff| $reloadDifference)" (Get-Content $stdout, $stderr)
}
else {
    Write-Host ("ok   a2_fog_hotreload -> $reloadPng (mean |diff| to a2_k2_window {0:F2}/255; params copy restored)" -f $reloadDifference)
    Get-Content $stdout | Select-String -SimpleMatch 'params reloaded' | ForEach-Object { Write-Host "       $($_.Line)" }
}

# TAA (spec 12.7): on / off at k2 with a zoom sheet, ghosting and flicker numbers, TAA off byte identity.
$taaDir = Join-Path $Out 'taa'
New-Item -ItemType Directory -Force $taaDir | Out-Null
$taaReport = [Collections.Generic.List[string]]::new()
$taaOn = New-Params 'taa_on' @{ 'taa.enabled' = '1' }
$taaOff = New-Params 'taa_off' @{ 'taa.enabled' = '0' }
$onK2 = Invoke-Run 'taa/k2_on' (@('--headless', '--scene', $shaft, '--params', $taaOn, '--camera', 'k2_look_up') + $size)
$offK2 = Invoke-Run 'taa/k2_off' (@('--headless', '--scene', $shaft, '--params', $taaOff, '--camera', 'k2_look_up') + $size)
if ($onK2 -and $offK2) {
    # Regions (x,y,w,h at 1280x720): right railing + stair, louver opening, lamp wall (ramp-seam / local shadow dither),
    # left stair edge, dark wall behind the right railing (PCF dither).
    $regions = @('880,410,200,130', '960,100,200,130', '290,440,200,130', '100,300,200,130', '885,440,90,70')
    $sheet = Join-Path $taaDir 'crops_k2.png'
    $log = & python -I (Join-Path $root 'tools/taa-crops.py') (Join-Path $offK2 'frame.png') (Join-Path $onK2 'frame.png') $sheet 3 @regions 2>&1
    if ($LASTEXITCODE -ne 0) { Add-Failure 'taa crops' $log }
    else {
        Write-Host "ok   taa crops -> $sheet"
        $log | ForEach-Object { $taaReport.Add("crops: $_") }
    }
}
foreach ($mode in @(@{ Name = 'on'; Params = $taaOn }, @{ Name = 'off'; Params = $taaOff })) {
    $base = @('--headless', '--scene', $shaft, '--params', $mode.Params) + $size
    $moving = Invoke-Run "taa/temporal_$($mode.Name)" ($base + @('--cam', $k2Pose, '--cam-to', $k2MovedPose, '--frames', '60', '--save-every', '20'))
    $fast = Invoke-Run "taa/temporal_fast_$($mode.Name)" ($base + @('--cam', $k2Pose, '--cam-to', $k2MovedPose, '--frames', '10', '--save-every', '10'))
    $end = Invoke-Run "taa/temporal_end_$($mode.Name)" ($base + @('--cam', $k2MovedPose))
    if (-not ($moving -and $fast -and $end)) { continue }
    $endPng = Join-Path $end 'frame.png'
    $ghost = Get-DifferenceStats (Join-Path $moving 'frame_0060.png') $endPng
    $fastGhost = Get-DifferenceStats (Join-Path $fast 'frame_0010.png') $endPng
    $taaReport.Add("taa $($mode.Name): ghosting (60-frame move, frame_0060 vs converged end pose): $(Format-Difference $ghost)")
    $taaReport.Add("taa $($mode.Name): ghosting (10-frame move, frame_0010 vs converged end pose): $(Format-Difference $fastGhost)")
    if ($mode.Name -eq 'on' -and ($null -eq $ghost -or $ghost.Mean -ge 2.0)) { Add-Failure "taa/temporal_on (mean difference to the converged end frame: $($ghost.Mean))" @() }
}
$static = Invoke-Run 'taa/static_on' (@('--headless', '--scene', $shaft, '--params', $taaOn, '--camera', 'k2_look_up', '--frames', '24', '--save-every', '1') + $size)
if ($static) {
    $flicker = Get-DifferenceStats (Join-Path $static 'frame_0023.png') (Join-Path $static 'frame_0024.png')
    $taaReport.Add("taa on: static flicker at k2 (frame 23 vs 24): $(Format-Difference $flicker)")
    Get-ChildItem $static -Filter 'frame_00*.png' | Where-Object { $_.Name -notin @('frame_0023.png', 'frame_0024.png') } | Remove-Item
}
# TAA off byte identity against the renders of the build before TAA (if the reference folder exists).
$reference = Join-Path $root 'out/s1-atmos/taa_identity/reference'
$referenceParams = Join-Path $reference 'a2_pre_taa.params'
if (Test-Path $referenceParams) {
    $identityRuns = @(
        @{ Name = 'k2_look_up'; Args = @('--camera', 'k2_look_up'); Images = @(, @('frame.png', 'k2_look_up.png')) }
        @{ Name = 'k1_mid_wide'; Args = @('--camera', 'k1_mid_wide'); Images = @(, @('frame.png', 'k1_mid_wide.png')) }
        @{ Name = 'k3_close_lamp'; Args = @('--camera', 'k3_close_lamp'); Images = @(, @('frame.png', 'k3_close_lamp.png')) }
        @{ Name = 'moving'; Args = @('--cam', $k2Pose, '--cam-to', $k2MovedPose, '--frames', '6', '--save-every', '3'); Images = @(@('frame_0003.png', 'moving_0003.png'), @('frame_0006.png', 'moving_0006.png')) }
    )
    foreach ($run in $identityRuns) {
        $dir = Invoke-Run "taa/identity_$($run.Name)" (@('--headless', '--scene', $shaft, '--params', $referenceParams) + $size + $run.Args)
        if (-not $dir) { continue }
        $isAot = (Get-Content (Join-Path $dir 'run.json') -Raw | ConvertFrom-Json).runtime -eq 'aot'
        foreach ($pair in $run.Images) {
            $now = Join-Path $dir $pair[0]
            $then = Join-Path $reference $pair[1]
            if ((Get-FileHash $now).Hash -eq (Get-FileHash $then).Hash) {
                $taaReport.Add("taa off identity: $($pair[1]) byte-identical to the pre-TAA build")
                continue
            }
            $stats = Get-DifferenceStats $now $then
            $runtime = 'JIT'
            if ($isAot) { $runtime = 'AOT' }
            $taaReport.Add("taa off identity: $($pair[1]) differs from the pre-TAA build ($runtime; expected since stage D changed palette, stepping and fog hue; not enforced): $(Format-Difference $stats)")
        }
    }
}
else {
    $taaReport.Add("taa off identity: skipped ($reference not found)")
}
$taaReport | Set-Content (Join-Path $taaDir 'taa.txt')
$taaReport | ForEach-Object { Write-Host "       $_" }

# GPU timings (300 frames each).
$bench = [Collections.Generic.List[string]]::new()
$bench.Add('camera  shadow  main(geo..present)  lighting  froxel  fog_apply  taa    bloom  atmosphere(sum)  froxel_converge  frame_avg   (GPU ms, avg; atmosphere = froxel + fog_apply + bloom)')
foreach ($view in @(@{ Key = 'k1'; Camera = 'k1_mid_wide' }, @{ Key = 'k2'; Camera = 'k2_look_up' }, @{ Key = 'k3'; Camera = 'k3_close_lamp' })) {
    $dir = Invoke-Run "bench_$($view.Key)" ($a2 + @('--camera', $view.Camera, '--bench'))
    if (-not $dir) { continue }
    $run = Get-Content (Join-Path $dir 'run.json') -Raw | ConvertFrom-Json
    if (-not $run.gpu_froxel_ms) {
        Add-Failure "bench_$($view.Key) (no GPU timings: $($run.gpu_timing))" @()
        continue
    }
    $bench.Add(('{0,-7} {1,6:F3}  {2,18:F3}  {3,8:F3}  {4,6:F3}  {5,9:F3}  {6,5:F3}  {7,5:F3}  {8,15:F3}  {9,15:F3}  {10,9:F3}  taa {11}' -f $view.Key, $run.gpu_shadow_ms.avg, $run.gpu_geometry_to_present_ms.avg, $run.gpu_lighting_ms.avg, $run.gpu_froxel_ms.avg, $run.gpu_fog_apply_ms.avg, $run.gpu_taa_ms.avg, $run.gpu_bloom_ms.avg, $run.gpu_froxel_fog_apply_bloom_ms.avg, $run.gpu_froxel_converge_ms, $run.frame_ms.avg, $run.taa))
}
$bench | Set-Content (Join-Path $Out 'bench.txt')
$bench | ForEach-Object { Write-Host "       $_" }

if ($failures.Count -gt 0) {
    Write-Host "verify-fog-vol: FAILED: $($failures -join ', ')"
    exit 1
}
Write-Host "verify-fog-vol: pass -> $Out"
exit 0
