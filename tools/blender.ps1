#requires -Version 7
<#
.SYNOPSIS
  Where Blender is, and a Python that has numpy. The one place that knows these paths; dot-source it:
    . "$PSScriptRoot/blender.ps1"
.DESCRIPTION
  Blender is searched in: the given path, $env:BLENDER_EXE, PATH, C:\Program Files\Blender Foundation\*\blender.exe, D:\Blender\blender.exe.
  Set BLENDER_EXE on a machine where it is somewhere else.
#>

function Find-Blender([string]$Given) {
    $candidates = @($Given, $env:BLENDER_EXE)
    # Only real executables on PATH (a stale blender.cmd shim would fail).
    $candidates += Get-Command blender -All -ErrorAction SilentlyContinue | Where-Object { $_.Source -like '*.exe' } | ForEach-Object Source
    $candidates += Get-ChildItem 'C:\Program Files\Blender Foundation\*\blender.exe' -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | ForEach-Object FullName
    $candidates += 'D:\Blender\blender.exe'
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path $candidate)) { return $candidate }
    }
    return $null
}

# A Python with numpy: the one on PATH when it has numpy, else the one Blender brings (<blender folder>/<version>/python/bin).
function Find-NumpyPython([string]$Blender) {
    $candidates = @(Get-Command python -All -ErrorAction SilentlyContinue | Where-Object { $_.Source -like '*.exe' } | ForEach-Object Source)
    $exe = Find-Blender $Blender
    if ($exe) { $candidates += Get-ChildItem (Join-Path (Split-Path -Parent $exe) '*/python/bin/python.exe') -ErrorAction SilentlyContinue | ForEach-Object FullName }
    foreach ($candidate in $candidates) {
        & $candidate -I -c 'import numpy' 2>$null
        if ($LASTEXITCODE -eq 0) { return $candidate }
    }
    return $null
}
