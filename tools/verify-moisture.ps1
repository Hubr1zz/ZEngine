#requires -Version 7
<#
.SYNOPSIS
  The shared moisture field (docs/预研规划.md 第 5 节 P0, docs/渲染收尾.md 第 3 节): pictures, checks and GPU timing. One command.
.DESCRIPTION
  Builds ZTestbed (Release) and renders headless at 1280x720:
  - <Out>/compare/wetness.png, 3x2: rainyard, whose damp corner under the shed is a moisture_source entity.
    Top: dry weather with rain.moisture_wet off / on (as committed) / debug.view = moisture.
    Bottom: 2 min after the rain with rain.moisture_dry = 1 / 0.4 (as committed) / raining as committed.
  - <Out>/compare/dressing.png, 3x1: a2_shaft as committed / with the whole field dried (moisture.height factors
    0.15) / that field as debug view. The same texels thin the ivy, fade the leak decals and move the material mask.
  - Checks: the committed a2_shaft gates remove and fade nothing; the dried field removes foliage and decals; with
    rain.moisture_wet strength 0 and rain.moisture_dry 1 the picture is byte-identical to a scene without moisture.*.
  - GPU timing: rainyard --bench (300 frames) at 1920x1080, field off vs on -> <Out>/bench.txt (lighting pass; D15
    budget ~3 ms for the whole frame), and the bake time from the log.
  Exit 1 when a run or check fails.
#>
param([string]$Out = 'out/moisture/verify')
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
    Write-Host 'verify-moisture: build failed'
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

function Remove-Keys([string]$Path, [string]$Prefix) {
    $lines = [IO.File]::ReadAllLines($Path) | Where-Object { -not $_.StartsWith($Prefix) }
    [IO.File]::WriteAllText($Path, ($lines -join "`n") + "`n")
    return $Path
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

# 1. Wetness on rainyard.
$yard = Join-Path $assets 'rainyard.scene'
$yardParams = Join-Path $assets 'rainyard.params'
$view = @('--cam', '-1.5,2.2,7.5,0,-22')
$variants = [ordered]@{
    dry_off = New-Params $yardParams 'dry_off' @{ 'rain.state' = '0 0 0 0'; 'rain.moisture_wet' = '0 0.3 0.8' }
    dry_on = New-Params $yardParams 'dry_on' @{ 'rain.state' = '0 0 0 0' }
    dry_debug = New-Params $yardParams 'dry_debug' @{ 'rain.state' = '0 0 0 0'; 'debug.view' = 'moisture' }
    after_even = New-Params $yardParams 'after_even' @{ 'rain.state' = '0 0.26 0.55 120'; 'rain.moisture_wet' = '0 0.3 0.8'; 'rain.moisture_dry' = '1' }
    after_slow = New-Params $yardParams 'after_slow' @{ 'rain.state' = '0 0.26 0.55 120'; 'rain.moisture_wet' = '0 0.3 0.8' }
    raining = New-Params $yardParams 'raining' @{}
}
$images = [Collections.Generic.List[string]]::new()
$runs = @{}
foreach ($name in $variants.Keys) {
    $dir = Invoke-Run "wetness/$name" $yard $variants[$name] ($size + $view + @('--frames', '30'))
    if ($dir) {
        $images.Add((Join-Path $dir 'frame.png'))
        $runs[$name] = $dir
    }
}
if ($images.Count -eq 6) { Join-Sheet 'wetness' 3 $images 'top: dry weather, rain.moisture_wet off / on / debug.view = moisture; bottom: 2 min after rain, rain.moisture_dry 1 / 0.4, raining' }

# 2. Off path: strength 0 and factor 1 match a scene without a field.
$offKeys = @{ 'rain.moisture_wet' = '0 0.3 0.8'; 'rain.moisture_dry' = '1' }
$off = Invoke-Run 'offpath/off' $yard (New-Params $yardParams 'off' $offKeys) ($size + $view + @('--frames', '30'))
$none = Invoke-Run 'offpath/none' $yard (Remove-Keys (New-Params $yardParams 'none' @{ 'rain.moisture_dry' = '0.4' }) 'moisture.') ($size + $view + @('--frames', '30'))
if ($off -and $none) {
    $a = (Get-FileHash (Join-Path $off 'frame.png')).Hash
    $b = (Get-FileHash (Join-Path $none 'frame.png')).Hash
    if ($a -ne $b) { Add-Failure 'off path: rain.moisture_wet 0 / rain.moisture_dry 1 differs from a scene without moisture.*' @() }
    else { $report.Add('off path: rain.moisture_wet 0 and rain.moisture_dry 1 are byte-identical to a scene without moisture.* keys') }
}

# 3. Dressing density on a2_shaft.
$shaft = Join-Path $assets 'a2_shaft.scene'
$shaftParams = Join-Path $assets 'a2_shaft.params'
$dressing = [ordered]@{
    committed = New-Params $shaftParams 'shaft' @{}
    dried = New-Params $shaftParams 'shaft_dried' @{ 'moisture.height' = '0 20 0.15 0.15' }
    dried_debug = New-Params $shaftParams 'shaft_dried_debug' @{ 'moisture.height' = '0 20 0.15 0.15'; 'debug.view' = 'moisture' }
}
$images = [Collections.Generic.List[string]]::new()
foreach ($name in $dressing.Keys) {
    $dir = Invoke-Run "dressing/$name" $shaft $dressing[$name] $size
    if (-not $dir) { continue }
    $images.Add((Join-Path $dir 'frame.png'))
    $line = Get-Content (Join-Path $dir 'log.txt') | Where-Object { $_ -match '^moisture: .*gates removed (\d+) foliage entries and (\d+) decals, faded (\d+) decals' } | Select-Object -First 1
    if (-not $line) {
        Add-Failure "dressing/$name (no moisture line in the log)" @()
        continue
    }
    $null = $line -match 'in (\d+) ms; gates removed (\d+) foliage entries and (\d+) decals, faded (\d+) decals'
    $counts = @([int]$Matches[2], [int]$Matches[3], [int]$Matches[4])
    $report.Add("a2_shaft ${name}: bake $($Matches[1]) ms, gates removed $($counts[0]) foliage entries and $($counts[1]) decals, faded $($counts[2]) decals")
    if ($name -eq 'committed' -and ($counts[0] + $counts[1] + $counts[2]) -ne 0) { Add-Failure 'dressing: the committed a2_shaft gates changed the dressing' @() }
    if ($name -eq 'dried' -and ($counts[0] -eq 0 -or $counts[1] -eq 0)) { Add-Failure 'dressing: the dried field removed nothing' @() }
}
if ($images.Count -eq 3) { Join-Sheet 'dressing' 3 $images 'a2_shaft: committed, whole field dried, the dried field as debug view' }

# 4. GPU timing of the lighting pass.
$bench = [Collections.Generic.List[string]]::new()
$bench.Add('rainyard 1920x1080, 300 frames, GPU ms (D15 budget: ~3 ms for the whole frame on the target machine)')
$benchRuns = [ordered]@{}
$benchParams = [ordered]@{
    none = Remove-Keys (New-Params $yardParams 'bench_none' @{}) 'moisture.'
    on = $variants['raining']
}
foreach ($name in $benchParams.Keys) {
    $dir = Invoke-Run "bench_$name" $yard $benchParams[$name] @('--size', '1920x1080', '--bench')
    if (-not $dir) { continue }
    $run = Get-Content (Join-Path $dir 'run.json') -Raw | ConvertFrom-Json
    if (-not $run.gpu_lighting_ms) {
        Add-Failure "bench_$name (no GPU timings: $($run.gpu_timing))" @()
        continue
    }
    $benchRuns[$name] = $run
    $bench.Add(('moisture field {0,-4}: lighting {1:F4}  geometry..present {2:F3}' -f $name, $run.gpu_lighting_ms.avg, $run.gpu_geometry_to_present_ms.avg))
}
if ($benchRuns['on'] -and $benchRuns['none']) {
    $delta = $benchRuns['on'].gpu_lighting_ms.avg - $benchRuns['none'].gpu_lighting_ms.avg
    $bench.Add(('lighting increase with the field: {0:F4} ms ({1:F2} % of 3 ms)' -f $delta, ($delta / 3 * 100)))
}
$bench | Set-Content (Join-Path $Out 'bench.txt')
$report | Set-Content (Join-Path $Out 'report.txt')
$report + $bench | ForEach-Object { Write-Host "       $_" }

if ($failures.Count -gt 0) {
    Write-Host "verify-moisture: FAILED: $($failures -join ', ')"
    exit 1
}
Write-Host "verify-moisture: pass -> $Out"
exit 0
