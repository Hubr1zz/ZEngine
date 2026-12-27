#requires -Version 7
<#
.SYNOPSIS
  Tests the parts of tools/check.ps1 that decide what runs and when: the scope of -Fast (tools/check-scope.ps1) and the
  machine-wide GPU lock (tools/gpu-lock.ps1, under another mutex name, so real checks are not disturbed). Needs no build
  and no GPU, takes about 10 seconds.
.OUTPUTS
  One line per check; exit 0 when all pass, 1 otherwise.
#>
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'check-scope.ps1')
$root = Split-Path -Parent $PSScriptRoot
$script:failed = 0

function Test-That([bool]$Condition, [string]$What) {
    if ($Condition) { Write-Host "  ok    $What" } else { Write-Host "  FAIL  $What"; $script:failed++ }
}

# $Tests: project names, 'all' or ''.
function Test-Scope([string[]]$Paths, [bool]$Code, [string]$Tests, [bool]$Gpu) {
    $scope = Get-CheckScope $root $Paths
    $names = $scope.AllTests ? 'all' : (($scope.Tests | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) }) -join ' ')
    Test-That ($scope.Code -eq $Code -and $names -eq $Tests -and $scope.Gpu -eq $Gpu) "$($Paths -join ' + ') -> code $Code, tests '$Tests', gpu $Gpu (got $($scope.Code), '$names', $($scope.Gpu))"
}

Write-Host 'verify-check: scope'
Test-Scope 'games/Empty/EmptyBrain.cs' $true 'Empty.Tests' $false
Test-Scope 'games/Proto/ProtoBrain.cs' $true 'Proto.Tests' $false
Test-Scope 'games/Empty/EmptyBrain.cs', 'games/Proto/ProtoBrain.cs', 'docs/x.md' $true 'Empty.Tests Proto.Tests' $false
Test-Scope 'games/Empty.Editor/X.cs' $true '' $false
Test-Scope 'src/ZEngine.Render/Shaders/present.wgsl' $true 'all' $true
Test-Scope 'src/ZEngine.WebGPU/Manual/X.cs' $true 'all' $true
Test-Scope 'src/ZEngine.Core/X.cs' $true 'all' $false
Test-Scope 'src/ZEngine.Editor/X.cs' $true 'ZEngine.Tests' $false
Test-Scope 'src/ZEngine.Runtime/WindowRun.cs' $true 'Proto.Tests' $false
Test-Scope 'src/ZEngine.Runtime/Defaults/weather.params' $true 'all' $false   # ZEngine.Tests reads it by path, without a reference
Test-Scope 'games/Empty.App/Program.cs' $true '' $false   # built, no tests
Test-Scope 'src/ZEngine.Platform/ui.params' $true 'all' $false   # compiled in, so not a text change
Test-Scope 'src/ZEngine.Analyzers/X.cs' $true 'all' $false
Test-Scope 'tests/ZEngine.Tests/GpuDrivenTests.cs' $true 'ZEngine.Tests' $true          # an edited GPU test runs
Test-Scope 'tests/ZEngine.Tests/AudioKit.cs' $true 'Proto.Tests ZEngine.Tests' $false   # linked into Proto.Tests
Test-Scope 'games/Proto.Tests/Scenes/flat.scene' $true 'all' $false                     # read by other test projects too
Test-Scope 'testbed/assets/a2_shaft.params', 'games/Empty/assets/x.scene', 'assets/decor/models/decor.materials', 'docs/x.md', 'tools/check.ps1' $false '' $false
Test-Scope 'testbed/assets/particles/x.wgsl' $true 'all' $true                          # no rule: everything
Test-Scope 'Directory.Build.props' $true 'all' $true
Test-Scope 'newfolder/X.cs' $true 'all' $true
foreach ($game in Get-ChildItem (Join-Path $root 'games') -Directory -Filter '*.Tests') {
    $name = $game.Name -replace '\.Tests$', ''
    Test-That ("games/$name.Tests/$name.Tests.csproj" -in (Get-CheckScope $root "games/$name/X.cs").Tests) "code of games/$name runs $name.Tests"
}

Write-Host 'verify-check: GPU lock'
$folder = Join-Path ([IO.Path]::GetTempPath()) "zengine-verify-check-$PID"
New-Item -ItemType Directory -Force $folder | Out-Null
$prelude = ". '$(Join-Path $PSScriptRoot 'gpu-lock.ps1')'; `$gpuLockName = 'ZEngineGpuCheckTest$PID'; `$gpuLockFile = '$(Join-Path $folder 'holder.txt')';"
$started = [Collections.Generic.List[object]]::new()

function Start-Holder([string]$Name, [string]$Body) {
    $process = Start-Process pwsh -ArgumentList '-NoProfile', '-OutputFormat', 'Text', '-EncodedCommand', ([Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes("$prelude $Body"))) -PassThru -NoNewWindow -RedirectStandardOutput (Join-Path $folder "$Name.txt")
    $started.Add($process)
    return $process
}

function Wait-File([string]$Name) {
    $limit = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path (Join-Path $folder $Name))) {
        if ($limit.Elapsed.TotalSeconds -gt 30) { throw "no $Name after 30 s" }
        Start-Sleep -Milliseconds 50
    }
}

function Read-Output([string]$Name) { return [string](Get-Content (Join-Path $folder "$Name.txt") -Raw) }

try {
    $first = Start-Holder 'first' "Enter-GpuLock 'first'; New-Item '$folder/first.held' | Out-Null; Start-Sleep 3; New-Item '$folder/first.done' | Out-Null; Exit-GpuLock"
    Wait-File 'first.held'
    $second = Start-Holder 'second' "Enter-GpuLock 'second'; `"first done: `$(Test-Path '$folder/first.done')`"; pwsh -NoProfile -Command { . '$(Join-Path $PSScriptRoot 'gpu-lock.ps1')'; `"child inside: `$(Test-GpuLock)`" }; Exit-GpuLock; `"after: `$(Test-GpuLock)`""
    $first.WaitForExit()
    $second.WaitForExit()
    $log = Read-Output 'second'
    Test-That ($log -match "second waits for first in .+\(pid $($first.Id), since") 'the one that waits says for whom'
    Test-That ($log -match 'first done: True') 'the second starts after the first has released the lock'
    Test-That ($log -match 'child inside: True' -and $log -match 'after: False') 'child processes of the holder count as inside, and nobody after the release'

    $dying = Start-Holder 'dying' "Enter-GpuLock 'dying'; New-Item '$folder/dying.held' | Out-Null; Start-Sleep 60"
    Wait-File 'dying.held'
    $heir = Start-Holder 'heir' "New-Item '$folder/heir.started' | Out-Null; Enter-GpuLock 'heir'; 'heir has it'; Exit-GpuLock"
    Wait-File 'heir.started'
    Start-Sleep 1
    $dying.Kill()
    $heir.WaitForExit()
    $log = Read-Output 'heir'
    Test-That ($log -match 'without releasing' -and $log -match 'heir has it') 'a holder that was killed does not block the next one'

    $limited = Start-Holder 'limited' "`$mutex = [Threading.Mutex]::new(`$true, `$gpuLockName); New-Item '$folder/hand.held' | Out-Null; Start-Sleep 4; `$mutex.ReleaseMutex()"
    Wait-File 'hand.held'
    $impatient = Start-Holder 'impatient' "try { Enter-GpuLock 'impatient' 0 } catch { `"gave up: `$_`" }"
    $impatient.WaitForExit()
    $limited.WaitForExit()
    Test-That ((Read-Output 'impatient') -match 'by hand' -and (Read-Output 'impatient') -match 'gave up: no GPU lock') 'a mutex held by hand is named as such, and waiting has a limit'
}
finally {
    $started | Where-Object { -not $_.HasExited } | ForEach-Object { $_.Kill() }
    Remove-Item -Recurse -Force $folder
}

Write-Host "verify-check: $($script:failed ? "$($script:failed) check(s) failed" : 'all checks pass')"
exit ($script:failed ? 1 : 0)
