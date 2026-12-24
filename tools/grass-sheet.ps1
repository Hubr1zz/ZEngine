#requires -Version 7
<#
.SYNOPSIS
  Builds and opens the grass sheet scene (docs/草浪.md) in a window; edits to testbed/assets/grass_sheet/grass_sheet.params
  show at once. Further arguments go to ZTestbed unchanged, e.g.
    pwsh tools/grass-sheet.ps1 --size 1920x1080
#>
# No param() block: ZTestbed arguments such as --out would otherwise be taken for PowerShell's -OutVariable.
$AppArgs = @($args)
$root = Split-Path -Parent $PSScriptRoot
$log = dotnet build (Join-Path $root 'testbed/ZTestbed') -c Release -nologo 2>&1
if ($LASTEXITCODE -ne 0) {
    $log | Select-String -Pattern ': error ' | ForEach-Object Line | Sort-Object -Unique | Write-Host
    Write-Host 'grass-sheet: build failed'
    exit 1
}
$assets = Join-Path $root 'testbed/assets/grass_sheet'
if ($AppArgs -notcontains '--size') { $AppArgs += @('--size', '1600x900') }
& (Join-Path $root 'testbed/ZTestbed/bin/Release/net10.0/ZTestbed.exe') --scene (Join-Path $assets 'grass_sheet.scene') --params (Join-Path $assets 'grass_sheet.params') @AppArgs
exit $LASTEXITCODE
