#requires -Version 7
<#
.SYNOPSIS
  UI kit check (docs/引擎内表现设计.md, item 23): drives ZTestbed windows with UI scripts through the widget gallery and
  every tool panel at 100 % and 150 % scale and in a narrow window, saves the screenshots, and checks what can be checked
  without eyes: popups and Esc, writing back a tuned value, no managed allocation while idle, theme hot reload.
.OUTPUTS
  Screenshots and logs under -Out (default out/ui-kit). Prints one line per check; exit 0 when all pass, 1 otherwise.
  Needs a Debug build (the tool UI is not in Release) and a desktop session. No window appears
  (-Show opens them; leave the mouse off them then).
#>
param(
    [string]$Exe = 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe',
    [string]$Out = 'out/ui-kit',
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
if (-not (Test-Path $Exe)) { Write-Host "verify-ui-kit: $Exe not found; build first (dotnet build ZEngine.slnx -c Debug)"; exit 1 }
if (Test-Path $Out) { Remove-Item -Recurse -Force $Out }
New-Item -ItemType Directory -Force $Out | Out-Null
$script:failed = 0

function Test-That([bool]$Condition, [string]$What) {
    if ($Condition) { Write-Host "  ok    $What" } else { Write-Host "  FAIL  $What"; $script:failed++ }
}

# Runs one window with a UI script and checks its exit code, its script errors and that every shot was written; returns the log.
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
    Write-Host "verify-ui-kit: $Name (exit $code)"
    $errors = @($log | Select-String -Pattern 'error: ui-script|Assertion failed')
    Test-That ($code -eq 0 -and $errors.Count -eq 0) "$Name`: ran to the end$(if ($errors.Count) { " ($($errors[0]))" })"
    $shots = @([regex]::Matches($Steps, '(?m)\sshot\s+(\S+)') | ForEach-Object { $_.Groups[1].Value })
    $missing = @($shots | Where-Object { -not (Test-Path (Join-Path $dir $_)) })
    Test-That ($missing.Count -eq 0) "$Name`: $($shots.Count) screenshots$(if ($missing.Count) { ", missing $($missing -join ', ')" })"
    return $log
}

# Every "alloc 60" step of a scenario must find no allocation that repeats every frame (the smallest object, 24 bytes, would
# add up to 1440); a single one, e.g. a buffer that grows once, is printed but passes.
function Test-NoAllocation($Log, [int]$Count, [string]$Name) {
    $reports = @($Log | Select-String -Pattern 'alloc: (\d+) bytes' | ForEach-Object { $_.Matches[0].Groups[1].Value })
    Test-That ($reports.Count -eq $Count -and @($reports | Where-Object { [int]$_ -ge 1440 }).Count -eq 0) "$Name`: no managed allocation per frame while idle (bytes over 60 frames: $($reports -join ', '))"
}

# Window coordinates of 100 % scale as the script wants them at another scale.
function At([int]$X, [int]$Y, [double]$Scale) { "$([int]($X * $Scale)),$([int]($Y * $Scale))" }

# 1. The gallery: its three pages, then every popup. Esc must close the popup only: the run goes on to the last shot.
foreach ($case in @(@{ Name = 'gallery-100'; Scale = 1.0; Size = '1280x720' }, @{ Name = 'gallery-150'; Scale = 1.5; Size = '1600x1000' })) {
    $s = $case.Scale
    $log = Invoke-Scenario $case.Name @"
1s   scale $s
0.5s shot  01-widgets.png
0    alloc 60
62   move  $(At 400 620 $s)
5    wheel -60
20   shot  02-widgets-end.png
0    click gallery.toast
0.4s shot  03-toast.png
0    click $(At 90 127 $s)
20   shot  04-states.png
0    alloc 60
62   click $(At 160 127 $s)
20   shot  05-tokens.png
0    move  $(At 400 620 $s)
5    wheel -60
20   shot  06-tokens-end.png
0    alloc 60
62   click $(At 41 127 $s)
10   move  $(At 400 620 $s)
5    wheel 60
20   move  $(At 60 189 $s)
0.8s shot  07-tooltip.png
0    rclick gallery.number
20   shot  08-context-menu.png
0    key   Escape
10   click $(At 424 326 $s)
20   shot  09-color.png
0    key   Escape
10   click gallery.curve
20   shot  10-curve.png
0    key   Escape
10   click gallery.choice
20   shot  11-choice.png
0    key   Escape
10   click gallery.asset
20   text  lamp
10   shot  12-asset.png
0    key   Escape
10   shot  13-closed.png
0    quit  now
"@ @('--scene', 'triangle', '--ui-gallery', '--size', $case.Size)
    Test-NoAllocation $log 3 $case.Name
}

# 2. The panels on a scratch copy of rainyard.params (what it refers to lies next to it): tune, look, search, save.
$assets = Join-Path $Out 'assets'
New-Item -ItemType Directory -Force $assets | Out-Null
foreach ($folder in 'palettes', 'particles') { Copy-Item -Recurse (Join-Path $root "testbed/assets/$folder") $assets }
$source = Join-Path $root 'testbed/assets/rainyard.params'
foreach ($case in @(@{ Name = 'panels-100'; Scale = 1.0; Size = '1280x720' }, @{ Name = 'panels-150'; Scale = 1.5; Size = '1920x1080' }, @{ Name = 'panels-narrow'; Scale = 1.0; Size = '640x360' })) {
    $params = Join-Path $assets "$($case.Name).params"
    Copy-Item $source $params
    $log = Invoke-Scenario $case.Name @"
1s   scale $($case.Scale)
1s   shot  01-toolbar.png
0    alloc 60
62   click toolbar.tuning
10   click tuning.group.camera
10   click tuning.group.light
20   shot  02-tuning.png
0    alloc 60
62   click tuning.group.camera
10   click tuning.group.light
10   click tuning.filter
5    text  fog.density
20   press tuning.key.fog.density
5    move  $(if ($case.Name -eq 'panels-narrow') { '630,300' } else { At 1260 500 $case.Scale })
5    release $(if ($case.Name -eq 'panels-narrow') { '630,300' } else { At 1260 500 $case.Scale })
20   shot  03-edited.png
0    rclick tuning.key.fog.density
20   shot  04-menu.png
0    key   Escape
10   click tuning.save
20   shot  05-saved.png
0    click tuning.filter
5    text  zzz
20   shot  06-nothing-found.png
0    click toolbar.tuning
10   click toolbar.weather
20   shot  07-weather.png
0    click toolbar.tuning
20   shot  08-weather-beside-tuning.png
0    click toolbar.weather
10   click toolbar.tuning
10   click hotreload.icon
20   shot  09-hot-reload.png
0    click hotreload.icon
10   click toolbar.help
20   shot  10-help-menu.png
0    key   Escape
10   quit  now
"@ @('--scene', (Join-Path $root 'testbed/assets/rainyard.scene'), '--params', $params, '--size', $case.Size)
    Test-NoAllocation $log 2 $case.Name
    $changed = @(Compare-Object (Get-Content $source) (Get-Content $params) | Where-Object SideIndicator -EQ '=>' | ForEach-Object InputObject)
    Test-That ($changed.Count -eq 1 -and $changed[0] -match '^fog\.density = [\d.]+ @tuned$') "$($case.Name): saving wrote one line ($($changed -join ' | '))"
}

# 3. The feedback panel at 150 % (verify-feedback-panel.ps1 covers what it records) and the weather panel during play.
Invoke-Scenario 'feedback-150' @"
1s   scale 1.5
1s   click toolbar.weather
20   shot  01-weather-playing.png
0    click toolbar.weather
10   key   F9
0.6s text  跳起来穿墙了 jump
5    shot  02-feedback.png
0    key   Return
0.6s shot  03-saved.png
0    quit  now
"@ @('--scene', (Join-Path $root 'testbed/assets/rainyard.scene'), '--params', (Join-Path $assets 'panels-150.params'), '--play', '--size', '1600x1000') | Out-Null

# 4. Theme hot reload: a changed accent applies at once; a broken file is reported and the last good theme stays.
$theme = Join-Path $root 'src/ZEngine.Core/Theme/editor.theme'
$original = [IO.File]::ReadAllText($theme)
$job = Start-ThreadJob {
    Start-Sleep -Seconds 3
    [IO.File]::WriteAllText($using:theme, ($using:original -replace '(?m)^color\.accent = \w+', 'color.accent = d58ae0'))
    Start-Sleep -Seconds 3
    [IO.File]::WriteAllText($using:theme, ($using:original -replace '(?m)^color\.accent = \w+', 'color.accent = purple'))
}
try {
    $log = Invoke-Scenario 'theme' @"
1s   shot  01-before.png
4s   shot  02-changed.png
3.5s shot  03-broken.png
0    quit  now
"@ @('--scene', 'triangle', '--ui-gallery')
}
finally {
    $job | Wait-Job | Remove-Job
    [IO.File]::WriteAllText($theme, $original)
}
Test-That ([bool]($log | Select-String -SimpleMatch 'color.accent')) 'theme: the broken value is reported with its key'

if ($script:failed -gt 0) { Write-Host "verify-ui-kit: FAILED ($($script:failed) check(s)); logs and screenshots in $Out"; exit 1 }
Write-Host "verify-ui-kit: pass -> $Out (look at the screenshots: clipping, overflow, crowding and Chinese text need eyes)"
exit 0
