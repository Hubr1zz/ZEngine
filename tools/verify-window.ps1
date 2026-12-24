#requires -Version 7
<#
.SYNOPSIS
  The one check that shows a window (docs/离线测试与检查入口.md, 4.1): what a hidden run cannot cover. The game presents into
  its swap chain, the settings menu switches to the whole screen and back, and the picture follows the size.
.OUTPUTS
  Log and screenshots under -Out (default out/window). One line per check; exit 0 when all pass, 1 otherwise. A window is on
  screen for some seconds, full screen for about one of them; leave the mouse off it. -Exe artifacts/aot/ZTestbed.exe checks
  the published game.
#>
param(
    [string]$Exe = 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe',
    [string]$Out = 'out/window'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'gpu-lock.ps1')
if (-not (Test-GpuLock)) { Invoke-WithGpuLock $PSCommandPath $PSBoundParameters }
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$Exe = [IO.Path]::GetFullPath((Join-Path $root $Exe))
$Out = [IO.Path]::GetFullPath((Join-Path $root $Out))
if (-not (Test-Path $Exe)) { Write-Host "verify-window: $Exe not found; build first (dotnet build ZEngine.slnx -c Debug, or tools/publish-aot.ps1)"; exit 1 }
if (Test-Path $Out) { Remove-Item -Recurse -Force $Out }
New-Item -ItemType Directory -Force $Out | Out-Null
$script:failed = 0

function Test-That([bool]$Condition, [string]$What) {
    if ($Condition) { Write-Host "  ok    $What" } else { Write-Host "  FAIL  $What"; $script:failed++ }
}

# Width and height from the PNG header.
function Get-Size([string]$Name) {
    $path = Join-Path $Out $Name
    if (-not (Test-Path $path)) { return 'missing' }
    $bytes = [int[]][IO.File]::ReadAllBytes($path)[16..23]
    "$(($bytes[2] -shl 8) + $bytes[3])x$(($bytes[6] -shl 8) + $bytes[7])"
}

$steps = Join-Path $Out 'steps.uiscript'
Set-Content -Path $steps -Encoding utf8NoBOM -Value @'
1s   key   Escape
0    wait  menu.settings 5s
0    click menu.settings
0    wait  menu.window_mode 5s
0.5s shot  1_window.png
5    key   Up            # from the first row over the back button to the last ones
5    key   Up
5    key   Up
0.3s click menu.window_mode
0.3s key   Down
5    key   Return
1s   shot  2_fullscreen.png
0    click menu.window_mode
0.3s key   Up
5    key   Return
1s   shot  3_window.png
0    quit  now
'@
$env:ZTESTBED_UI_SCRIPT = $steps
try { $process = Start-Process $Exe -ArgumentList '--show', '--no-audio', '--scene', 'shadowbox', '--play', '--size', '1280x960', '--settings', "`"$(Join-Path $Out 'settings.params')`"", '--out', "`"$Out`"" -PassThru -NoNewWindow -RedirectStandardOutput (Join-Path $Out 'run.log') -RedirectStandardError (Join-Path $Out 'error.log') }
finally { Remove-Item Env:ZTESTBED_UI_SCRIPT }
$null = $process.Handle
if (-not $process.WaitForExit(60000)) { $process.Kill(); Test-That $false 'ends by itself' }
else { Test-That ($process.ExitCode -eq 0) "every step ran (exit $($process.ExitCode))" }
$sizes = @('1_window.png', '2_fullscreen.png', '3_window.png' | ForEach-Object { Get-Size $_ })
Test-That ($sizes[0] -eq '1280x960' -and $sizes[2] -eq $sizes[0] -and $sizes[1] -notin 'missing', $sizes[0]) "full screen and back ($($sizes -join ', '))"
Write-Host "verify-window: $(if ($script:failed) { "$($script:failed) check(s) failed" } else { 'all checks pass' }); look at the screenshots in $Out"
exit ($script:failed ? 1 : 0)
