#requires -Version 7
<#
.SYNOPSIS
  One-command check: build (warnings as errors, analyzers incl. D17 ids), asset spec, id check against the trunk, tests (including Gpu),
  headless renders, replay determinism, pictures against the reference commit.
.DESCRIPTION
  -Fast is for iterating, not for merging: it builds, then runs only the test projects that the files changed since the
  reference commit can affect (tools/check-scope.ps1); GPU tests and renders only for changes in the renderer, never the
  picture comparison; when only text changed, neither build nor tests, just the text checks. The result line says what
  was not run. tools/gate.ps1 always runs the full check.
  -Approved is for tools/gate.ps1: result.json then says whether the approval of that review page still holds.
  Everything that creates a GPU device runs inside the machine-wide lock of tools/gpu-lock.ps1.
.OUTPUTS
  Prints only failures; on success a single line "check: pass (Ns: time per step)", with a note when zaudio.dll is missing or the Git LFS push hook is not installed.
  A failure line ends with the times too. <Out>/steps.txt has start, end and seconds of every step.
  <Out>/summary.json says which commit was checked and how it ended, for tools that must not take an older run for this one.
  Exit code: 0 pass, 1 a check failed, 2 needs human review (out/check/compare/review.html), 3 the check itself could not run (no GPU adapter, missing tools, a test run that hung, script error).
.EXAMPLE
  pwsh -NoProfile -File tools/check.ps1 -Fast              # what changed since the fork point from master
  pwsh -NoProfile -File tools/check.ps1 -Fast -Ref HEAD    # only the uncommitted changes
#>
param([string]$Out = 'out/check', [string]$Ref = '', [string]$IdBase = $Ref, [string]$TestHangLimit = '5m', [switch]$Fast, [string]$Approved = '')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'gpu-lock.ps1')
. (Join-Path $PSScriptRoot 'check-scope.ps1')
$root = Split-Path -Parent $PSScriptRoot
$timer = [Diagnostics.Stopwatch]::StartNew()
$noAdapter = 'no GPU adapter available'
$steps = [Collections.Generic.List[object]]::new()
$cpuTests = $null
$checked = $null

# The commit and whether anything is not in it; null when git cannot tell.
function Get-Checked {
    $safe = "safe.directory=$($root -replace '\\', '/')"
    $head = git -C $root -c $safe rev-parse HEAD 2>$null
    if ($LASTEXITCODE -ne 0) { return $null }
    return @{ Head = $head; Dirty = [bool](git -C $root -c $safe status --porcelain 2>$null) }
}

# <Out>/summary.json. Never a reason to fail: without it a reader only knows less.
function Write-Summary([int]$Code, [string]$Message) {
    try {
        $now = Get-Checked
        if (-not $checked -or -not $now) { return }
        New-Item -ItemType Directory -Force $Out | Out-Null
        [ordered]@{
            format = 1
            head = $checked.Head
            dirty = $checked.Dirty -or $now.Dirty -or $now.Head -ne $checked.Head
            fast = [bool]$Fast
            exit_code = $Code
            message = $Message
            finished = Get-Date -Format o
        } | ConvertTo-Json | Set-Content (Join-Path $Out 'summary.json')
    }
    catch { Write-Host "check: could not write summary.json: $_" }
}

# Ends the running step and starts the next one ('' = none).
function Start-Step([string]$Name) {
    $now = Get-Date
    if ($steps.Count -gt 0 -and -not $steps[-1].End) { $steps[-1].End = $now }
    if ($Name) { $steps.Add([pscustomobject]@{ Name = $Name; Start = $now; End = $null }) }
}

# Files that Git LFS should have put in the checkout but which are still its ~130-byte pointer texts (models, sounds,
# big pictures: .gitattributes). Empty when the repository does not use LFS, as the public copy.
function Get-LfsPointerFiles([string]$Root) {
    $attributes = Join-Path $Root '.gitattributes'
    if (-not (Test-Path $attributes) -or -not (Select-String -Path $attributes -Pattern 'filter=lfs' -Quiet)) { return @() }
    $tracked = @(git -C $Root -c "safe.directory=$($Root -replace '\\', '/')" lfs ls-files -n 2>$null)
    if ($LASTEXITCODE -ne 0) { return @('git lfs is not installed (https://git-lfs.com), so the models, sounds and big pictures here are pointer texts') }
    return @($tracked | Where-Object { $file = Join-Path $Root $_; (Test-Path -LiteralPath $file) -and (Get-Item -LiteralPath $file).Length -lt 1024 -and [IO.File]::ReadAllText($file).StartsWith('version https://git-lfs') })
}

# True when the repository uses LFS and nothing would upload its files on a push (the hook of "git lfs install").
function Test-LfsPushHookMissing([string]$Root) {
    $attributes = Join-Path $Root '.gitattributes'
    if (-not (Test-Path $attributes) -or -not (Select-String -Path $attributes -Pattern 'filter=lfs' -Quiet)) { return $false }
    $hooks = git -C $Root -c "safe.directory=$($Root -replace '\\', '/')" rev-parse --path-format=absolute --git-path hooks
    $hook = Join-Path $hooks 'pre-push'
    return -not (Test-Path $hook) -or -not (Select-String -Path $hook -Pattern 'git lfs' -Quiet)
}

# "12.3s: build 4.0, index 1.2, ..." ('gpu wait' only when there was one); also writes <Out>/steps.txt.
function Get-StepTimes {
    Start-Step ''
    New-Item -ItemType Directory -Force $Out | Out-Null
    $steps | ForEach-Object { "{0:HH:mm:ss.fff}`t{1:HH:mm:ss.fff}`t{2:F1}`t{3}" -f $_.Start, $_.End, ($_.End - $_.Start).TotalSeconds, $_.Name } | Set-Content (Join-Path $Out 'steps.txt')
    $seconds = [ordered]@{}
    $steps | ForEach-Object { $seconds[$_.Name] += ($_.End - $_.Start).TotalSeconds }
    $times = $seconds.Keys | Where-Object { $_ -ne 'gpu wait' -or $seconds[$_] -ge 0.5 } | ForEach-Object { '{0} {1:F1}' -f $_, $seconds[$_] }
    return '{0:F1}s: {1}' -f $timer.Elapsed.TotalSeconds, ($times -join ', ')
}

function Stop-Check([int]$Code, [string]$Message, $Log) {
    Write-Host "check: $Message [$(Get-StepTimes)]"
    if ($Log) { $Log | ForEach-Object { Write-Host "  $_" } }
    Write-Summary $Code $Message
    exit $Code
}

# git refuses repositories on file systems without ownership (exFAT, network shares) until they are allowed once.
# A worktree needs its main repository allowed too: one entry for the main checkout, one '/*' prefix entry for everything under it.
function Get-SafeDirectoryHint {
    $main = $root
    $gitFile = Join-Path $root '.git'
    if (Test-Path $gitFile -PathType Leaf) {
        $gitDir = ((Get-Content $gitFile -Raw) -replace '^gitdir:\s*', '').Trim() -replace '\\', '/'
        $index = $gitDir.IndexOf('/.git/')
        if ($index -gt 0) { $main = $gitDir.Substring(0, $index) }
    }
    $main = $main -replace '\\', '/'
    return @('hint: allow this repository and its worktrees once (git 2.46+ for the /* entry), then rerun:', "  git config --global --add safe.directory `"$main`"", "  git config --global --add safe.directory `"$main/*`"")
}

function Test-NoAdapter($Log) {
    return [bool]($Log | Select-String -SimpleMatch $noAdapter)
}

# The tests that had not finished when the run ended early (vstest writes a sequence file only then).
function Get-UnfinishedTests([string]$Results) {
    return @(Get-ChildItem -Recurse -File -Filter 'Sequence_*.xml' -Path $Results -ErrorAction SilentlyContinue |
        ForEach-Object { ([xml](Get-Content $_.FullName -Raw)).TestSequence.Test } |
        Where-Object { $_.Completed -eq 'False' } |
        ForEach-Object { "unfinished: $($_.DisplayName)" })
}

# The first GPU step takes the lock and the check keeps it to its end: releasing it in between would queue up to three times.
function Start-GpuStep([string]$Name) {
    Start-Step 'gpu wait'
    Enter-GpuLock 'check.ps1'
    Start-Step $Name
}

# 3. tests. Those that need the GPU ([Trait("Category", "Gpu")]) run inside the GPU lock, all others at the same time outside of it.
# The others get a GPU backend that does not exist: a test that creates a device without the trait fails instead of slipping past the lock.
function Invoke-Tests([string]$Target, [bool]$Gpu) {
    # No test starting or ending for $TestHangLimit is a hang (the GPU driver can deadlock): end the run and report 3.
    # The folder is cleared first: sequence files of an earlier hang would be listed again.
    $results = Join-Path $Out 'test-results'
    if (Test-Path $results) { Remove-Item -Recurse -Force $results }
    $language = $env:DOTNET_CLI_UI_LANGUAGE
    $env:DOTNET_CLI_UI_LANGUAGE = 'en' # the hang message is matched below
    $common = @('test', $Target, '-c', 'Debug', '--no-build', '-nologo', '--blame-hang-timeout', $TestHangLimit, '--blame-hang-dump-type', 'none', '--results-directory')
    $script:cpuTests = Start-ThreadJob { dotnet @using:common (Join-Path $using:results 'cpu') --filter 'Category!=Gpu' -e 'ZENGINE_GPU_BACKEND=missing-Gpu-trait' 2>&1; "exit code $LASTEXITCODE" }
    $gpuLog = @()
    $gpuCode = 0
    if ($Gpu) {
        Start-GpuStep 'tests'
        $gpuLog = @(dotnet @common (Join-Path $results 'gpu') --filter 'Category=Gpu' 2>&1)
        $gpuCode = $LASTEXITCODE
    }
    else { Start-Step 'tests' }
    $cpuLog = @(Receive-Job $cpuTests -Wait)
    $env:DOTNET_CLI_UI_LANGUAGE = $language
    if ($gpuCode -eq 0 -and $cpuLog[-1] -eq 'exit code 0') { return }
    if (Test-NoAdapter $gpuLog) { Stop-Check 3 'no GPU adapter available for Gpu tests' }
    New-Item -ItemType Directory -Force $Out | Out-Null
    $log = $cpuLog + $gpuLog
    $log | Set-Content (Join-Path $Out 'tests.log')
    $unfinished = Get-UnfinishedTests $results
    $hung = $log | Select-String -SimpleMatch 'The specified inactivity time of'
    if ($hung -and -not ($log | Select-String -SimpleMatch '[FAIL]')) { Stop-Check 3 "tests hung: nothing started or finished for $TestHangLimit (full log: $(Join-Path $Out 'tests.log'))" $unfinished }
    Stop-Check 1 "tests failed (full log: $(Join-Path $Out 'tests.log'))" (@($unfinished) + @($log | Select-String -Pattern '\[FAIL\]|失败|Failed|Assert|Error Message|错误消息|中止|abort|crash|exited|testhost' | ForEach-Object Line))
}

try {
    Set-Location $root
    $Out = [IO.Path]::GetFullPath((Join-Path $root $Out))
    # the result of an earlier run says nothing once this one replaces its files
    Remove-Item -LiteralPath (Join-Path $Out 'summary.json') -Force -ErrorAction SilentlyContinue
    $checked = Get-Checked
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { Stop-Check 3 'dotnet not found on PATH' }
    $pointers = @(Get-LfsPointerFiles $root)
    if ($pointers.Count -gt 0) { Stop-Check 3 "$($pointers.Count) file(s) are Git LFS pointers, not the real files: run 'git lfs pull' in this checkout" ($pointers | Select-Object -First 10) }
    $exe = Join-Path $root 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe'
    $builtMarker = Join-Path $root 'out/check-built.txt' # written after a build of everything; its time says which sources are in it

    $scope = $null
    $build = $true
    if ($Fast) {
        Start-Step 'scope'
        $base = $Ref ? $Ref : (git -c "safe.directory=$($root -replace '\\', '/')" merge-base HEAD master)
        $paths = $base ? (Get-ChangedPaths $root $base) : $null
        if ($null -eq $paths) { Stop-Check 3 'git could not list the changed files; give the commit to compare with: -Ref <commit>' }
        $scope = Get-CheckScope $root $paths
        # the tools of the text checks must contain today's code, also when none of it differs from the reference commit
        $build = $scope.Code -or -not (Test-Path $exe) -or -not (Test-Path $builtMarker) -or (Test-NewerSource $root (Get-Item $builtMarker).LastWriteTime)
    }

    # 1. build
    if ($build) {
        Start-Step 'build'
        $buildStart = Get-Date
        $log = dotnet build ZEngine.slnx -c Debug -warnaserror -nologo 2>&1
        if ($LASTEXITCODE -ne 0) {
            Stop-Check 1 'build failed' ($log | Select-String -Pattern ': (error|warning) ' | ForEach-Object Line | Sort-Object -Unique)
        }
        New-Item -ItemType File -Force $builtMarker | ForEach-Object { $_.LastWriteTime = $buildStart }
    }

    # 1b. code index (docs/generated/代码索引.md) must match the code
    Start-Step 'index'
    $log = & (Join-Path $root 'tools/ZIndex/bin/Debug/net10.0/ZIndex.exe') --check 2>&1
    if ($LASTEXITCODE -ne 0) { Stop-Check 1 'code index is stale; run tools/gen-index.ps1' $log }

    # 1c. capability list (docs/generated/能力清单.md) must match the code
    Start-Step 'capabilities'
    $log = & (Join-Path $root 'tools/ZCapabilities/bin/Debug/net10.0/ZCapabilities.exe') --check 2>&1
    if ($LASTEXITCODE -ne 0) { Stop-Check 1 'capability list is stale; run tools/gen-capabilities.ps1' $log }

    # 1d. checked-in assets against docs/素材规范.md; the findings of tools/asset-baseline.txt are known and do not count
    Start-Step 'assets'
    $log = & $exe assets check --baseline (Join-Path $root 'tools/asset-baseline.txt') 2>&1
    if ($LASTEXITCODE -ne 0) { Stop-Check 1 'an asset breaks docs/素材规范.md, or tools/asset-baseline.txt lists a fixed finding (ZTestbed assets for usage)' $log }

    # 2. static id check (D17, docs/并行开发设计.md 4.4): ids gone since the base (merge-base with main/master, or -IdBase)
    #    must be in a rename record or reserved; every reference resolves. A failure here does not stop the later steps.
    Start-Step 'ids'
    $idArgs = @('ids', 'check')
    if ($IdBase) { $idArgs += @('--base', $IdBase) }
    $idLog = & $exe @idArgs 2>&1
    $idCode = $LASTEXITCODE
    if ($idCode -eq 3) {
        if ($idLog | Select-String -SimpleMatch 'dubious ownership') { $idLog = @($idLog) + (Get-SafeDirectoryHint) }
        Stop-Check 3 'id check could not run (git)' $idLog
    }
    if ($idCode -ne 0) { Write-Host 'check: id check failed (use ZTestbed ids rename / ids delete; ZTestbed ids for usage)'; $idLog | ForEach-Object { Write-Host "  $_" } }

    # 2b. fast only: scene texts and changed .params are read here, because the tests that read them may not run
    if ($Fast) {
        Start-Step 'texts'
        $params = @($paths | Where-Object { $_.EndsWith('.params') -and (Test-Path -LiteralPath $_) })
        # a game is a folder with its project; one that only has design/ so far (games/Slice) is none yet
        $textRuns = @(Get-ChildItem games -Directory | Where-Object { $_.Name -notlike '*.*' -and (Test-Path (Join-Path $_.FullName "$($_.Name).csproj")) } | ForEach-Object { , @('--game', $_.Name.ToLowerInvariant()) })
        if ($params) { $textRuns += , $params }
        $textLog = foreach ($textArgs in $textRuns) {
            $log = & $exe scenes check @textArgs 2>&1
            if ($LASTEXITCODE -ne 0) { $log }
        }
        if ($textLog) { Stop-Check 1 'a scene or .params text is wrong' ($textLog | Sort-Object -Unique) }
    }

    # 3. tests
    if (-not $Fast) { Invoke-Tests (Join-Path $root 'ZEngine.slnx') $true }
    elseif ($scope.Tests) { Invoke-Tests (Join-Path $root ($scope.Tests.Count -eq 1 ? $scope.Tests[0] : 'ZEngine.slnx')) $scope.Gpu }

    # 4. headless renders
    if (-not $Fast -or $scope.Gpu) {
        $shaft = Join-Path $root 'testbed/assets/a2_shaft.scene'
        $shaftParams = Join-Path $root 'testbed/assets/a2_shaft.params'
        if (-not (Test-Path (Join-Path $root 'testbed/assets/a2_shaft.glb'))) { Stop-Check 3 'no glTF test asset; run tools/export-greybox.ps1' }
        $renders = @(
            @{ Name = 'triangle'; Args = @('--scene', 'triangle') }
            @{ Name = 'shaft'; Args = @('--scene', $shaft, '--params', $shaftParams) }
            @{ Name = 'creatures'; Args = @('--scene', 'creatures', '--frames', '120', '--save-every', '60', '--size', '640x360') }
        )
        Start-GpuStep 'renders'
        foreach ($render in $renders) {
            $dir = Join-Path $Out $render.Name
            if (Test-Path $dir) { Remove-Item -Recurse -Force $dir }
            $log = & $exe @(@('--headless', '--out', $dir) + $render.Args) 2>&1
            $code = $LASTEXITCODE
            if (Test-NoAdapter $log) { Stop-Check 3 'no GPU adapter available' $log }
            $png = Join-Path $dir 'frame.png'
            if ($code -ne 0) { Stop-Check 1 "ZTestbed $($render.Name) exited with $code" $log }
            if (-not (Test-Path $png) -or (Get-Item $png).Length -eq 0) { Stop-Check 1 "ZTestbed $($render.Name) wrote no PNG ($png)" $log }
        }
    }

    # 5. replays: committed ones carry no end hash; the smoke replay runs twice to the same hash
    Start-Step 'replays'
    $hashed = Get-ChildItem -Recurse -File -Filter *.replay -Path (Join-Path $root 'testbed'), (Join-Path $root 'tests'), (Join-Path $root 'games') |
        Where-Object { $_.FullName -notmatch '[\\/](bin|obj|out)[\\/]' } |
        Where-Object { Select-String -Path $_.FullName -Pattern '^replay\.end_hash' -Quiet } |
        ForEach-Object { [IO.Path]::GetRelativePath($root, $_.FullName) }
    if ($hashed) { Stop-Check 1 'committed replays must not contain replay.end_hash (it pins one build)' $hashed }
    $smoke = Join-Path $root 'testbed/assets/replays/smoke.replay'
    $hashes = foreach ($run in 1..2) {
        $log = & $exe --replay $smoke 2>&1
        $code = $LASTEXITCODE
        $match = $log | Select-String -Pattern 'hash (0x[0-9A-F]{16})' -CaseSensitive | Select-Object -First 1
        if ($code -ne 0 -or -not $match) { Stop-Check 1 "ZTestbed replay exited with $code" $log }
        $match.Matches[0].Groups[1].Value
    }
    if ($hashes[0] -ne $hashes[1]) { Stop-Check 1 'replay is not deterministic' "first run $($hashes[0]), second run $($hashes[1])" }

    if ($Fast) {
        if ($idCode -ne 0) { Stop-Check 1 'failed (id check, see above)' }
        $ran = $scope.Tests.Count -gt 1 ? 'all test projects' : [IO.Path]::GetFileNameWithoutExtension($scope.Tests)
        $missing = @(if (-not $scope.Tests) { 'tests' } elseif ($scope.Tests.Count -eq 1) { 'other tests' }) + @(if (-not $scope.Gpu) { 'GPU tests', 'renders' }) + 'pictures'
        Write-Host "check: fast pass ($(Get-StepTimes)); $($paths.Count) changed file(s)$(if ($ran) { ", ran $ran" }); NOT RUN: $($missing -join ', ')"
        if ($scope.Unknown) { Write-Host "  everything ran because check-scope.ps1 has no rule for: $(($scope.Unknown | Select-Object -First 5) -join ', ')" }
        Write-Summary 0 'fast pass'
        exit 0
    }

    # 6. pictures against the reference commit (-Ref, default the fork point) and review items; exit 2 = a human must look
    Start-GpuStep 'pictures'
    $log = & (Join-Path $root 'tools/ZCompare/bin/Debug/net10.0/ZCompare.exe') @(@('--out', (Join-Path $Out 'compare')) + @(if ($Ref) { '--ref', $Ref }) + @(if ($Approved) { '--approved', $Approved })) 2>&1
    $compareCode = $LASTEXITCODE
    if ($compareCode -notin 0, 2) { Stop-Check ($compareCode -eq 1 ? 1 : 3) 'picture comparison failed or could not run' $log }

    if ($idCode -ne 0) { Stop-Check 1 'failed (id check, see above)' $(if ($compareCode -eq 2) { $log }) }
    if ($compareCode -eq 2) { Stop-Check 2 'needs human review' $log }

    # Not a failure: zaudio.dll is built separately and not committed; the tests that mix real samples then skip themselves.
    $note = (Test-Path (Join-Path $root 'src/ZEngine.Audio/native/win-x64/zaudio.dll')) ? '' : '; zaudio.dll missing, miniaudio tests skipped (pwsh tools/build-audio.ps1)'
    # Not a failure either, but a push without the hook would upload pointers and leave the files behind.
    if (Test-LfsPushHookMissing $root) { $note += "; Git LFS push hook missing: run 'git lfs install --local' once before pushing" }
    Write-Host "check: pass ($(Get-StepTimes))$note"
    Write-Summary 0 'pass'
    exit 0
}
catch {
    Write-Host "check: error: $_"
    Write-Summary 3 "error: $_"
    exit 3
}
finally {
    if ($cpuTests) { Remove-Job $cpuTests -Force }
    Exit-GpuLock
}
