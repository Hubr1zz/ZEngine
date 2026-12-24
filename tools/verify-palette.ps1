#requires -Version 7
<#
.SYNOPSIS
  Palette shading (D21/D22) verification renders for one ZTestbed build (JIT or AOT), written to <Out>/<name>/.
.DESCRIPTION
  a2_shaft headless: k1 default camera, k3_close_lamp, the sunlit walkway view (--cam); louver.openness 0.0 (closed
  palette) for k1 and the sun view; debug.view light_pos and row. Palette hot
  reload: a window run on a copy of the palettes, wall_dark stop 0 changed while it runs (log "palette reloaded", window.png),
  the copy is restored afterwards. Window --frames 120 for a2_shaft and DamagedHelmet; DamagedHelmet headless with the
  built-in grey palette (skipped with a note when .cache/samples/DamagedHelmet.glb is missing).
  Generated params / palette copies go to <Out>/params. Exit 1 when any run fails.
#>
param(
    [string]$Exe = 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe',
    [string]$Out = 'out/s1-palette/jit',
    [string]$CompareOut = 'out/s1-palette',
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
$helmet = Join-Path $root '.cache/samples/DamagedHelmet.glb'
$sunCamera = '12,16,-24,120,-25'
$helmetCamera = '0.45,0.2,1.95,13,-6'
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
        return $null
    }
    Write-Host "ok   $Name -> $($png.FullName)"
    return $png.FullName
}

$a2 = @('--headless', '--scene', $shaft, '--params', $shaftParams)
$closed = New-Params 'closed' @{ 'louver.openness' = '0' }
$lightPos = New-Params 'debug_light_pos' @{ 'debug.view' = 'light_pos' }
$row = New-Params 'debug_row' @{ 'debug.view' = 'row' }

Invoke-Run 'a2_k1' $a2 | Out-Null
Invoke-Run 'a2_k3_close_lamp' ($a2 + @('--camera', 'k3_close_lamp')) | Out-Null
Invoke-Run 'a2_sun' ($a2 + @('--cam', $sunCamera)) | Out-Null
Invoke-Run 'a2_k1_closed' @('--headless', '--scene', $shaft, '--params', $closed) | Out-Null
Invoke-Run 'a2_sun_closed' @('--headless', '--scene', $shaft, '--params', $closed, '--cam', $sunCamera) | Out-Null
Invoke-Run 'a2_debug_light_pos' @('--headless', '--scene', $shaft, '--params', $lightPos) | Out-Null
Invoke-Run 'a2_debug_row' @('--headless', '--scene', $shaft, '--params', $row) | Out-Null
Invoke-Run 'a2_k3_debug_light_pos' @('--headless', '--scene', $shaft, '--params', $lightPos, '--camera', 'k3_close_lamp') | Out-Null

# Palette hot reload on copies: wall_dark stop 0 (the shaded walls) turned red while it runs, restored after the run.
$paletteCopies = Join-Path $paramsDir 'palettes'
New-Item -ItemType Directory -Force $paletteCopies | Out-Null
Copy-Item (Join-Path $root 'testbed/assets/palettes/*.palette') $paletteCopies -Force
$openCopy = Join-Path $paletteCopies 'coal_ceramic.open.palette'
$reloadParams = New-Params 'palette_hotreload' @{}
$reloadText = [IO.File]::ReadAllText($reloadParams)
$reloadText = Set-Key $reloadText 'scene.palette_open' $openCopy
$reloadText = Set-Key $reloadText 'louver.openness' '1'
[IO.File]::WriteAllText($reloadParams, $reloadText)
$original = [IO.File]::ReadAllText($openCopy)
$reloadDir = Join-Path $Out 'a2_palette_hotreload'
if (Test-Path $reloadDir) { Remove-Item -Recurse -Force $reloadDir }
New-Item -ItemType Directory -Force $reloadDir | Out-Null
$stdout = Join-Path $reloadDir 'log.txt'
$stderr = Join-Path $reloadDir 'stderr.txt'
$arguments = @($visibility, '--scene', "`"$shaft`"", '--params', "`"$reloadParams`"", '--frames', '1600', '--out', "`"$reloadDir`"")
$process = Start-Process -FilePath $Exe -ArgumentList $arguments -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru -NoNewWindow
# The file is watched once the window line is out; an edit while the scene still loads would go unnoticed.
for ($i = 0; $i -lt 300 -and -not $process.HasExited -and -not (Select-String -Path $stdout -SimpleMatch 'window: ' -Quiet); $i++) { Start-Sleep -Milliseconds 100 }
Start-Sleep -Seconds 1
[IO.File]::WriteAllText($openCopy, (Set-Key $original 'row.wall_dark.stop.0.color' '802020'))
$process.WaitForExit()
[IO.File]::WriteAllText($openCopy, $original)
$reloaded = @(Get-Content $stdout | Select-String -SimpleMatch 'palette reloaded').Count -gt 0
if ($process.ExitCode -ne 0 -or -not $reloaded -or -not (Test-Path (Join-Path $reloadDir 'window.png'))) {
    $failures.Add("a2_palette_hotreload (exit $($process.ExitCode), reloaded=$reloaded)")
    Write-Host "FAIL a2_palette_hotreload (exit $($process.ExitCode), reloaded=$reloaded)"
    Get-Content $stdout, $stderr | ForEach-Object { Write-Host "  $_" }
}
else {
    Write-Host "ok   a2_palette_hotreload -> $(Join-Path $reloadDir 'window.png') (palette copy restored)"
    Get-Content $stdout | Select-String -SimpleMatch 'palette' | ForEach-Object { Write-Host "       $($_.Line)" }
}
Invoke-Run 'a2_open_window' @($visibility, '--scene', $shaft, '--params', (New-Params 'open_window' @{ 'louver.openness' = '1' }), '--frames', '120') | Out-Null

Invoke-Run 'a2_window' @($visibility, '--scene', $shaft, '--params', $shaftParams, '--frames', '120') | Out-Null
if (Test-Path $helmet) {
    Invoke-Run 'helmet' @('--headless', '--scene', $helmet) | Out-Null
    Invoke-Run 'helmet_front' @('--headless', '--scene', $helmet, '--cam', $helmetCamera) | Out-Null
    Invoke-Run 'helmet_window' @($visibility, '--scene', $helmet, '--cam', $helmetCamera, '--frames', '120') | Out-Null
}
else {
    Write-Host "skip helmet: $helmet not found (run tools/fetch-samples.ps1)"
}

if ($failures.Count -gt 0) {
    Write-Host "verify-palette: FAILED: $($failures -join ', ')"
    exit 1
}
Write-Host "verify-palette: pass -> $Out"
exit 0
