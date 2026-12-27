#requires -Version 7
<#
.SYNOPSIS
  Post settings by region (docs/预研规划.md 第 5 节"渲染路线图"; post.vignette, post_zone): pictures and GPU timing. One command.
.DESCRIPTION
  Builds ZTestbed (Release) and renders headless at 1280x720:
  - <Out>/compare/zone.png, 3x2: the three_rooms world, whose corridor region holds a post_zone (vignette 0.45).
    Top: hall (outside the zone) / in the doorway (1 m outside the box, half weight) / corridor (inside).
    Bottom: the same three as debug.view = vignette (white = untouched).
  - <Out>/compare/scene.png, 3x1: a2_shaft with post.vignette = 0 (as committed) / 0.5 / 0.5 as debug view.
  - Off path: post.vignette = 0 with other inner / outer values must give the same picture as the committed
    params, up to the blending order of the particles (tools/frame-diff.py).
  - GPU timing: a2_shaft --bench (300 frames) at 1920x1080, vignette and dither off vs on -> <Out>/bench.txt
    (present pass; D15 budget ~3 ms for the whole frame).
  Exit 1 when a run or check fails.
#>
param([string]$Out = 'out/post/verify')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'gpu-lock.ps1')
if (-not (Test-GpuLock)) { Invoke-WithGpuLock $PSCommandPath $PSBoundParameters }
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$Out = [IO.Path]::GetFullPath((Join-Path $root $Out))
$assets = Join-Path $root 'testbed/assets'
$paramsDir = Join-Path $Out 'params'
$compareDir = Join-Path $Out 'compare'
New-Item -ItemType Directory -Force $paramsDir, $compareDir | Out-Null
$failures = [Collections.Generic.List[string]]::new()

$build = & dotnet build (Join-Path $root 'testbed/ZTestbed/ZTestbed.csproj') -c Release -v q -nologo 2>&1
if ($LASTEXITCODE -ne 0) {
    $build | ForEach-Object { Write-Host "  $_" }
    Write-Host 'verify-post: build failed'
    exit 1
}
$exe = Join-Path $root 'testbed/ZTestbed/bin/Release/net10.0/ZTestbed.exe'

function Set-Key([string]$Text, [string]$Key, [string]$Value) {
    $pattern = '(?m)^' + [regex]::Escape($Key) + ' = .*$'
    if ($Text -notmatch $pattern) { return $Text.TrimEnd() + "`n$Key = $Value`n" }
    return [regex]::Replace($Text, $pattern, "$Key = $Value")
}

# A copy of a params file with overrides; paths relative to the original are made absolute.
function New-Params([string]$Source, [string]$Name, [hashtable]$Overrides) {
    $text = [IO.File]::ReadAllText($Source)
    $folder = Split-Path -Parent $Source
    foreach ($key in @('scene.palette_open', 'scene.palette_closed', 'scene.atmosphere', 'particle.types')) {
        if ($text -match ('(?m)^' + [regex]::Escape($key) + ' = (.*)$')) {
            $value = $Matches[1].Trim()
            if ($value -ne 'default') { $text = Set-Key $text $key ([IO.Path]::GetFullPath((Join-Path $folder $value))) }
        }
    }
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
function Invoke-Run([string]$Name, [string]$Scene, [string]$Params, [string[]]$Arguments) {
    $dir = Join-Path $Out $Name
    if (Test-Path $dir) { Remove-Item -Recurse -Force $dir }
    New-Item -ItemType Directory -Force $dir | Out-Null
    $log = & $exe @(@('--headless', '--scene', $Scene, '--params', $Params, '--out', $dir) + $Arguments) 2>&1
    $code = $LASTEXITCODE
    $log | Set-Content (Join-Path $dir 'log.txt')
    if ($code -ne 0 -or -not (Test-Path (Join-Path $dir 'frame.png'))) {
        Add-Failure "$Name (exit $code)" $log
        return $null
    }
    Write-Host "ok   $Name -> $dir"
    return $dir
}

function Join-Sheet([string]$Name, [int]$Columns, [string[]]$Images, [string]$Legend) {
    $sheet = Join-Path $compareDir "$Name.png"
    $log = & python -I (Join-Path $root 'tools/montage.py') $sheet $Columns '1280x720' @($Images) 2>&1
    if ($LASTEXITCODE -ne 0) {
        Add-Failure "compare $Name" $log
        return
    }
    Write-Host "ok   compare $Name -> $sheet ($Legend)"
}

$size = @('--size', '1280x720')
$report = [Collections.Generic.List[string]]::new()

# 1. The corridor zone of the three_rooms world, from three places.
$world = Join-Path $assets 'worlds/three_rooms/three_rooms.world'
$worldParams = Join-Path $assets 'worlds/three_rooms/three_rooms.params'
$worldPlain = New-Params $worldParams 'world' @{}
$worldDebug = New-Params $worldParams 'world_debug' @{ 'debug.view' = 'vignette' }
$places = [ordered]@{
    hall = @('--camera', 'view_hall')
    doorway = @('--cam', '7,2.2,0,-90,-4')
    corridor = @('--camera', 'view_corridor')
}
$images = [Collections.Generic.List[string]]::new()
foreach ($variant in @(@{ Key = 'picture'; Params = $worldPlain }, @{ Key = 'debug'; Params = $worldDebug })) {
    foreach ($place in $places.Keys) {
        $dir = Invoke-Run "zone/$($variant.Key)_$place" $world $variant.Params ($size + $places[$place])
        if ($dir) { $images.Add((Join-Path $dir 'frame.png')) }
    }
}
if ($images.Count -eq 6) { Join-Sheet 'zone' 3 $images 'top: hall, doorway, corridor; bottom: the same as debug.view = vignette' }

# 2. The scene value on a2_shaft.
$shaft = Join-Path $assets 'a2_shaft.scene'
$shaftParams = Join-Path $assets 'a2_shaft.params'
$variants = [ordered]@{
    off = New-Params $shaftParams 'shaft_off' @{}
    on = New-Params $shaftParams 'shaft_on' @{ 'post.vignette' = '0.5' }
    debug = New-Params $shaftParams 'shaft_debug' @{ 'post.vignette' = '0.5'; 'debug.view' = 'vignette' }
}
$images = [Collections.Generic.List[string]]::new()
$runs = @{}
foreach ($name in $variants.Keys) {
    $dir = Invoke-Run "scene/$name" $shaft $variants[$name] $size
    if ($dir) {
        $images.Add((Join-Path $dir 'frame.png'))
        $runs[$name] = $dir
    }
}
if ($images.Count -eq 3) { Join-Sheet 'scene' 3 $images 'a2_shaft: post.vignette 0, 0.5, 0.5 as debug view' }

# 3. Off path: strength 0 ignores the other keys.
$shape = Invoke-Run 'offpath/shape' $shaft (New-Params $shaftParams 'shaft_shape' @{ 'post.vignette_inner' = '0.1'; 'post.vignette_outer' = '0.6' }) $size
if ($shape -and $runs['off']) {
    $difference = & python -I (Join-Path $root 'tools/frame-diff.py') (Join-Path $runs['off'] 'frame.png') (Join-Path $shape 'frame.png') 2>&1
    if ($LASTEXITCODE -ne 0) { Add-Failure 'off path: post.vignette = 0 with other inner / outer changed the picture' $difference }
    else { $report.Add("off path: post.vignette = 0 whatever inner / outer are: $difference") }
}

# 4. GPU timing of the present pass.
$bench = [Collections.Generic.List[string]]::new()
$bench.Add('a2_shaft 1920x1080, 300 frames, GPU ms (D15 budget: ~3 ms for the whole frame on the target machine)')
$benchRuns = [ordered]@{}
$benchParams = [ordered]@{
    off = $variants['off']
    on = New-Params $shaftParams 'shaft_bench_on' @{ 'post.vignette' = '0.5'; 'post.dither' = '1' }
}
foreach ($name in $benchParams.Keys) {
    $dir = Invoke-Run "bench_$name" $shaft $benchParams[$name] @('--size', '1920x1080', '--bench')
    if (-not $dir) { continue }
    $run = Get-Content (Join-Path $dir 'run.json') -Raw | ConvertFrom-Json
    if (-not $run.gpu_present_ms) {
        Add-Failure "bench_$name (no GPU timings: $($run.gpu_timing))" @()
        continue
    }
    $benchRuns[$name] = $run
    $bench.Add(('vignette + dither {0,-3}: present {1:F4}  geometry..present {2:F3}' -f $name, $run.gpu_present_ms.avg, $run.gpu_geometry_to_present_ms.avg))
}
if ($benchRuns['on'] -and $benchRuns['off']) {
    $delta = $benchRuns['on'].gpu_present_ms.avg - $benchRuns['off'].gpu_present_ms.avg
    $bench.Add(('present increase with vignette + dither: {0:F4} ms ({1:F2} % of 3 ms)' -f $delta, ($delta / 3 * 100)))
}
$bench | Set-Content (Join-Path $Out 'bench.txt')
$report | Set-Content (Join-Path $Out 'report.txt')
$report + $bench | ForEach-Object { Write-Host "       $_" }

if ($failures.Count -gt 0) {
    Write-Host "verify-post: FAILED: $($failures -join ', ')"
    exit 1
}
Write-Host "verify-post: pass -> $Out"
exit 0
