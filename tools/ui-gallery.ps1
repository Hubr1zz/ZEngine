#requires -Version 7
<#
.SYNOPSIS
  Opens the widget gallery (帮助 > 组件样张): builds ZTestbed (Debug) and starts a window with the panel open.
    pwsh tools/ui-gallery.ps1
  Edit src/ZEngine.Core/Theme/editor.theme while it runs: the whole UI follows on save. Close the window to end.
  Further arguments go to ZTestbed, e.g. --size 1600x1000 or --scene testbed/assets/a2_shaft.scene.
#>
# No param() block: ZTestbed arguments such as --out would otherwise be taken for PowerShell's -OutVariable.
$AppArgs = @($args)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$native = Join-Path $root 'src/ZEngine.WebGPU/native/win-x64/wgpu_native.dll'
if (-not (Test-Path $native)) {
    Write-Host "ui-gallery: missing $native (not in git); copy src/ZEngine.WebGPU/native from the main checkout first."
    exit 1
}
if ($AppArgs -notcontains '--scene') { $AppArgs = @('--scene', 'triangle') + $AppArgs }
dotnet run --project testbed/ZTestbed -c Debug -- --ui-gallery @AppArgs
exit $LASTEXITCODE
