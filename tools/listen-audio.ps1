#requires -Version 7
<#
.SYNOPSIS
  One command to hear the engine's audio: builds what is missing, then plays a narrated tour (distance, circling, Doppler,
  reverb, echo, footsteps), about a minute and a half. Use headphones or stereo speakers.
.PARAMETER Wav
  Writes the same tour to out/audio/demo.wav instead of playing it.
#>
param([switch]$Wav)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new()
$root = Split-Path -Parent $PSScriptRoot
# Always: it takes seconds and the DLL then always matches the sources.
& (Join-Path $PSScriptRoot 'build-audio.ps1')
if (-not (Test-Path (Join-Path $root 'src/ZEngine.WebGPU/native/win-x64/wgpu_native.dll'))) {
    & (Join-Path $PSScriptRoot 'gen-webgpu.ps1') -SkipGenerate
}
$log = dotnet build (Join-Path $root 'testbed/ZTestbed') -c Debug -nologo 2>&1
if ($LASTEXITCODE -ne 0) {
    $log | Select-String -Pattern ': error ' | ForEach-Object Line | Sort-Object -Unique | Write-Host
    throw 'build failed'
}
$exe = Join-Path $root 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe'
$arguments = @('audio-demo')
if ($Wav) { $arguments += @('--wav', (Join-Path $root 'out/audio/demo.wav')) }
& $exe @arguments
exit $LASTEXITCODE
