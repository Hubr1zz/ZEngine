#requires -Version 7
<#
.SYNOPSIS
  Publishes ZTestbed with Native AOT to artifacts/aot and runs both scenes headless and in a (hidden) window with the AOT binary.
.OUTPUTS
  out/aot/{triangle,gltf}-{headless,window}/ ; exit code 0 when every run succeeded and wrote its PNG.
#>
param(
    [string]$Out = 'out/aot',
    # Watch it: opens the windows, which are hidden otherwise (docs/离线测试与检查入口.md, 4.1).
    [switch]$Show
)
$ErrorActionPreference = 'Stop'
$visibility = $Show ? '--show' : '--hidden'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$Out = [IO.Path]::GetFullPath((Join-Path $root $Out))
$artifacts = Join-Path $root 'artifacts/aot'

# ILC locates link.exe through vcvarsall.bat, whose VS 18 helper scripts call vswhere.exe by name.
$vsInstaller = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
if ((Test-Path (Join-Path $vsInstaller 'vswhere.exe')) -and ($env:PATH -notlike "*$vsInstaller*")) { $env:PATH = "$vsInstaller;$env:PATH" }

$timer = [Diagnostics.Stopwatch]::StartNew()
# PublishAot comes from ZTestbed.csproj; a global -p:PublishAot=true would also reach the netstandard2.0 analyzer project (NETSDK1207).
$publishLog = dotnet publish testbed/ZTestbed -c Release -r win-x64 -o $artifacts 2>&1
$publishSeconds = $timer.Elapsed.TotalSeconds
if ($LASTEXITCODE -ne 0) {
    $publishLog | Select-String -Pattern 'error|warn' | ForEach-Object { Write-Host $_ }
    Write-Host "publish-aot: publish failed ($LASTEXITCODE)"
    exit 1
}
# ILC warnings are not errors (see ZTestbed.csproj); only the known SharpGLTF.Core ones are allowed.
$ilcWarnings = $publishLog | Select-String -Pattern 'warning IL\d{4}' | ForEach-Object Line | Sort-Object -Unique
$unexpected = $ilcWarnings | Where-Object { $_ -notmatch 'SharpGLTF' }
if ($unexpected) {
    $unexpected | ForEach-Object { Write-Host $_ }
    Write-Host "publish-aot: unexpected ILC warnings ($(@($unexpected).Count))"
    exit 1
}
Write-Host "publish-aot: ILC warnings: $(@($ilcWarnings).Count), all from SharpGLTF.Core (allowed)"
$exe = Join-Path $artifacts 'ZTestbed.exe'
$exeMb = (Get-Item $exe).Length / 1MB
$dirMb = ((Get-ChildItem $artifacts -File | Where-Object Extension -ne '.pdb' | Measure-Object Length -Sum).Sum) / 1MB
Write-Host ("publish-aot: published in {0:F1}s, ZTestbed.exe {1:F2} MB, folder without pdb {2:F2} MB" -f $publishSeconds, $exeMb, $dirMb)

$shaft = Join-Path $root 'testbed/assets/a2_shaft.scene'
$shaftParams = Join-Path $root 'testbed/assets/a2_shaft.params'
$runs = @(
    @{ Name = 'triangle-headless'; Png = 'frame.png'; Args = @('--headless', '--scene', 'triangle') }
    @{ Name = 'shaft-headless'; Png = 'frame.png'; Args = @('--headless', '--scene', $shaft, '--params', $shaftParams) }
    @{ Name = 'lizard-headless'; Png = 'frame.png'; Args = @('--headless', '--scene', 'lizard', '--frames', '30') }
    @{ Name = 'triangle-window'; Png = 'window.png'; Args = @($visibility, '--scene', 'triangle', '--frames', '120') }
    @{ Name = 'shaft-window'; Png = 'window.png'; Args = @($visibility, '--scene', $shaft, '--params', $shaftParams, '--frames', '120') }
)
$failed = 0
foreach ($run in $runs) {
    $dir = Join-Path $Out $run.Name
    if (Test-Path $dir) { Remove-Item -Recurse -Force $dir }
    $log = & $exe @($run.Args + @('--out', $dir)) 2>&1
    $code = $LASTEXITCODE
    $png = Join-Path $dir $run.Png
    $ok = $code -eq 0 -and (Test-Path $png) -and (Get-Item $png).Length -gt 0
    if ($ok) {
        Write-Host "publish-aot: $($run.Name) ok -> $png"
        continue
    }
    $failed++
    Write-Host "publish-aot: $($run.Name) FAILED (exit $code)"
    $log | ForEach-Object { Write-Host "  $_" }
}
if ($failed -gt 0) { exit 1 }
Write-Host 'publish-aot: pass'
