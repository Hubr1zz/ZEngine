#requires -Version 7
<#
.SYNOPSIS
  Input check (docs/输入映射格式.md): drives ZTestbed --play windows with UI scripts. A virtual gamepad (SDL treats it like
  a real one) walks and jumps, is unplugged with the stick held, and is held while the feedback panel opens; the keyboard
  jumps; the input map file is edited while running, once broken and once valid.
.OUTPUTS
  Logs, screenshots and feedback entries under -Out (default out/input). One line per check; exit 0 when all pass, 1 otherwise.
  Needs a Debug build and a desktop session; no window appears without -Show. The input map is restored afterwards.
#>
param(
    [string]$Exe = 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe',
    [string]$Out = 'out/input',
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
$map = Join-Path $root 'games/Proto/assets/input.params'
if (-not (Test-Path $Exe)) { Write-Host "verify-input: $Exe not found; build first (dotnet build ZEngine.slnx -c Debug)"; exit 1 }
if (Test-Path $Out) { Remove-Item -Recurse -Force $Out }
New-Item -ItemType Directory -Force $Out | Out-Null
$script:failed = 0

function Test-That([bool]$Condition, [string]$What) {
    if ($Condition) { Write-Host "  ok    $What" } else { Write-Host "  FAIL  $What"; $script:failed++ }
}

# Starts one window with a UI script; its output goes to run.log.
function Start-Scenario([string]$Name, [string]$Steps) {
    Write-Host "verify-input: $Name"
    $dir = Join-Path $Out $Name
    New-Item -ItemType Directory -Force $dir | Out-Null
    $scriptPath = Join-Path $dir 'steps.uiscript'
    Set-Content -Path $scriptPath -Value $Steps -Encoding utf8NoBOM
    $env:ZTESTBED_UI_SCRIPT = $scriptPath
    try { Start-Process $Exe -ArgumentList $visibility, '--scene', 'shadowbox', '--play', '--size', '960x540', '--out', "`"$dir`"" -PassThru -NoNewWindow -RedirectStandardOutput (Join-Path $dir 'run.log') -RedirectStandardError (Join-Path $dir 'error.log') }
    finally { Remove-Item Env:ZTESTBED_UI_SCRIPT }
}

function Wait-Scenario($Process, [string]$Name) {
    $null = $Process.Handle
    if (-not $Process.WaitForExit(60000)) { $Process.Kill(); Test-That $false "$Name ends by itself"; return }
    Test-That ($Process.ExitCode -eq 0) "$Name exits with 0"
}

# Input lines ("tick action value") of the newest feedback clip of a scenario.
function Get-Clip([string]$Name) {
    $clip = Get-ChildItem -Recurse (Join-Path $Out "$Name/feedback") -Filter clip.replay | Sort-Object LastWriteTime | Select-Object -Last 1
    Get-Content $clip.FullName | ForEach-Object { if ($_ -match '^input\.(\d+)\.(\S+) = (\S+)') { [pscustomobject]@{ Tick = [int]$Matches[1]; Action = $Matches[2]; Value = [int]$Matches[3] } } }
}

function Get-Last($Clip, [string]$Action) { ($Clip | Where-Object Action -EQ $Action | Select-Object -Last 1).Value }

# 1. Walk with a half-pushed stick, jump, unplug with the stick held.
$run = Start-Scenario 'gamepad' @'
1s   pad  left_stick 0.6,0
1s   pad  south 1
0.2s pad  south 0
0.5s shot gamepad.png
0.2s pad  unplug
0.5s key  F9
0.5s quit now
'@
Wait-Scenario $run 'gamepad'
$log = Get-Content (Join-Path $Out 'gamepad/run.log')
Test-That ([bool]($log | Select-String -SimpleMatch "gamepad: connected 'ui-script'")) 'the gamepad plugged in while running is reported'
Test-That ([bool]($log | Select-String -SimpleMatch "gamepad: disconnected 'ui-script'")) 'unplugging it is reported'
$clip = @(Get-Clip 'gamepad')
$peak = ($clip | Where-Object Action -In 'player.move_x', 'player.move_z' | ForEach-Object { [Math]::Abs($_.Value) } | Measure-Object -Maximum).Maximum
Test-That ($peak -gt 3000 -and $peak -lt 32000) "a half-pushed stick gives an analog value ($peak of 32767)"
Test-That (@($clip | Where-Object { $_.Action -eq 'player.jump' -and $_.Value -eq 1 }).Count -eq 1) 'the south button jumps once'
Test-That ((Get-Last $clip 'player.jump') -eq 0) 'the jump is released'
$end = @((Get-Last $clip 'player.move_x'), (Get-Last $clip 'player.move_z')) | Where-Object { $_ }
Test-That ($end.Count -eq 0) 'unplugging with the stick held stops the movement'

# 2. A button held while the feedback panel opens and closes does not act when play resumes.
$run = Start-Scenario 'panel' @'
1s   pad  left_stick 0,1
0.3s key  F9
0.5s pad  south 1
0.5s key  Escape
0.7s pad  south 0
0.3s key  Space
0.3s key  F9
0.5s key  Escape
0.3s quit now
'@
Wait-Scenario $run 'panel'
$clip = @(Get-Clip 'panel')
Test-That (@($clip | Where-Object { $_.Action -eq 'player.jump' -and $_.Value -eq 1 }).Count -eq 1) 'only the key pressed after the panel closed jumps, not the button held while it closed'

# 3. Hot reload of the map: a broken edit keeps the old map, a valid one is used.
$original = [IO.File]::ReadAllText($map)
try {
    $run = Start-Scenario 'reload' @'
4s   key  Space
0.5s key  J
0.5s key  F9
0.5s quit now
'@
    $runLog = Join-Path $Out 'reload/run.log'
    for ($i = 0; $i -lt 100 -and -not ((Test-Path $runLog) -and (Select-String -Path $runLog -SimpleMatch 'window: ' -Quiet)); $i++) { Start-Sleep -Milliseconds 100 }
    [IO.File]::WriteAllText($map, $original.Replace('key.player.jump = space', 'key.player.jump = spce'))
    Start-Sleep -Milliseconds 700
    [IO.File]::WriteAllText($map, $original.Replace('key.player.jump = space', 'key.player.jump = j'))
    Wait-Scenario $run 'reload'
}
finally { [IO.File]::WriteAllText($map, $original) }
$errors = Get-Content (Join-Path $Out 'reload/error.log') -Raw
Test-That ($errors -match "games/Proto/assets/input\.params:\d+: unknown key control 'spce'") 'the broken edit is reported with file and line'
$journal = Get-Content (Join-Path $Out 'reload/hotreload.log') -Raw
Test-That ($journal -match 'failed\s+输入映射' -and $journal -match 'ok\s+输入映射') 'the hot reload journal has the failed and the applied edit'
$clip = @(Get-Clip 'reload')
Test-That (@($clip | Where-Object { $_.Action -eq 'player.jump' -and $_.Value -eq 1 }).Count -eq 1) 'after the rebind J jumps and Space does not'

Write-Host "verify-input: $(if ($script:failed) { "$($script:failed) check(s) failed" } else { 'all checks pass' })"
exit ($script:failed ? 1 : 0)
