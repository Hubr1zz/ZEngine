#requires -Version 7
<#
.SYNOPSIS
  Downloads Khronos glTF sample models used by tests and manual checks into .cache/samples/ (not tracked by git).
.DESCRIPTION
  Currently: DamagedHelmet (glTF-Binary). Existing files are kept unless -Force is given.
#>
param([switch]$Force)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$samples = Join-Path $root '.cache/samples'
New-Item -ItemType Directory -Force $samples | Out-Null

$models = @(
    @{ Name = 'DamagedHelmet.glb'; Url = 'https://raw.githubusercontent.com/KhronosGroup/glTF-Sample-Assets/main/Models/DamagedHelmet/glTF-Binary/DamagedHelmet.glb' }
)
foreach ($model in $models) {
    $path = Join-Path $samples $model.Name
    if ((Test-Path $path) -and -not $Force) {
        Write-Host "exists: $path"
        continue
    }
    Write-Host "downloading $($model.Url)"
    $partial = "$path.part"
    Invoke-WebRequest $model.Url -OutFile $partial
    Move-Item -Force $partial $path
    Write-Host "wrote $path ($((Get-Item $path).Length) bytes)"
}
