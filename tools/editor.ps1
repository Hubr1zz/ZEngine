#requires -Version 7
<#
.SYNOPSIS
  Opens the level editor (docs/编辑器.md): builds what is missing, then starts it with the scene of last time.
    pwsh tools/editor.ps1
    pwsh tools/editor.ps1 --watch      # C# edits (editor extensions too) apply while it runs, see tools/watch.ps1
  Further arguments go to ZTestbed, e.g. --game empty or --scene testbed/assets/a2_shaft.scene.
#>
# No param() block: ZTestbed arguments such as --out would otherwise be taken for PowerShell's -OutVariable.
$AppArgs = @($args)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new()
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if (-not (Test-Path (Join-Path $root 'src/ZEngine.WebGPU/native/win-x64/wgpu_native.dll'))) {
    & (Join-Path $PSScriptRoot 'gen-webgpu.ps1') -SkipGenerate
}
if (-not (Test-Path (Join-Path $root 'src/ZEngine.Audio/native/win-x64/zaudio.dll'))) {
    # Without it the editor runs silently, so a computer without a C compiler can still use it.
    try { & (Join-Path $PSScriptRoot 'build-audio.ps1') } catch { Write-Host "editor: no sound ($_)" }
}
if ($AppArgs -notcontains '--size') { $AppArgs += @('--size', '1600x900') }
if ($AppArgs -contains '--watch') {
    $AppArgs = @('--edit') + @($AppArgs | Where-Object { $_ -ne '--watch' })
    & (Join-Path $PSScriptRoot 'watch.ps1') @AppArgs
    exit $LASTEXITCODE
}
Write-Host 'editor: building...'
$log = dotnet build (Join-Path $root 'testbed/ZTestbed') -c Debug -nologo 2>&1
if ($LASTEXITCODE -ne 0) {
    $log | Select-String -Pattern ': error ' | ForEach-Object Line | Sort-Object -Unique | Write-Host
    Write-Host 'editor: build failed (is another editor window still open?)'
    exit 1
}
& (Join-Path $root 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe') --edit @AppArgs
exit $LASTEXITCODE
