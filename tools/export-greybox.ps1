#requires -Version 7
<#
.SYNOPSIS
  Exports testbed/greybox/a2_shaft.blend to testbed/assets/a2_shaft.glb (lights + cameras, modifiers applied).
.DESCRIPTION
  The .blend is only read, never saved. Blender is searched in: -Blender, $env:BLENDER_EXE, PATH,
  C:\Program Files\Blender Foundation\*\blender.exe, D:\Blender\blender.exe (path used by build_a2_shaft.py).
  Without Blender, downloads the Khronos LightsPunctualLamp sample (glTF-Binary) to testbed/assets/ instead.
#>
param([string]$Blender)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$assets = Join-Path $root 'testbed/assets'
$blend = Join-Path $root 'testbed/greybox/a2_shaft.blend'
$output = Join-Path $assets 'a2_shaft.glb'
New-Item -ItemType Directory -Force $assets | Out-Null

function Find-Blender {
    $candidates = @($Blender, $env:BLENDER_EXE)
    # Only real executables on PATH (a stale blender.cmd shim would fail).
    $candidates += Get-Command blender -All -ErrorAction SilentlyContinue | Where-Object { $_.Source -like '*.exe' } | ForEach-Object Source
    $candidates += Get-ChildItem 'C:\Program Files\Blender Foundation\*\blender.exe' -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | ForEach-Object FullName
    $candidates += 'D:\Blender\blender.exe'
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path $candidate)) { return $candidate }
    }
    return $null
}

$exe = Find-Blender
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
