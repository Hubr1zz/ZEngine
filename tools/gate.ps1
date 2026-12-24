#requires -Version 7
<#
.SYNOPSIS
  Merge gate: rebase the current branch onto the trunk, ZTestbed ids apply, tools/check.ps1 against the trunk tip, fast-forward the trunk.
.DESCRIPTION
  Run it in the work tree of the branch to merge, with everything committed. Only one gate runs at a time (lock file
  in the repository's shared .git directory). It never pushes.
  A check that ends "needs human review" stops the gate with the review page and a fingerprint; after looking at the
  page, run the gate again with -Approve <fingerprint>. The approval holds as long as the branch's pictures stay within
  their scene's tolerance of the ones on that page and the listed text changes stay the same, also after the trunk moved.
.OUTPUTS
  Exit code: 0 merged, 1 refused (rebase conflict, check failed, trunk cannot fast-forward), 2 waiting for a human,
  3 the gate itself could not run (dirty work tree, lock held, the check could not run).
.EXAMPLE
  pwsh -NoProfile -File tools/gate.ps1
  pwsh -NoProfile -File tools/gate.ps1 -Approve 255abe1af81a1de3
#>
param([string]$Trunk = 'master', [string]$Out = 'out/gate', [string]$Approve = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$lock = $null
$locked = $false

function Stop-Gate([int]$Code, [string]$Message, $Log) {
    Write-Host "gate: $Message"
    if ($Log) { $Log | ForEach-Object { Write-Host "  $_" } }
    exit $Code
}

# safe.directory is passed per command for the one work tree in use; global configuration is never touched
function Invoke-Git([string]$Dir) {
    git -C $Dir -c "safe.directory=$($Dir -replace '\\', '/')" @args
}

function Lock-Gate([string]$Branch) {
    foreach ($attempt in 1..2) {
        try {
            $stream = [IO.File]::Open($lock, 'CreateNew', 'Write', 'None')
            $bytes = [Text.Encoding]::UTF8.GetBytes("$PID`n$Branch`n$(Get-Date -Format o)`n")
            $stream.Write($bytes, 0, $bytes.Length)
            $stream.Dispose()
            return
        }
        catch [IO.IOException] {
            $holder = @(Get-Content $lock -ErrorAction SilentlyContinue) + '', '', ''
            $holderPid = $holder[0] -as [int]
            if ($holderPid -and (Get-Process -Id $holderPid -ErrorAction SilentlyContinue)) {
                Stop-Gate 3 "another gate run holds the lock (pid $holderPid, branch $($holder[1]), since $($holder[2])); one branch at a time"
            }
            Write-Host "gate: removing the stale lock of pid $($holder[0]) (branch $($holder[1])), that process is gone"
            Remove-Item $lock -Force
        }
    }
    Stop-Gate 3 "cannot take the lock $lock"
}

try {
    Set-Location $root
    # the tools the gate starts (ZTestbed ids, check.ps1) call git themselves: allow this one work tree for this process tree only
    if (-not $env:GIT_CONFIG_COUNT) {
        $env:GIT_CONFIG_COUNT = '1'
        $env:GIT_CONFIG_KEY_0 = 'safe.directory'
        $env:GIT_CONFIG_VALUE_0 = $root -replace '\\', '/'
    }
    $branch = Invoke-Git $root symbolic-ref --quiet --short HEAD
    if ($LASTEXITCODE -ne 0) { Stop-Gate 3 'HEAD is detached; check out the branch to merge' }
    if ($branch -eq $Trunk) { Stop-Gate 3 "this work tree is on $Trunk; run the gate in the work tree of the branch to merge" }
    $dirty = Invoke-Git $root status --porcelain
    if ($dirty) { Stop-Gate 3 'the work tree has uncommitted or untracked files; commit or remove them first' $dirty }
    $trunkCommit = Invoke-Git $root rev-parse --verify --quiet "refs/heads/$Trunk"
    if ($LASTEXITCODE -ne 0) { Stop-Gate 3 "no local branch '$Trunk'" }

    $lock = Join-Path ([IO.Path]::GetFullPath((Invoke-Git $root rev-parse --git-common-dir), $root)) 'zengine-gate.lock'
    Lock-Gate $branch
    $locked = $true

    # 1. rebase onto the trunk (skipped when the branch already contains the trunk tip, e.g. after merging it by hand)
    Invoke-Git $root merge-base --is-ancestor $trunkCommit HEAD
    if ($LASTEXITCODE -ne 0) {
        $log = Invoke-Git $root rebase $trunkCommit 2>&1
        if ($LASTEXITCODE -ne 0) {
            Invoke-Git $root rebase --abort 2>&1 | Out-Null
            Stop-Gate 1 "rebasing $branch onto $Trunk hit a conflict and was undone; rebase or merge $Trunk by hand, then run the gate again" ($log | Select-Object -Last 8)
        }
    }

    # 1b. D17: ids renamed on the trunk since the branch was cut are rewritten in the branch's new text (ZTestbed ids apply)
    $log = dotnet build (Join-Path $root 'testbed/ZTestbed/ZTestbed.csproj') -c Debug -nologo 2>&1
    if ($LASTEXITCODE -ne 0) { Stop-Gate 1 "$branch does not build on top of $Trunk; it was not merged" ($log | Select-String -Pattern ': error ' | ForEach-Object Line | Sort-Object -Unique | Select-Object -First 20) }
    $log = & (Join-Path $root 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe') ids apply 2>&1
    if ($LASTEXITCODE -ne 0) { Stop-Gate ($LASTEXITCODE -eq 3 ? 3 : 1) "ZTestbed ids apply failed; $branch was not merged" $log }
    if (Invoke-Git $root status --porcelain) {
        Invoke-Git $root add -A
        Invoke-Git $root commit -q -m "ids apply after rebasing onto $Trunk"
        if ($LASTEXITCODE -ne 0) { Stop-Gate 3 'could not commit the ids apply result' }
        Write-Host "gate: ids apply rewrote renamed ids and committed the result on $branch"
        $log | ForEach-Object { Write-Host "  $_" }
    }
    $head = Invoke-Git $root rev-parse HEAD

    # 2. the full check on the rebased result; the trunk tip is the reference for pictures and for the id check
    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'check.ps1') -Out $Out -Ref $trunkCommit -Approved $Approve | Out-Host
    $code = $LASTEXITCODE
    $approved = ''
    if ($code -eq 1) { Stop-Gate 1 "the check failed; $branch was not merged" }
    if ($code -eq 2) {
        $resultPath = Join-Path $root $Out 'compare/result.json'
        if (-not (Test-Path $resultPath)) { Stop-Gate 3 "the check asks for review but wrote no $resultPath" }
        $result = Get-Content $resultPath -Raw | ConvertFrom-Json
        $again = "pwsh -NoProfile -File tools/gate.ps1 -Approve $($result.fingerprint)"
        if (-not $Approve) { Stop-Gate 2 "waiting for a human; $branch was not merged. Review $($result.review_page), then run: $again" }
        if (-not $result.approval_holds) { Stop-Gate 2 "-Approve $Approve does not cover what needs review now ($($result.approval_reason)); $branch was not merged. Review $($result.review_page), then run: $again" }
        $approved = $Approve
        Write-Host "gate: -Approve $Approve holds: $($result.approval_reason)"
    }
    elseif ($code -ne 0) { Stop-Gate 3 "the check itself could not run (exit $code); $branch was not merged" }

    # 3. fast-forward the trunk (never a merge commit, never a push)
    if ((Invoke-Git $root rev-parse --verify --quiet "refs/heads/$Trunk") -ne $trunkCommit) { Stop-Gate 3 "$Trunk moved during the check (not through the gate); run the gate again" }
    if ((Invoke-Git $root rev-parse HEAD) -ne $head -or (Invoke-Git $root status --porcelain)) { Stop-Gate 3 'the work tree changed during the check; run the gate again' }
    $trunkTree = $null
    $tree = $null
    foreach ($line in Invoke-Git $root worktree list --porcelain) {
        if ($line.StartsWith('worktree ')) { $tree = $line.Substring(9) }
        if ($line -eq "branch refs/heads/$Trunk") { $trunkTree = $tree }
    }
    if ($trunkTree) {
        # the trunk is checked out there: git updates its files and refuses when uncommitted changes are in the way
        $log = Invoke-Git $trunkTree merge --ff-only $head 2>&1
        if ($LASTEXITCODE -ne 0) { Stop-Gate 1 "cannot fast-forward $Trunk in $trunkTree; $branch was not merged" $log }
    }
    else {
        $log = Invoke-Git $root update-ref -m "gate: merge $branch" "refs/heads/$Trunk" $head $trunkCommit 2>&1
        if ($LASTEXITCODE -ne 0) { Stop-Gate 1 "cannot move $Trunk; $branch was not merged" $log }
    }
    Add-Content (Join-Path (Split-Path -Parent $lock) 'zengine-gate.log') "$(Get-Date -Format o)`t$branch`t$head`tapproved=$approved"
    Write-Host "gate: merged $branch into $Trunk at $($head.Substring(0, 8)) (not pushed)"
    exit 0
}
catch {
    Write-Host "gate: error: $_"
    exit 3
}
finally {
    if ($locked) { Remove-Item $lock -Force -ErrorAction SilentlyContinue }
}
