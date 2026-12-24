#requires -Version 7
<#
.SYNOPSIS
  One command for hot reload layer 2: starts the ZTestbed window under `dotnet watch` (Debug), e.g.
    pwsh tools/watch.ps1 --play --scene lizard
  Arguments are passed to ZTestbed unchanged (see ZTestbed's usage).

.DESCRIPTION
  - Code edits (method bodies, new members, new types) apply while the window runs; WGSL, textures and .params
    reload by themselves (layer 1, also without this script).
  - dotnet watch output is shown here and copied to out/hotreload/watch.log and watch.err.log (rude edits and
    compile errors go to stderr); the window reads both to report edits that
    cannot be applied (ENC#### rude edits, orange lightning) and compile errors (CS####, red).
  - 重启并回放 in the window writes out/hotreload/control ("restart" + the new arguments); this script then stops
    dotnet watch and starts it again with those arguments (rebuild, cold start, replay to the click moment).
    Closing the window writes "quit" and ends the script. Ctrl+C also ends it.
  - On a rude edit dotnet watch also asks "Do you want to restart your app?" in this console; answering is optional,
    the window's 重启并回放 button does the same and keeps the replay.
#>
# No param() block: ZTestbed arguments such as --out would otherwise be taken for PowerShell's -OutVariable.
$AppArgs = @($args)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$native = Join-Path $root 'src/ZEngine.WebGPU/native/win-x64/wgpu_native.dll'
if (-not (Test-Path $native)) {
    Write-Host "watch: missing $native (not in git); copy src/ZEngine.WebGPU/native from the main checkout first."
    exit 1
}

$dir = Join-Path $root 'out/hotreload'
New-Item -ItemType Directory -Force $dir | Out-Null
$control = Join-Path $dir 'control'
$watchLog = Join-Path $dir 'watch.log'
$watchErr = Join-Path $dir 'watch.err.log'
$env:ZENGINE_HOTRELOAD_CONTROL = $control
$env:ZENGINE_WATCH_LOG = "$watchLog$([IO.Path]::PathSeparator)$watchErr"
$env:DOTNET_WATCH_SUPPRESS_EMOJIS = '1'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

function Quote([string]$value) {
    if ($value -notmatch '[\s"]') { return $value }
    return '"' + ($value -replace '"', '\"') + '"'
}

function Show-New([string]$path, [ref]$position) {
    if (-not (Test-Path $path)) { return }
    try {
        $stream = [IO.FileStream]::new($path, 'Open', 'Read', 'ReadWrite, Delete')
        try {
            if ($stream.Length -le $position.Value) { return }
            $stream.Position = $position.Value
            $bytes = [byte[]]::new($stream.Length - $position.Value)
            $read = $stream.Read($bytes, 0, $bytes.Length)
            $position.Value += $read
            [Console]::Out.Write([Text.Encoding]::UTF8.GetString($bytes, 0, $read))
        }
        finally { $stream.Dispose() }
    }
    catch [IO.IOException] { }
}

$arguments = $AppArgs
while ($true) {
    Remove-Item $control -ErrorAction SilentlyContinue
    $list = @('watch', 'run', '--project', (Quote 'testbed/ZTestbed/ZTestbed.csproj'), '-c', 'Debug', '--') + ($arguments | ForEach-Object { Quote $_ })
    Write-Host "watch: dotnet $($list -join ' ')"
    $process = Start-Process -FilePath 'dotnet' -ArgumentList $list -NoNewWindow -PassThru -RedirectStandardOutput $watchLog -RedirectStandardError $watchErr
    $outPos = 0L
    $errPos = 0L
    $command = $null
    while (-not $process.HasExited) {
        Show-New $watchLog ([ref]$outPos)
        Show-New $watchErr ([ref]$errPos)
        if (Test-Path $control) {
            Start-Sleep -Milliseconds 100
            $command = @(Get-Content -LiteralPath $control -Encoding utf8)
            break
        }
        Start-Sleep -Milliseconds 250
    }
    Show-New $watchLog ([ref]$outPos)
    Show-New $watchErr ([ref]$errPos)
    if (-not $process.HasExited) {
        $process.Kill($true)
        $process.WaitForExit()
    }
    if ($null -eq $command -or $command.Count -eq 0 -or $command[0] -ne 'restart') {
        Write-Host 'watch: done'
        break
    }
    $arguments = @($command | Select-Object -Skip 1 | Where-Object { $_ -ne '' })
    Write-Host 'watch: 重启并回放 -> rebuilding and restarting'
}
