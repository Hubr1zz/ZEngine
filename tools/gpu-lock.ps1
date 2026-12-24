#requires -Version 7
<#
.SYNOPSIS
  The machine-wide GPU lock: GPU tests, headless renders and test windows of all work trees run one at a time
  (creating devices in parallel can deadlock the GPU driver, docs/离线测试与检查入口.md section 4). Dot-source this file.
.DESCRIPTION
  The lock is the named mutex 'ZEngineGpuCheck' (one per logon session). Windows frees it when its holder dies, the next
  one then continues with a note. The holder describes itself in <temp>/zengine-gpu-lock.txt, only for the waiting message.
  Child processes of the holder see ZENGINE_GPU_LOCK and do not take the lock again. Do not hold the mutex by hand around
  tools/check.ps1 or tools/verify-*.ps1: they take it themselves and would wait for you.
.EXAMPLE
  . (Join-Path $PSScriptRoot 'gpu-lock.ps1')
  Enter-GpuLock 'check: renders'; try { ... } finally { Exit-GpuLock }
.EXAMPLE
  # first lines of a script that needs the GPU from start to end (the script must end with 'exit')
  . (Join-Path $PSScriptRoot 'gpu-lock.ps1')
  if (-not (Test-GpuLock)) { Invoke-WithGpuLock $PSCommandPath $PSBoundParameters }
#>
$gpuLockName = 'ZEngineGpuCheck'
$gpuLockFile = Join-Path ([IO.Path]::GetTempPath()) 'zengine-gpu-lock.txt'
$gpuLock = $null

# True inside the holder and its child processes.
function Test-GpuLock {
    return [bool]($env:ZENGINE_GPU_LOCK -and (Get-Process -Id $env:ZENGINE_GPU_LOCK -ErrorAction SilentlyContinue))
}

function Get-GpuLockHolder {
    $pidText, $label, $tree, $since, $null = @(Get-Content $gpuLockFile -ErrorAction SilentlyContinue) + '', '', '', ''
    if ($pidText -as [int] -and (Get-Process -Id $pidText -ErrorAction SilentlyContinue)) { return "$label in $tree (pid $pidText, since $since)" }
    return "a process that took the mutex $gpuLockName by hand (if that is you, release it: the script takes it itself)"
}

# Waits for the lock; prints one line when it has to. Throws after $LimitMinutes.
function Enter-GpuLock([string]$Label, [int]$LimitMinutes = 60) {
    if (Test-GpuLock) { return }
    $mutex = [Threading.Mutex]::new($false, $gpuLockName)
    try {
        $owned = $mutex.WaitOne(0)
        if (-not $owned) {
            Write-Host "gpu-lock: $Label waits for $(Get-GpuLockHolder)"
            # one long wait, not a retry loop: every retry would queue again behind all others
            if (-not $mutex.WaitOne([TimeSpan]::FromMinutes($LimitMinutes))) { throw "no GPU lock after $LimitMinutes minutes; held by $(Get-GpuLockHolder)" }
        }
    }
    catch [Threading.AbandonedMutexException] { Write-Host "gpu-lock: the last holder ended without releasing the lock; $Label continues" }
    $script:gpuLock = $mutex
    $env:ZENGINE_GPU_LOCK = $PID
    Set-Content $gpuLockFile $PID, $Label, (Split-Path -Parent $PSScriptRoot), (Get-Date -Format 'HH:mm:ss') -ErrorAction SilentlyContinue
}

function Exit-GpuLock {
    if (-not $script:gpuLock) { return }
    Remove-Item $gpuLockFile -ErrorAction SilentlyContinue
    Remove-Item Env:ZENGINE_GPU_LOCK
    $script:gpuLock.ReleaseMutex()
    $script:gpuLock.Dispose()
    $script:gpuLock = $null
}

# Runs the calling script again inside the lock and exits with its code.
function Invoke-WithGpuLock([string]$Script, [Collections.IDictionary]$Arguments) {
    $code = 1
    Enter-GpuLock ([IO.Path]::GetFileNameWithoutExtension($Script))
    try {
        & $Script @Arguments
        $code = $LASTEXITCODE
    }
    finally { Exit-GpuLock }
    exit $code
}
