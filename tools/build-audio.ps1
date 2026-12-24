#requires -Version 7
<#
.SYNOPSIS
  One step: fetches miniaudio (pinned version, verified hash) and builds src/ZEngine.Audio/native/win-x64/zaudio.dll.
.DESCRIPTION
  1. Downloads miniaudio.h and LICENSE from the official repository mackron/miniaudio at a fixed release commit into
     .cache/ (skipped when already there) and checks their SHA-256.
  2. Compiles src/ZEngine.Audio/c/zaudio.c with the installed MSVC (found through vswhere), C runtime linked statically.
  3. Writes src/ZEngine.Audio/c/miniaudio-VERSION.txt and miniaudio-LICENSE.txt (committed; the DLL is not).
  Safe to re-run. Without the DLL the engine builds and runs with the silent null backend and the checks skip the
  miniaudio tests, so this script is only needed to hear something or to test the sound.
  To update miniaudio: change $Version, $Commit and the hashes together.
#>
$ErrorActionPreference = 'Stop'
$Version = '0.11.26'
$Commit = '877ea4a7c2601c7b0f2a44e83dfac42e6470fea6'
$Hashes = [ordered]@{
    'miniaudio.h' = '6b376c7fbb1352ba1e0e432ab66069b335ea9405e45cb6c30b97ef0f3c9c3e0e'
    'LICENSE'     = '457f1b500e0adf6bc059edddfa78a2f62012e7c3bb43476c20e0bd23b25ba0eb'
}

$root = Split-Path -Parent $PSScriptRoot
$sourceDir = Join-Path $root 'src/ZEngine.Audio/c'
$nativeDir = Join-Path $root 'src/ZEngine.Audio/native/win-x64'
$cache = Join-Path $root ".cache/miniaudio-$Version"
$work = Join-Path $root '.cache/zaudio-build'

# ---- download -------------------------------------------------------------------------------
New-Item -ItemType Directory -Force $cache, $work, $nativeDir | Out-Null
foreach ($name in $Hashes.Keys) {
    $path = Join-Path $cache $name
    if (-not (Test-Path $path)) {
        $url = "https://raw.githubusercontent.com/mackron/miniaudio/$Commit/$name"
        Write-Host "download $url"
        Invoke-WebRequest $url -OutFile "$path.part"
        Move-Item "$path.part" $path -Force
    }
    $hash = (Get-FileHash $path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($hash -ne $Hashes[$name]) { throw "$path has SHA-256 $hash, expected $($Hashes[$name]); delete it and rerun" }
}

# ---- compile --------------------------------------------------------------------------------
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$install = if (Test-Path $vswhere) { & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath }
if (-not $install) { throw 'MSVC not found: install the Visual Studio workload "Desktop development with C++" (the engine still runs without it, silently)' }
$vcvars = Join-Path $install 'VC\Auxiliary\Build\vcvars64.bat'
$output = Join-Path $work 'zaudio.dll'
if (Test-Path $output) { Remove-Item $output }
# /MT: no dependency on the VC++ runtime DLL. miniaudio itself compiles with warnings at /W4, our file is kept clean at /W3.
$batch = Join-Path $work 'build.cmd'
@"
@echo off
set "PATH=$(Split-Path $vswhere);%PATH%"
call "$vcvars" >nul || exit /b 1
cl /nologo /O2 /MT /LD /W3 /WX /utf-8 /std:c11 /I "$cache" "$(Join-Path $sourceDir 'zaudio.c')" /Fo"$work\\" /Fe"$output" /link /NOLOGO /IMPLIB:"$(Join-Path $work 'zaudio.lib')"
"@ | Set-Content $batch -Encoding utf8NoBOM
$log = & $env:ComSpec /c "chcp 65001 >nul & `"$batch`"" 2>&1
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $output)) {
    $log | ForEach-Object { Write-Host "  $_" }
    throw 'zaudio.dll did not compile'
}
Copy-Item $output (Join-Path $nativeDir 'zaudio.dll') -Force

Copy-Item (Join-Path $cache 'LICENSE') (Join-Path $sourceDir 'miniaudio-LICENSE.txt') -Force
@(
    "miniaudio $Version"
    "commit: $Commit"
    "miniaudio.h sha256: $($Hashes['miniaudio.h'])"
    "LICENSE sha256: $($Hashes['LICENSE'])"
    "source: https://github.com/mackron/miniaudio/tree/$Version"
) | Set-Content (Join-Path $sourceDir 'miniaudio-VERSION.txt') -Encoding utf8NoBOM
Write-Host "native: $(Join-Path $nativeDir 'zaudio.dll') ($([int]((Get-Item $output).Length / 1KB)) KB)"
