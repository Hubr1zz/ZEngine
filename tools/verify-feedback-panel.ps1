#requires -Version 7
<#
.SYNOPSIS
  Playtest feedback panel check (docs/引擎内表现设计.md, item 1): drives ZTestbed windows with UI scripts (button, F9,
  typed Chinese note, Enter, Esc, hidden tool layer, narrow window), saves screenshots with the tool UI on them and
  checks the written entries, the pause and the headless replay of clips recorded around the pause.
.OUTPUTS
  Screenshots and logs under -Out (default out/feedback-panel). Prints one line per check; exit 0 when all pass, 1 otherwise.
  Needs a Debug build (the tool UI is not in Release) and a desktop session; no window appears without -Show.
#>
param(
    [string]$Exe = 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe',
    [string]$Out = 'out/feedback-panel',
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
if (-not (Test-Path $Exe)) { Write-Host "verify-feedback-panel: $Exe not found; build first (dotnet build ZEngine.slnx -c Debug)"; exit 1 }
if (Test-Path $Out) { Remove-Item -Recurse -Force $Out }
New-Item -ItemType Directory -Force $Out | Out-Null
$script:failed = 0

function Test-That([bool]$Condition, [string]$What) {
    if ($Condition) { Write-Host "  ok    $What" } else { Write-Host "  FAIL  $What"; $script:failed++ }
}

# Runs one window with a UI script; returns the log lines.
function Invoke-Scenario([string]$Name, [string]$Steps, [string[]]$Arguments) {
    $dir = Join-Path $Out $Name
    New-Item -ItemType Directory -Force $dir | Out-Null
    $scriptPath = Join-Path $dir 'steps.uiscript'
    Set-Content -Path $scriptPath -Value $Steps -Encoding utf8NoBOM
    $env:ZTESTBED_UI_SCRIPT = $scriptPath
    try { $log = & $Exe @($Arguments + @($visibility, '--out', $dir)) 2>&1 | ForEach-Object { "$_" } }
    finally { Remove-Item Env:ZTESTBED_UI_SCRIPT }
    $code = $LASTEXITCODE
    Set-Content -Path (Join-Path $dir 'run.log') -Value $log -Encoding utf8NoBOM
    Write-Host "verify-feedback-panel: $Name (exit $code)"
    Test-That ($code -eq 0) "$Name exits with 0"
    return $log
}

# Entries of a scenario in the order they were recorded: folder, key/value table, raw lines.
function Get-Entries([string]$Name) {
    $feedback = Join-Path $Out "$Name/feedback"
    if (-not (Test-Path $feedback)) { return @() }
    Get-ChildItem -Directory $feedback | ForEach-Object {
        $lines = Get-Content (Join-Path $_.FullName 'entry.feedback') -Encoding utf8
        $values = @{}
        foreach ($line in $lines) { if ($line -match '^feedback\.(\S+) = (.*)$') { $values[$Matches[1]] = $Matches[2] } }
        [pscustomobject]@{ Dir = $_.FullName; Values = $values; Lines = $lines }
    } | Sort-Object { [long]$_.Values['tick'] }
}

function Test-Entry($Entry, [string]$Note, [string]$What) {
    Test-That ($Entry.Values['note'] -ceq $Note) "$What note is '$Note' (got '$($Entry.Values['note'])')"
    Test-That ($Entry.Lines.Count -eq 17 -and $Entry.Values.Count -eq 16) "$What keeps its 16 keys and the header comment"
    foreach ($file in 'clip.replay', 'screenshot.png') { Test-That (Test-Path (Join-Path $Entry.Dir $file)) "$What has $file" }
}

# The pause: every "panel open at tick N" is followed by "panel closed at tick N" with the same N.
function Test-Paused($Log, [int]$Panels, [string]$Name) {
    $opened = @($Log | Select-String -Pattern 'panel open at tick (\d+)' | ForEach-Object { $_.Matches[0].Groups[1].Value })
    $closed = @($Log | Select-String -Pattern 'panel closed at tick (\d+)' | ForEach-Object { $_.Matches[0].Groups[1].Value })
    Test-That ($opened.Count -eq $Panels -and ($opened -join ',') -eq ($closed -join ',')) "$Name`: no tick ran while the panel was open (open at $($opened -join ','), closed at $($closed -join ','))"
}

function Test-Replay($Entry, [string]$What) {
    $log = & $Exe --replay (Join-Path $Entry.Dir 'clip.replay') 2>&1 | ForEach-Object { "$_" }
    $matches = [bool]($log | Select-String -SimpleMatch 'end hash matches')
    Test-That ($LASTEXITCODE -eq 0 -and $matches) "$What replays headless to the recorded end hash ($($Entry.Values['clip_ticks']) ticks)"
}

function Test-Shots([string]$Name, [string[]]$Files) {
    foreach ($file in $Files) {
        $path = Join-Path $Out "$Name/$file"
        Test-That ((Test-Path $path) -and (Get-Item $path).Length -gt 0) "screenshot $Name/$file"
    }
}

# git refuses repositories owned by another user (e.g. on some external drives); trust this one for this process only.
git -C $root rev-parse HEAD 2>$null | Out-Null
if ($LASTEXITCODE -ne 0) {
    $env:GIT_CONFIG_COUNT = '1'
    $env:GIT_CONFIG_KEY_0 = 'safe.directory'
    $env:GIT_CONFIG_VALUE_0 = $root -replace '\\', '/'
    Write-Host 'verify-feedback-panel: git needs safe.directory here; set for this process only'
}

# 1. Panel: toolbar button, note in Chinese, Enter, F9, Esc, F9 with the tool layer hidden. The tree is made dirty
#    with an untracked file so the orange dot and its tooltip are on the screenshots.
$dirtyMarker = Join-Path $root 'testbed/ZTestbed/verify-feedback-dirty.tmp'
Set-Content -Path $dirtyMarker -Value 'temporary file of tools/verify-feedback-panel.ps1'
try {
    $log = Invoke-Scenario 'panel' @'
1s   shot  01-toolbar.png
0    move  toolbar.feedback
0.8s shot  02-button-tooltip.png
0    click toolbar.feedback
0.6s shot  03-panel-open.png
0    text  跳起来 穿墙了 jump
5    shot  04-note-typed.png
0    move  feedback.dirty
0.8s shot  05-dirty-tooltip.png
0    move  feedback.screenshot
0.8s shot  06-directory-tooltip.png
0    key   Return
0.6s shot  07-after-enter.png
0.6s key   F9
0.6s shot  08-second-panel.png
0    key   Escape
0.6s shot  09-after-escape.png
0    key   F1
5    key   F9
0.6s shot  10-panel-while-hidden.png
0    text  隐藏工具层时记的
5    key   Return
0.6s shot  11-hidden-after-enter.png
0    quit  now
'@ @('--scene', 'shadowbox', '--play')
}
finally { Remove-Item $dirtyMarker }
$entries = @(Get-Entries 'panel')
Test-That ($entries.Count -eq 3) "panel: three entries saved (got $($entries.Count))"
if ($entries.Count -eq 3) {
    Test-Entry $entries[0] '跳起来 穿墙了 jump' 'panel: entry 1 (button, Enter)'
    Test-Entry $entries[1] '(待填)' 'panel: entry 2 (F9, Esc)'
    Test-Entry $entries[2] '隐藏工具层时记的' 'panel: entry 3 (F9 while hidden, Enter)'
    Test-That ($entries[0].Values['commit'] -match '^[0-9a-f]{40}$' -and $entries[0].Values['commit_dirty'] -eq '1') 'panel: commit recorded and marked dirty'
    $entries | ForEach-Object { Test-Replay $_ "panel: clip at tick $($_.Values['tick'])" }
}
Test-Paused $log 3 'panel'
Test-Shots 'panel' @('01-toolbar.png', '02-button-tooltip.png', '03-panel-open.png', '04-note-typed.png', '05-dirty-tooltip.png', '06-directory-tooltip.png', '07-after-enter.png', '08-second-panel.png', '09-after-escape.png', '10-panel-while-hidden.png', '11-hidden-after-enter.png')

# 2. Replay across the pause: creatures walk on their own, so the state changes without input. The second clip starts
#    before the first panel opened and ends after it closed. The tree is as it is (no dot when it is clean).
$log = Invoke-Scenario 'pause' @'
3s   key   F9
0.6s shot  01-panel-open.png
0    text  第一条
2s   key   Return
3s   key   F9
0.6s shot  02-second-panel.png
0    key   Escape
0.4s quit  now
'@ @('--scene', 'lizard', '--play')
$entries = @(Get-Entries 'pause')
Test-That ($entries.Count -eq 2) "pause: two entries saved (got $($entries.Count))"
if ($entries.Count -eq 2) {
    Test-Entry $entries[0] '第一条' 'pause: entry 1'
    Test-Entry $entries[1] '(待填)' 'pause: entry 2'
    $pauseTick = [long]$entries[0].Values['tick']
    $start = [long]$entries[1].Values['clip_start_tick']
    $end = [long]$entries[1].Values['tick']
    Test-That ($start -lt $pauseTick -and $pauseTick -lt $end) "pause: clip 2 (ticks $start..$end) spans the pause at tick $pauseTick"
    $entries | ForEach-Object { Test-Replay $_ "pause: clip at tick $($_.Values['tick'])" }
}
Test-Paused $log 2 'pause'
Test-Shots 'pause' @('01-panel-open.png', '02-second-panel.png')

# 3. Narrow window with a long note: the note column shrinks, the field scrolls.
$log = Invoke-Scenario 'narrow' @'
1s   key   F9
0.6s text  很长的一句备注，用来看窄窗口里输入框怎么滚动 a long note to see how the field scrolls in a narrow window
5    shot  01-narrow-640.png
0    key   Return
0.4s quit  now
'@ @('--scene', 'shadowbox', '--play', '--size', '640x360')
$entries = @(Get-Entries 'narrow')
Test-That ($entries.Count -eq 1) "narrow: one entry saved (got $($entries.Count))"
if ($entries.Count -eq 1) { Test-Entry $entries[0] '很长的一句备注，用来看窄窗口里输入框怎么滚动 a long note to see how the field scrolls in a narrow window' 'narrow: entry' }
Test-Shots 'narrow' @('01-narrow-640.png')

if ($script:failed -gt 0) { Write-Host "verify-feedback-panel: FAILED ($($script:failed) check(s)); logs and screenshots in $Out"; exit 1 }
Write-Host "verify-feedback-panel: pass -> $Out"
exit 0
