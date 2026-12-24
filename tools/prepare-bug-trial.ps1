#requires -Version 7
<#
.SYNOPSIS
  Builds an isolated sandbox for an injected-bug trial (P1 acceptance, docs/离线测试与检查入口.md section 9).
.DESCRIPTION
  Exports a commit without git history (so the fixer cannot diff against the original), copies the gitignored native
  libraries, applies the injector's patch and builds once. The patch must live outside the repository and the sandbox.
.EXAMPLE
  pwsh -NoProfile -File tools/prepare-bug-trial.ps1 -Patch D:\trials\bug.patch -Out D:\trials\sandbox
#>
param(
    [Parameter(Mandatory)][string]$Patch,
    [Parameter(Mandatory)][string]$Out,
    [string]$Ref = 'HEAD'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$Patch = [IO.Path]::GetFullPath($Patch)
$Out = [IO.Path]::GetFullPath($Out)

if (-not (Test-Path $Patch)) { throw "patch not found: $Patch" }
if ($Patch.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { throw 'keep the patch outside the repository' }
if ((Test-Path $Out) -and (Get-ChildItem $Out -Force | Select-Object -First 1)) { throw "output directory is not empty: $Out" }
$native = Join-Path $root 'src/ZEngine.WebGPU/native'
if (-not (Test-Path $native)) { throw 'src/ZEngine.WebGPU/native missing; run tools/gen-webgpu.ps1 first' }

$commit = git -C $root rev-parse $Ref
if ($LASTEXITCODE -ne 0) { throw "git rev-parse $Ref failed" }
$zip = Join-Path ([IO.Path]::GetTempPath()) "bug-trial-$([Guid]::NewGuid().ToString('N')).zip"
try {
    # repository (LF) line endings, so patches made with git diff apply cleanly
    git -C $root -c core.autocrlf=false archive --format=zip -o $zip $commit
    if ($LASTEXITCODE -ne 0) { throw 'git archive failed' }
    Expand-Archive -Path $zip -DestinationPath $Out
}
finally {
    Remove-Item $zip -ErrorAction SilentlyContinue
}
Copy-Item -Recurse $native (Join-Path $Out 'src/ZEngine.WebGPU/native')

git -C $Out apply --whitespace=nowarn $Patch
if ($LASTEXITCODE -ne 0) { throw 'git apply failed' }
$log = dotnet build (Join-Path $Out 'ZEngine.slnx') -c Debug -warnaserror -nologo 2>&1
if ($LASTEXITCODE -ne 0) { $log | Select-String ': (error|warning) '; throw 'sandbox does not build with the patch' }
Write-Host "sandbox ready: $Out (from $($commit.Substring(0, 7)) plus $(Split-Path -Leaf $Patch), no git history)"
