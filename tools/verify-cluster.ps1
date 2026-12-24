#requires -Version 7
<#
.SYNOPSIS
  Clustered lights and decals (docs/预研规划.md 第 5 节 P1, docs/渲染收尾.md 第 4 节): pictures, checks and timing. One command.
.DESCRIPTION
  Builds ZTestbed (Release) and renders headless:
  - <Out>/compare/shaft.png, 3x1 at 1280x720: a2_shaft (2 lights, 309 decals) as committed / debug.view =
    cluster_lights / cluster_decals (black 0, red 4, yellow 16, white 64 entries in the pixel's cell).
  - <Out>/compare/lamps.png, 3x1: the rain yard with 60 short-range lamps added (generated next to rainyard.scene for the run and removed afterwards) /
    cluster_lights / the same picture with cluster.enabled = 0.
  - Checks: cluster.enabled = 0 (every light and decal on every pixel) gives byte-identical pictures on both scenes.
  - Timing at 1920x1080, --bench (300 frames), cluster on vs off -> <Out>/bench.txt: decal and lighting pass (GPU) and
    the grid build (CPU), on a2_shaft and on the lamp yard (D15 budget ~3 ms for the whole frame).
  Exit 1 when a run or check fails.
#>
param([string]$Out = 'out/cluster/verify')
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
    Write-Host 'verify-cluster: build failed'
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
$bench = [Collections.Generic.List[string]]::new()
$bench.Add('1920x1080, 300 frames; GPU ms per pass, CPU ms for the grid build (D15 budget: ~3 ms for the whole frame on the target machine)')

# The rain yard with 60 lamps of 3 m range in a 10 x 6 grid over the ground.
$yardText = [IO.File]::ReadAllText((Join-Path $assets 'rainyard.scene')).TrimEnd() + "`n"
for ($i = 0; $i -lt 60; $i++) {
    $x = -13.5 + ($i % 10) * 3
    $z = -9 + [Math]::Floor($i / 10) * 3.6
    $name = 'entity.lamp_{0:d2}' -f $i
    $yardText += "`n$name.transform.position = $x 1.2 $z`n$name.transform.rotation = 0 0 0`n$name.transform.scale = 1 1 1`n"
    $yardText += "$name.light.bounce_row = none`n$name.light.color = 1 0.8 0.55`n$name.light.inner_cone = 0`n$name.light.intensity = 25`n$name.light.outer_cone = 45`n"
    $yardText += "$name.light.range = 3`n$name.light.tint = 0`n$name.light.type = point`n$name.light.vol_intensity = 0`n$name.light.vol_range = 0`n"
}
$lampScene = Join-Path $assets 'rainyard.verify-cluster.scene'
[IO.File]::WriteAllText($lampScene, $yardText)

try {
    $scenes = [ordered]@{
        shaft = @{ Scene = (Join-Path $assets 'a2_shaft.scene'); Params = (Join-Path $assets 'a2_shaft.params'); Args = @(); Third = 'cluster_decals' }
        lamps = @{ Scene = $lampScene; Params = (Join-Path $assets 'rainyard.params'); Args = @('--frames', '30'); Third = '' }
    }
    foreach ($key in $scenes.Keys) {
        $s = $scenes[$key]
        $on = New-Params $s.Params "${key}_on" @{}
        $off = New-Params $s.Params "${key}_off" @{ 'cluster.enabled' = '0' }
        $lights = New-Params $s.Params "${key}_lights" @{ 'debug.view' = 'cluster_lights' }
        $runs = [ordered]@{
            on = Invoke-Run "$key/on" $s.Scene $on ($size + $s.Args)
            lights = Invoke-Run "$key/cluster_lights" $s.Scene $lights ($size + $s.Args)
        }
        if ($s.Third) { $runs['third'] = Invoke-Run "$key/$($s.Third)" $s.Scene (New-Params $s.Params "${key}_third" @{ 'debug.view' = $s.Third }) ($size + $s.Args) }
        $runs['off'] = Invoke-Run "$key/off" $s.Scene $off ($size + $s.Args)
        if ($runs.Values -contains $null) { continue }
        $a = (Get-FileHash (Join-Path $runs['on'] 'frame.png')).Hash
        $b = (Get-FileHash (Join-Path $runs['off'] 'frame.png')).Hash
        if ($a -ne $b) { Add-Failure "${key}: cluster.enabled = 0 changed the picture" @() }
        else { $report.Add("${key}: cluster.enabled = 1 and 0 are byte-identical") }
        $third = $s.Third ? $runs['third'] : $runs['off']
        Join-Sheet $key 3 @((Join-Path $runs['on'] 'frame.png'), (Join-Path $runs['lights'] 'frame.png'), (Join-Path $third 'frame.png')) ($s.Third ? 'picture, cluster_lights, cluster_decals' : 'picture, cluster_lights, picture with cluster.enabled = 0')

        $stats = [ordered]@{}
        foreach ($variant in @(@{ Key = 'on'; Params = $on }, @{ Key = 'off'; Params = $off })) {
            $dir = Invoke-Run "bench_${key}_$($variant.Key)" $s.Scene $variant.Params @('--size', '1920x1080', '--bench')
            if (-not $dir) { continue }
            $run = Get-Content (Join-Path $dir 'run.json') -Raw | ConvertFrom-Json
            if (-not $run.gpu_lighting_ms) {
                Add-Failure "bench_${key}_$($variant.Key) (no GPU timings: $($run.gpu_timing))" @()
                continue
            }
            $stats[$variant.Key] = $run
            $bench.Add(('{0,-5} cluster {1,-3}: decal {2:F4}  lighting {3:F4}  geometry..present {4:F3}  grid build (CPU) {5:F4}  entries {6}' -f $key, $variant.Key, $run.gpu_decal_ms.avg, $run.gpu_lighting_ms.avg, $run.gpu_geometry_to_present_ms.avg, $run.cluster_cpu_ms.avg, $run.cluster_items))
        }
        if ($stats['on'] -and $stats['off']) {
            $bench.Add(('{0,-5} on - off  : decal {1:F4}  lighting {2:F4}  geometry..present {3:F3}' -f $key, ($stats['on'].gpu_decal_ms.avg - $stats['off'].gpu_decal_ms.avg), ($stats['on'].gpu_lighting_ms.avg - $stats['off'].gpu_lighting_ms.avg), ($stats['on'].gpu_geometry_to_present_ms.avg - $stats['off'].gpu_geometry_to_present_ms.avg)))
        }
    }
}
finally {
    Remove-Item -Force $lampScene -ErrorAction SilentlyContinue
}
$bench | Set-Content (Join-Path $Out 'bench.txt')
$report | Set-Content (Join-Path $Out 'report.txt')
$report + $bench | ForEach-Object { Write-Host "       $_" }

if ($failures.Count -gt 0) {
    Write-Host "verify-cluster: FAILED: $($failures -join ', ')"
    exit 1
}
Write-Host "verify-cluster: pass -> $Out"
exit 0
