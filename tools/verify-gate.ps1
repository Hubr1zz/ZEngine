#requires -Version 7
<#
.SYNOPSIS
  Rehearses tools/check.ps1 results and tools/gate.ps1 in a throwaway clone; the real master is never touched.
.DESCRIPTION
  Clones the current HEAD into -Out (default: a folder in the system temp directory), makes that commit the clone's
  master, marks one value @tuned there, then runs every scenario and compares the exit code with the expected one.
  Results: <Out>/drill.md (table), <Out>/results/<scenario>/ (result.json, review.html, pictures, output).
  Takes about 20 minutes (every scenario is a full check). Exit code: 0 all as expected, 1 otherwise.
.EXAMPLE
  pwsh -NoProfile -File tools/verify-gate.ps1
#>
param([string]$Out = (Join-Path ([IO.Path]::GetTempPath()) 'zengine-gate-drill'))
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$Out = [IO.Path]::GetFullPath($Out)
if ($Out.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -and -not $Out.StartsWith((Join-Path $root 'out'), [StringComparison]::OrdinalIgnoreCase)) { throw 'put the drill outside the work tree or under its out/ folder' }
$marker = Join-Path $Out 'gate-drill.marker'
if ((Test-Path $Out) -and (Get-ChildItem $Out -Force | Select-Object -First 1)) {
    if (-not (Test-Path $marker)) { throw "$Out is not empty and not an earlier drill; pick another -Out" }
    Remove-Item -Recurse -Force $Out
}
New-Item -ItemType Directory -Force $Out | Out-Null
Set-Content $marker 'throwaway clone made by tools/verify-gate.ps1'
$repo = Join-Path $Out 'repo'   # the clone's main work tree: holds the drill's master
$work = Join-Path $Out 'wt'     # second work tree: the branches the gate merges
$rows = [Collections.Generic.List[object]]::new()
# tools that call git themselves (ZTestbed ids) need both drill work trees allowed when -Out is on a drive without ownership records
$env:GIT_CONFIG_COUNT = '2'
$env:GIT_CONFIG_KEY_0 = 'safe.directory'
$env:GIT_CONFIG_VALUE_0 = $repo -replace '\\', '/'
$env:GIT_CONFIG_KEY_1 = 'safe.directory'
$env:GIT_CONFIG_VALUE_1 = $work -replace '\\', '/'

function Invoke-Git([string]$Dir) {
    git -C $Dir -c "safe.directory=$($Dir -replace '\\', '/')" @args
    if ($LASTEXITCODE -ne 0) { throw "git $args failed in $Dir" }
}

function Edit-File([string]$Path, [string]$Old, [string]$New) {
    $text = Get-Content $Path -Raw
    if (-not $text.Contains($Old)) { throw "$Path does not contain '$Old'" }
    Set-Content $Path $text.Replace($Old, $New) -NoNewline
}

function Save-Commit([string]$Dir, [string]$Message) {
    Invoke-Git $Dir add -A
    Invoke-Git $Dir commit -q --allow-empty -m $Message
}

function Add-Row([string]$Name, [string]$What, [int]$Expected, [int]$Actual, $Log, [string]$Note = '') {
    $dir = Join-Path $Out "results/$Name"
    New-Item -ItemType Directory -Force $dir | Out-Null
    $Log | Set-Content (Join-Path $dir 'output.txt')
    $rows.Add([pscustomobject]@{ Name = $Name; What = $What; Expected = $Expected; Actual = $Actual; Note = $Note; Lines = @($Log | ForEach-Object { "$_" } | Where-Object { $_ -match '^\s*(check:|gate:|compare:|[a-z-]+: )' } | Select-Object -First 8) })
    Write-Host ("{0,-16} expected {1} got {2} {3}" -f $Name, $Expected, $Actual, $(if ($Expected -eq $Actual) { 'ok' } else { 'MISMATCH' }))
}

# check.ps1 on a branch cut from the drill's master, compared with its fork point
function Test-Check([string]$Name, [string]$What, [int]$Expected, [scriptblock]$Change) {
    Invoke-Git $repo checkout -q -B "drill/$Name" master
    & $Change
    Save-Commit $repo "drill: $Name"
    $log = pwsh -NoProfile -File (Join-Path $repo 'tools/check.ps1') 2>&1
    $code = $LASTEXITCODE
    Add-Row $Name $What $Expected $code $log
    $compare = Join-Path $repo 'out/check/compare'
    if (Test-Path $compare) { Copy-Item -Recurse -Force (Join-Path $compare '*') (Join-Path $Out "results/$Name") }
}

# gate.ps1 in the second work tree; the note records whether master ended where the branch is
function Test-Gate([string]$Name, [string]$What, [int]$Expected, [string[]]$GateArgs = @()) {
    $before = Invoke-Git $repo rev-parse refs/heads/master
    $log = pwsh -NoProfile -File (Join-Path $work 'tools/gate.ps1') @GateArgs 2>&1
    $code = $LASTEXITCODE
    $after = Invoke-Git $repo rev-parse refs/heads/master
    $head = Invoke-Git $work rev-parse HEAD
    $note = if ($after -eq $before) { 'master unchanged' } elseif ($after -eq $head) { "master fast-forwarded to $($head.Substring(0, 8))" } else { 'master moved elsewhere' }
    if (Test-Path (Join-Path $repo '.git/zengine-gate.lock')) { $note += ', LOCK LEFT BEHIND' }
    Add-Row $Name $What $Expected $code $log $note
    $compare = Join-Path $work 'out/gate/compare'
    if (Test-Path $compare) { Copy-Item -Recurse -Force (Join-Path $compare '*') (Join-Path $Out "results/$Name") }
}

function New-GateBranch([string]$Name) {
    Invoke-Git $work checkout -q -B "drill/$Name" master
}

# ---- setup -------------------------------------------------------------------------------------------------------
$source = $root -replace '\\', '/'
$gitDir = git -C $root -c "safe.directory=$source" rev-parse --absolute-git-dir
$commonDir = git -C $root -c "safe.directory=$source" rev-parse --path-format=absolute --git-common-dir
git -c "safe.directory=$source" -c "safe.directory=$gitDir" -c "safe.directory=$commonDir" clone -q --no-hardlinks $root $repo
if ($LASTEXITCODE -ne 0) { throw 'git clone failed' }
Invoke-Git $repo remote remove origin   # nothing in the drill can reach the real repository
Invoke-Git $repo config user.name 'gate drill'
Invoke-Git $repo config user.email 'gate-drill@example.invalid'
Invoke-Git $repo checkout -q -B master
$native = Join-Path $root 'src/ZEngine.WebGPU/native'
if (-not (Test-Path $native)) { throw 'src/ZEngine.WebGPU/native missing; run tools/gen-webgpu.ps1 -SkipGenerate' }
Copy-Item -Recurse $native (Join-Path $repo 'src/ZEngine.WebGPU/native')
$shaft = 'testbed/assets/a2_shaft.params'
Edit-File (Join-Path $repo $shaft) "light.exposure = 0.01" "light.exposure = 0.01 @tuned"
Save-Commit $repo 'drill: mark light.exposure @tuned on the trunk'

# ---- the four check results --------------------------------------------------------------------------------------
Test-Check 'none' 'no change' 0 { }
Test-Check 'fog' 'fog.inscatter_scale 14 -> 9 in a2_shaft.params' 2 { Edit-File (Join-Path $repo $shaft) 'fog.inscatter_scale = 14' 'fog.inscatter_scale = 9' }
Test-Check 'new-scene' 'scene fogplane added to the manifest' 2 {
    Add-Content (Join-Path $repo 'testbed/visual-tests.params') "`nscene.fogplane.scene = fogplane`nscene.fogplane.params = testbed/assets/testbed.params`nscene.fogplane.camera = default`nscene.fogplane.size = 640x360`nscene.fogplane.frames = 1`nscene.fogplane.seed = 1`nscene.fogplane.content = none"
}
Test-Check 'tuned' 'light.exposure 0.01 @tuned -> 0.012 @tuned' 2 { Edit-File (Join-Path $repo $shaft) 'light.exposure = 0.01 @tuned' 'light.exposure = 0.012 @tuned' }
Test-Check 'weaken' 'tolerance raised, scene creatures removed, triangle frames 1 -> 2' 2 {
    $manifest = Join-Path $repo 'testbed/visual-tests.params'
    Edit-File $manifest 'tolerance.pixels = 0.0005' 'tolerance.pixels = 0.2'
    Edit-File $manifest 'scene.triangle.frames = 1' 'scene.triangle.frames = 2'
    Set-Content $manifest (Get-Content $manifest | Where-Object { $_ -notmatch '^scene\.creatures\.' })
}
Test-Check 'broken' 'manifest scene points at a missing params file' 1 { Edit-File (Join-Path $repo 'testbed/visual-tests.params') 'scene.triangle.params = testbed/assets/testbed.params' 'scene.triangle.params = testbed/assets/missing.params' }
Invoke-Git $repo checkout -q master

# ---- the gate ------------------------------------------------------------------------------------------------------
Invoke-Git $repo worktree add -q -b drill/gate-ok $work master
Copy-Item -Recurse $native (Join-Path $work 'src/ZEngine.WebGPU/native')

# three steps: the branch and master both moved, so the rebase is real
Add-Content (Join-Path $work 'tools/gate.ps1') "`n# drill: harmless branch change"
Save-Commit $work 'drill: branch change'
Add-Content (Join-Path $repo 'tools/verify-gate.ps1') "`n# drill: trunk moved meanwhile"
Save-Commit $repo 'drill: trunk change'
Test-Gate 'gate-ok' 'rebase, check passes, fast-forward (master checked out in the main work tree)' 0
if (-not (Select-String -Path (Join-Path $repo 'tools/gate.ps1') -Pattern 'harmless branch change' -Quiet)) { $rows[-1].Note += ', MAIN WORK TREE FILES NOT UPDATED' }

New-GateBranch 'gate-fail'
Edit-File (Join-Path $work 'tests/ZEngine.Tests/ZCompareTests.cs') 'Assert.Equal((0, 1, 1, 2), (Program.Outcome' 'Assert.Equal((0, 1, 1, 3), (Program.Outcome'
Save-Commit $work 'drill: failing test'
Test-Gate 'gate-fail' 'check fails (a failing unit test)' 1

New-GateBranch 'gate-conflict'
Edit-File (Join-Path $work $shaft) 'fog.max = 0.85' 'fog.max = 0.8'
Save-Commit $work 'drill: branch edits fog.max'
Edit-File (Join-Path $repo $shaft) 'fog.max = 0.85' 'fog.max = 0.9'
Save-Commit $repo 'drill: trunk edits fog.max'
Test-Gate 'gate-conflict' 'rebase conflict (undone, no check)' 1

New-GateBranch 'gate-review'
Edit-File (Join-Path $work $shaft) 'fog.inscatter_scale = 14' 'fog.inscatter_scale = 9'
Save-Commit $work 'drill: fog change'
Test-Gate 'gate-review' 'picture differs: the gate waits for a human' 2
$fingerprint = (Get-Content (Join-Path $work 'out/gate/compare/result.json') -Raw | ConvertFrom-Json).fingerprint
Test-Gate 'gate-wrong-ok' 'approval with a wrong fingerprint' 2 @('-Approve', '0000000000000000')
Add-Content (Join-Path $repo 'tools/verify-gate.ps1') "`n# drill: trunk moved after the review"
Save-Commit $repo 'drill: trunk change after the review'
Edit-File (Join-Path $work $shaft) 'fog.inscatter_scale = 9' 'fog.inscatter_scale = 6'
Save-Commit $work 'drill: fog changes a lot after the review'
Test-Gate 'gate-drifted' "the picture left the tolerance since the review; -Approve $fingerprint does not hold" 2 @('-Approve', $fingerprint)
Edit-File (Join-Path $work $shaft) 'fog.inscatter_scale = 6' 'fog.inscatter_scale = 9.001'
Save-Commit $work 'drill: fog as reviewed, but for a trace'
Test-Gate 'gate-approved' "trunk moved and the picture changed within its tolerance; -Approve $fingerprint still holds" 0 @('-Approve', $fingerprint)
$now = (Get-Content (Join-Path $work 'out/gate/compare/result.json') -Raw | ConvertFrom-Json).fingerprint
$rows[-1].Note += $now -eq $fingerprint ? ', PICTURE DID NOT CHANGE' : ", picture changed ($now)"

# D17: the trunk renames an id after the branch wrote the old name into a new file; the gate runs ids apply after the rebase
New-GateBranch 'gate-ids'
$replay = 'testbed/assets/replays/drill.replay'
Copy-Item (Join-Path $work 'testbed/assets/replays/smoke.replay') (Join-Path $work $replay)
Save-Commit $work 'drill: new replay that uses player.jump'
$log = dotnet build (Join-Path $repo 'testbed/ZTestbed/ZTestbed.csproj') -c Debug -nologo 2>&1
if ($LASTEXITCODE -ne 0) { throw 'the drill trunk does not build' }
Push-Location $repo
$log = & (Join-Path $repo 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe') ids rename player.jump player.leap 2>&1
Pop-Location
if ($LASTEXITCODE -ne 0) { throw "ids rename failed: $log" }
Save-Commit $repo 'drill: trunk renames player.jump to player.leap'
Test-Gate 'gate-ids' 'trunk renamed player.jump; the branch added a replay with the old name' 0
$merged = Get-Content (Join-Path $repo $replay) -Raw -ErrorAction SilentlyContinue
if (-not $merged -or $merged.Contains('player.jump') -or -not $merged.Contains('player.leap')) { $rows[-1].Note += ', IDS NOT APPLIED' } else { $rows[-1].Note += ', ids apply rewrote the new replay and committed it' }

New-GateBranch 'gate-locked'
$lock = Join-Path $repo '.git/zengine-gate.lock'
Set-Content $lock "$PID`ndrill/other`n$(Get-Date -Format o)"
Test-Gate 'gate-locked' 'another gate run holds the lock' 3
$rows[-1].Note = $rows[-1].Note.Replace(', LOCK LEFT BEHIND', ", the other run's lock is kept")
Remove-Item $lock

Set-Content (Join-Path $work 'untracked.txt') 'x'
Test-Gate 'gate-dirty' 'uncommitted file in the work tree' 3
Remove-Item (Join-Path $work 'untracked.txt')

# stale lock of a dead process, and the trunk checked out nowhere (update-ref path)
Add-Content (Join-Path $work 'tools/gate.ps1') "`n# drill: second harmless change"
Save-Commit $work 'drill: second branch change'
Set-Content $lock "999999`ndrill/dead`n$(Get-Date -Format o)"
Invoke-Git $repo checkout -q --detach
Test-Gate 'gate-stale-lock' 'stale lock taken over; master not checked out anywhere' 0
Invoke-Git $repo checkout -q master

# ---- report --------------------------------------------------------------------------------------------------------
$report = @('| scenario | what | expected exit | actual exit | note |', '|---|---|---|---|---|')
foreach ($row in $rows) { $report += "| $($row.Name) | $($row.What) | $($row.Expected) | $($row.Actual) | $($row.Note) |" }
$report += ''
foreach ($row in $rows) { $report += "### $($row.Name)", '```'; $report += $row.Lines; $report += '```', '' }
$report | Set-Content (Join-Path $Out 'drill.md')
$wrong = @($rows | Where-Object { $_.Expected -ne $_.Actual -or $_.Note -cmatch '[A-Z]{4}' })
Write-Host "drill: $($rows.Count - $wrong.Count)/$($rows.Count) as expected -> $(Join-Path $Out 'drill.md')"
exit ($wrong.Count -gt 0 ? 1 : 0)
