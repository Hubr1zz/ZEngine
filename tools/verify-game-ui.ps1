#requires -Version 7
<#
.SYNOPSIS
  Game menu check (docs/界面格式.md): drives ZTestbed --play windows with UI scripts. A virtual gamepad and then the keyboard
  open the pause menu, change settings, go back and resume; the mouse drags and picks; the same at 150 % and in a narrow
  window; a broken settings file; the pause is not in the simulation.
.DESCRIPTION
  -Exe artifacts/aot/ZTestbed.exe checks the published game (after tools/publish-aot.ps1). The player's own settings file is
  not touched: every run has its own with --settings.
.OUTPUTS
  Logs and screenshots under -Out (default out/game-ui). One line per check; exit 0 when all pass, 1 otherwise.
  Needs a desktop session; no window appears without -Show.
#>
param(
    [string]$Exe = 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe',
    [string]$Out = 'out/game-ui',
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
if (-not (Test-Path $Exe)) { Write-Host "verify-game-ui: $Exe not found; build first (dotnet build ZEngine.slnx -c Debug, or tools/publish-aot.ps1)"; exit 1 }
if (Test-Path $Out) { Remove-Item -Recurse -Force $Out }
New-Item -ItemType Directory -Force $Out | Out-Null
$script:failed = 0

function Test-That([bool]$Condition, [string]$What) {
    if ($Condition) { Write-Host "  ok    $What" } else { Write-Host "  FAIL  $What"; $script:failed++ }
}

# Runs one window with a UI script; its output goes to run.log.
function Invoke-Scenario([string]$Name, [string]$Size, [string]$Game, [string]$Steps, [string]$Settings = '') {
    Write-Host "verify-game-ui: $Name"
    $dir = Join-Path $Out $Name
    New-Item -ItemType Directory -Force $dir | Out-Null
    $scriptPath = Join-Path $dir 'steps.uiscript'
    Set-Content -Path $scriptPath -Value $Steps -Encoding utf8NoBOM
    $settingsPath = Join-Path $dir 'settings.params'
    if ($Settings) { Set-Content -Path $settingsPath -Value $Settings -Encoding utf8NoBOM }
    $env:ZTESTBED_UI_SCRIPT = $scriptPath
    try { $process = Start-Process $Exe -ArgumentList $visibility, '--scene', 'shadowbox', '--play', '--game', $Game, '--size', $Size, '--settings', "`"$settingsPath`"", '--out', "`"$dir`"" -PassThru -NoNewWindow -RedirectStandardOutput (Join-Path $dir 'run.log') -RedirectStandardError (Join-Path $dir 'error.log') }
    finally { Remove-Item Env:ZTESTBED_UI_SCRIPT }
    $null = $process.Handle
    if (-not $process.WaitForExit(60000)) { $process.Kill(); Test-That $false "$Name ends by itself"; return }
    Test-That ($process.ExitCode -eq 0) "$Name`: every step ran and found the expected screen (exit $($process.ExitCode))"
    if ($process.ExitCode -ne 0) { Get-Content (Join-Path $dir 'error.log') | Select-Object -First 5 | ForEach-Object { Write-Host "        $_" } }
}

function Test-Setting([string]$Name, [string]$Line) {
    $path = Join-Path $Out "$Name/settings.params"
    Test-That ((Test-Path $path) -and (Get-Content $path) -contains $Line) "the settings file has '$Line'"
}

function Get-Log([string]$Name) { Get-Content (Join-Path $Out "$Name/run.log") }

# 1. Gamepad only: start opens, stick and dpad move, south confirms, east goes back, start closes.
Invoke-Scenario 'gamepad' '1280x720' 'proto' @'
1s   expect none
0    pad  start 1
5    pad  start 0
0.3s expect pause
0    shot 1_pause.png
5    pad  left_stick 0,-1
5    pad  left_stick 0,0
0.3s pad  south 1
5    pad  south 0
0.3s expect settings
0    shot 2_settings.png
5    pad  dpad_left 1
5    pad  dpad_left 0
5    pad  dpad_left 1
5    pad  dpad_left 0
5    pad  dpad_up 1
5    pad  dpad_up 0
5    pad  dpad_up 1
5    pad  dpad_up 0
0.3s pad  south 1
5    pad  south 0
0.3s shot 3_dropdown.png
5    pad  east 1
5    pad  east 0
5    expect settings
5    pad  east 1
5    pad  east 0
0.3s expect pause
0    shot 4_back.png
5    pad  start 1
5    pad  start 0
0.3s expect none
0    shot 5_resumed.png
0.8s quit now
'@
Test-Setting 'gamepad' 'setting.audio.master = 0.9'

# 2. Keyboard only; Esc closes one screen at a time. The second game has no input map, so this also covers the default keys.
Invoke-Scenario 'keyboard' '1280x720' 'empty' @'
1s   key  Escape
0.3s expect pause
5    key  Down
5    key  Return
0.3s expect settings
5    key  Down
5    key  Left
5    key  Left
5    key  Left
5    key  Left
0.3s shot 1_settings.png
5    key  Escape
0.3s expect pause
5    key  Up
5    key  Return
0.3s expect none
0.3s key  Escape
0.3s expect pause
5    key  Escape
0.3s expect none
0.8s quit now
'@
Test-Setting 'keyboard' 'setting.audio.music = 0.8'

# 3. Mouse: click, drag, toggle, pick from the list; the picked size applies at once.
Invoke-Scenario 'mouse' '1280x960' 'proto' @'
1s   key   Escape
0    wait  menu.settings 5s
0    click menu.settings
0    wait  menu.mouse_invert 5s
0    expect settings
5    click menu.mouse_invert
0.3s press menu.effects
5    move  700,20
5    release 700,20
0.3s click menu.ui_scale
0.3s shot  1_list.png
5    key   Up
5    key   Return
0.5s shot  2_smaller.png
0.3s click menu.back
0.5s expect pause
5    click menu.quit
1s   expect none
'@
Test-Setting 'mouse' 'setting.mouse.invert_y = true'
Test-Setting 'mouse' 'setting.ui.scale = 0.75'
Test-That (-not ((Get-Content (Join-Path $Out 'mouse/settings.params')) -contains 'setting.audio.effects = 1')) 'dragging changed the volume of the effects'
Test-That (-not ((Get-Log 'mouse') -match 'ui-script: .* expect none')) 'the quit button ends the game'

# 4. 150 %, and a window narrower than the panel.
$views = @'
1s   scale 1.5
5    key  Escape
0.3s shot 1_pause.png
5    key  Down
5    key  Return
0.4s shot 2_settings.png
5    key  Up
5    key  Up
0.4s shot 3_end_of_list.png
0.3s alloc 120
2.5s quit now
'@
Invoke-Scenario 'scale150' '1600x900' 'proto' $views
Invoke-Scenario 'narrow' '480x640' 'proto' $views.Replace('scale 1.5', 'scale 1')
foreach ($name in 'scale150', 'narrow') {
    $line = Get-Log $name | Select-String 'menu alloc: (\d+) bytes' | Select-Object -First 1
    Test-That ($line -and $line.Matches[0].Groups[1].Value -eq '0') "$name`: an open idle menu allocates nothing ($line)"
}

# 5. A broken settings file: the player is told, the readable lines count, the file is kept.
Invoke-Scenario 'broken_settings' '1280x720' 'proto' @'
1s   shot 1_notice.png
0.3s quit now
'@ "setting.audio.master = loud`nsetting.audio.music = 0.5`n"
Test-That (Test-Path (Join-Path $Out 'broken_settings/settings.params.broken')) 'the unreadable file is kept next to the settings'
Test-That ([bool](Get-Log 'broken_settings' | Select-String 'settings\.params: line 1: setting\.audio\.master')) 'the log names the line'

# 6. The simulation stands still while the menu is open: feedback saved twice from the open menu has the same tick.
Invoke-Scenario 'pause' '960x540' 'proto' @'
1s   key  Escape
0.5s key  F9
0.5s key  Escape
1s   key  F9
0.5s key  Escape
0.5s expect pause
5    key  Escape
0.5s expect none
0.5s key  F9
0.5s quit now
'@
$ticks = @(Get-Log 'pause' | Select-String 'feedback: panel open at tick (\d+)' | ForEach-Object { [long]$_.Matches[0].Groups[1].Value })
if ($ticks.Count -eq 0) { Write-Host '  skip  no feedback panel in this build, the pause is checked in the Debug build' }
else { Test-That ($ticks.Count -eq 3 -and $ticks[0] -eq $ticks[1] -and $ticks[2] -gt $ticks[1]) "no tick runs while the menu is open, and they go on after it ($($ticks -join ', '))" }

# 7. A hidden run ends by itself: the limit leaves its last picture and fails, and so does a wait that is never met.
if (-not $Show) {
    Write-Host 'verify-game-ui: time_limit'
    $dir = Join-Path $Out 'time_limit'
    New-Item -ItemType Directory -Force $dir | Out-Null
    $env:ZTESTBED_UI_SCRIPT = Join-Path $dir 'steps.uiscript'
    Set-Content -Path $env:ZTESTBED_UI_SCRIPT -Value "0 wait menu.nothing 0.5s`n0 wait !menu.nothing`n1000s quit now" -Encoding utf8NoBOM
    try { $log = & $Exe --hidden --max-seconds 6 --max-fps 100 --scene shadowbox --play --settings (Join-Path $dir 'settings.params') --out $dir 2>&1 | ForEach-Object { "$_" } }
    finally { Remove-Item Env:ZTESTBED_UI_SCRIPT }
    Test-That ($LASTEXITCODE -eq 1 -and [bool]($log -match 'not done after 6 s') -and (Test-Path (Join-Path $dir 'timeout.png'))) "a run over its time limit fails and leaves its last picture (exit $LASTEXITCODE)"
    Test-That (@($log -match "line 1: 'menu.nothing' is not on screen after 0.5 s").Count -eq 1 -and @($log -match 'error: ui-script').Count -eq 1) 'a wait that is not met fails with its line, one for something gone goes on'
}

Write-Host "verify-game-ui: $(if ($script:failed) { "$($script:failed) check(s) failed" } else { 'all checks pass' }); look at the screenshots in $Out"
exit ($script:failed ? 1 : 0)
