#requires -Version 7
<#
.SYNOPSIS
  界面 panel check (docs/编辑器.md): a UI script makes a pause menu that opens a settings screen, using nothing but the editor
  window, tries it there, undoes and redoes; then the game runs with the files it wrote and a virtual gamepad walks through
  them. A second run drags, reorders, copies an engine screen and shows a broken file.
.OUTPUTS
  Screenshots, logs and the written .ui files under -Out (default out/verify-ui-editor); nothing goes into games/. One line
  per check; exit 0 when all pass, 1 otherwise. Needs a Debug build and a desktop session; no window appears without -Show.
#>
param(
    [string]$Exe = 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe',
    [string]$Out = 'out/verify-ui-editor',
    # Watch it: opens the windows, which are hidden otherwise (docs/离线测试与检查入口.md, 4.1).
    [switch]$Show
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'gpu-lock.ps1')
if (-not (Test-GpuLock)) { Invoke-WithGpuLock $PSCommandPath $PSBoundParameters }
$visibility = $Show ? '--show' : '--hidden'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new()
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$Exe = [IO.Path]::GetFullPath((Join-Path $root $Exe))
$Out = [IO.Path]::GetFullPath((Join-Path $root $Out))
if (-not (Test-Path $Exe)) { Write-Host "verify-ui-editor: $Exe not found; build first (dotnet build ZEngine.slnx -c Debug)"; exit 1 }
if (Test-Path $Out) { Remove-Item -Recurse -Force $Out }
New-Item -ItemType Directory -Force $Out | Out-Null
$script:failed = 0
$content = Join-Path $Out 'content'

function Test-That([bool]$Condition, [string]$What) {
    if ($Condition) { Write-Host "  ok    $What" } else { Write-Host "  FAIL  $What"; $script:failed++ }
}

function Invoke-Scenario([string]$Name, [string]$Steps, [string[]]$Arguments) {
    Write-Host "verify-ui-editor: $Name"
    $dir = Join-Path $Out $Name
    New-Item -ItemType Directory -Force $dir | Out-Null
    $scriptPath = Join-Path $dir 'steps.uiscript'
    Set-Content -Path $scriptPath -Value $Steps -Encoding utf8NoBOM
    $env:ZTESTBED_UI_SCRIPT = $scriptPath
    try { $log = & $Exe @Arguments $visibility --no-audio --game empty --content $content --out $dir 2>&1 | ForEach-Object { "$_" } }
    finally { Remove-Item Env:ZTESTBED_UI_SCRIPT }
    Set-Content -Path (Join-Path $dir 'run.log') -Value $log -Encoding utf8NoBOM
    $errors = @($log | Select-String -Pattern 'error: |Assertion failed|Unhandled exception')
    Test-That ($LASTEXITCODE -eq 0 -and $errors.Count -eq 0) "$Name`: every step ran (exit $LASTEXITCODE)$(if ($errors.Count) { " ($($errors[0]))" })"
    return $log
}

function Test-Line([string]$File, [string]$Line, [bool]$Wanted = $true) {
    $path = Join-Path $content "ui/$File"
    $has = (Test-Path $path) -and (Get-Content $path -Encoding utf8) -contains $Line
    Test-That ($has -eq $Wanted) "$File $(if ($Wanted) { 'has' } else { 'no longer has' }) '$Line'"
}

# Typing into a property; the old text is selected first.
function Set-Text([string]$Field, [string]$Text) { "0.3s click ui.field.$Field`n5 key Ctrl+A`n5 text $Text`n5 key Return`n" }
function Select-Choice([string]$Field, [int]$Index) { "0.3s click ui.field.$Field`n0.3s click choice.$Index`n" }
function Add-Control([string]$To, [string]$Type) { "0.3s click ui.row.$To`n0.3s click ui.add`n0.3s click ui.add.$Type`n" }
function New-Screen([string]$Name) { "0.5s click ui.new`n0.3s click ui.new.menu`n0.5s text $Name`n0.3s click name.ok`n" }

$window = @('--edit', '--size', '1600x900')
$start = "1.5s click scenes.new`n0.5s text hall`n0.3s click name.ok`n1s click menu.window`n0.5s click window.ui`n"

# 1. From nothing to a pause menu whose button opens a settings screen.
$log = Invoke-Scenario 'build' @"
$start$(New-Screen 'options')
0.3s click ui.row.title
$(Set-Text 'text' '设置')
$(Add-Control 'menu' 'slider')
$(Select-Choice 'setting' 1)
$(Set-Text 'text' '总音量')
$(Add-Control 'menu' 'button')
$(Set-Text 'text' '返回')
$(Select-Choice 'action' 2)
0.5s shot 1_options.png
$(New-Screen 'pause')
0.3s click ui.row.title
$(Set-Text 'text' '暂停')
$(Add-Control 'menu' 'button')
$(Set-Text 'name' 'resume')
$(Set-Text 'text' '继续')
$(Select-Choice 'action' 3)
0.5s key  Ctrl+D
0.3s shot 2_copied.png
$(Set-Text 'name' 'options')
$(Set-Text 'text' '设置')
$(Select-Choice 'action' 1)
0.3s click ui.field.target
0.3s shot 3_target.png
5    click choice.0
0.5s key  Ctrl+Z
0.5s shot 4_undone.png
0.3s key  Ctrl+Y
0.3s move ui.canvas
0.3s wheel 4
0.3s shot 5_zoomed.png
0.3s click ui.zoom
1s   alloc 60
1.5s click ui.try
0.5s click ui.canvas.options
0.5s shot 6_trial.png
0.3s click ui.canvas.button
0.5s click ui.canvas.resume
0.5s shot 7_trial_ended.png
0.5s quit now
"@ $window
Test-Line 'options.ui' 'control.slider.setting = setting.audio.master'
Test-Line 'options.ui' 'control.button.action = back'
Test-Line 'pause.ui' 'control.resume.action = resume'
Test-Line 'pause.ui' 'control.options.action = open'
Test-Line 'pause.ui' 'control.options.target = options'
$bytes = ($log | Select-String -Pattern 'alloc: (\d+) bytes' | Select-Object -First 1).Matches[0].Groups[1].Value
Test-That ([int]$bytes -lt 1440) "no managed allocation per frame while idle ($bytes bytes over 60 frames)"

# 2. The game uses what the editor wrote.
$null = Invoke-Scenario 'play' @"
1s   pad  start 1
5    pad  start 0
0.3s expect pause
0.3s shot 1_pause.png
5    pad  dpad_down 1
5    pad  dpad_down 0
5    pad  south 1
5    pad  south 0
0.3s expect options
0.3s shot 2_options.png
5    pad  east 1
5    pad  east 0
0.3s expect pause
5    pad  start 1
5    pad  start 0
0.3s expect none
0.5s quit now
"@ @('--scene', 'shadowbox', '--play', '--size', '1280x720')

# 3. Changes by dragging, the engine's screens, a file broken from outside, a large interface.
Add-Content -Path (Join-Path $content 'ui/options.ui') -Value "control.slider.colour = red" -Encoding utf8NoBOM
$null = Invoke-Scenario 'edit' @"
1.5s click menu.window
0.5s click window.ui
0.5s click ui.screens
0.3s shot 1_screens.png
5    click ui.screen.options
0.5s shot 2_broken.png
0.3s click ui.screens
0.3s click ui.screen.settings
0.5s click ui.row.list
0.3s shot 3_engine.png
0.3s click ui.screens
0.3s click ui.screen.pause
0.5s press ui.row.options
5    move  ui.row.options@0,-10
5    move  ui.row.resume
10   release ui.row.resume
0.5s click ui.row.menu
0.3s press ui.field.width
5    move  ui.field.width@20,0
5    move  ui.field.width@60,0
5    move  ui.field.width@90,0
5    release ui.field.width@90,0
0.5s click ui.size
0.3s click ui.size.3
0.3s click ui.scale
0.3s click ui.scale.1.5
0.5s shot 4_narrow_150.png
0.3s key  Ctrl+Z
0.5s shot 5_width_undone.png
0.3s scale 1.5
0.8s shot 6_editor_150.png
0.5s quit now
"@ $($window + @('--scene', (Join-Path $content 'scenes/hall.scene')))
Test-Line 'pause.ui' 'control.menu.width = 360'
$pause = Get-Content (Join-Path $content 'ui/pause.ui') -Encoding utf8
Test-That ([Array]::IndexOf($pause, 'control.options.type = button') -lt [Array]::IndexOf($pause, 'control.resume.type = button')) 'a row dragged onto another stands in front of it'

if ($script:failed) { Write-Host "verify-ui-editor: $($script:failed) check(s) failed; see $Out"; exit 1 }
Write-Host "verify-ui-editor: all checks passed; screenshots in $Out"
exit 0
