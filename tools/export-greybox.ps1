#requires -Version 7
<#
.SYNOPSIS
  Exports testbed/greybox/a2_shaft.blend to testbed/assets/a2_shaft.glb (lights + cameras, modifiers applied).
.DESCRIPTION
  The .blend is only read, never saved. Blender is searched in: -Blender, then the places of tools/blender.ps1
  ($env:BLENDER_EXE, PATH, the usual install folders).
  Without Blender, downloads the Khronos LightsPunctualLamp sample (glTF-Binary) to testbed/assets/ instead.
#>
param([string]$Blender)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$assets = Join-Path $root 'testbed/assets'
$blend = Join-Path $root 'testbed/greybox/a2_shaft.blend'
$output = Join-Path $assets 'a2_shaft.glb'
New-Item -ItemType Directory -Force $assets | Out-Null

. "$PSScriptRoot/blender.ps1"
$exe = Find-Blender $Blender
if (-not $exe) {
    $url = 'https://raw.githubusercontent.com/KhronosGroup/glTF-Sample-Assets/main/Models/LightsPunctualLamp/glTF-Binary/LightsPunctualLamp.glb'
    $fallback = Join-Path $assets 'LightsPunctualLamp.glb'
    Write-Host "blender not found; downloading $url"
    Invoke-WebRequest $url -OutFile $fallback
    Write-Host "wrote $fallback"
    exit 0
}

$python = "import bpy; bpy.ops.export_scene.gltf(filepath=r'$output', export_format='GLB', export_lights=True, export_cameras=True, export_apply=True, export_attributes=True)"
Write-Host "blender: $exe"
& $exe -b $blend --python-exit-code 1 --python-expr $python
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $output)) { throw "blender export failed ($LASTEXITCODE)" }
Write-Host "wrote $output ($((Get-Item $output).Length) bytes)"
