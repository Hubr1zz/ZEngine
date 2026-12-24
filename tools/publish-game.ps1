#requires -Version 7
<#
.SYNOPSIS
  Publishes a game's own exe (games/<Game>.App) with Native AOT to artifacts/games/<Game> and plays it for a moment in a
  (hidden) window, from that folder alone: the exe, the native libraries and the game's assets beside it.
.OUTPUTS
  out/games/<Game>/window.png ; exit code 0 when the publish had no unexpected ILC warning and the run succeeded.
#>
param(
    [string]$Game = 'Empty',
    [string]$Out = 'out/games',
    [int]$Frames = 240,
    # Watch it: opens the window, which is hidden otherwise (docs/离线测试与检查入口.md, 4.1).
    [switch]$Show
)
$ErrorActionPreference = 'Stop'
$visibility = $Show ? '--show' : '--hidden'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$project = "games/$Game.App"
if (-not (Test-Path $project)) {
    Write-Host "publish-game: no $project (games with an exe: $((Get-ChildItem games -Directory -Filter '*.App' | ForEach-Object { $_.Name -replace '\.App$', '' }) -join ', '))"
    exit 2
}
$outDir = [IO.Path]::GetFullPath((Join-Path $root "$Out/$Game"))
$artifacts = Join-Path $root "artifacts/games/$Game"
if (Test-Path $artifacts) { Remove-Item -Recurse -Force $artifacts }

# ILC locates link.exe through vcvarsall.bat, whose VS 18 helper scripts call vswhere.exe by name.
$vsInstaller = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
if ((Test-Path (Join-Path $vsInstaller 'vswhere.exe')) -and ($env:PATH -notlike "*$vsInstaller*")) { $env:PATH = "$vsInstaller;$env:PATH" }

$timer = [Diagnostics.Stopwatch]::StartNew()
$publishLog = dotnet publish $project -c Release -r win-x64 -o $artifacts 2>&1
$publishSeconds = $timer.Elapsed.TotalSeconds
if ($LASTEXITCODE -ne 0) {
    $publishLog | Select-String -Pattern 'error|warn' | ForEach-Object { Write-Host $_ }
    Write-Host "publish-game: publish failed ($LASTEXITCODE)"
    exit 1
}
# ILC warnings are not errors (see the .App csproj); only the known SharpGLTF.Core ones are allowed.
$ilcWarnings = $publishLog | Select-String -Pattern 'warning IL\d{4}' | ForEach-Object Line | Sort-Object -Unique
$unexpected = $ilcWarnings | Where-Object { $_ -notmatch 'SharpGLTF' }
if ($unexpected) {
    $unexpected | ForEach-Object { Write-Host $_ }
    Write-Host "publish-game: unexpected ILC warnings ($(@($unexpected).Count))"
    exit 1
}
Write-Host "publish-game: ILC warnings: $(@($ilcWarnings).Count), all from SharpGLTF.Core (allowed)"
$exe = Join-Path $artifacts "$Game.App.exe"
$exeMb = (Get-Item $exe).Length / 1MB
$dirMb = ((Get-ChildItem $artifacts -File -Recurse | Where-Object Extension -ne '.pdb' | Measure-Object Length -Sum).Sum) / 1MB
Write-Host ("publish-game: published in {0:F1}s, {1}.App.exe {2:F2} MB, folder without pdb {3:F2} MB" -f $publishSeconds, $Game, $exeMb, $dirMb)
# The development tools must not be in a game.
$tools = Get-ChildItem $artifacts -File -Recurse | Where-Object Name -Match 'ZEngine\.(Tools|Editor)|ZTestbed'
if ($tools) {
    Write-Host "publish-game: development tools in the published game: $($tools.Name -join ', ')"
    exit 1
}

if (Test-Path $outDir) { Remove-Item -Recurse -Force $outDir }
# Started from elsewhere: a game finds its files from where its exe is, not from the working directory.
Push-Location ([IO.Path]::GetTempPath())
try {
    $log = & $exe $visibility --frames $Frames --out $outDir 2>&1
    $code = $LASTEXITCODE
}
finally { Pop-Location }
$png = Join-Path $outDir 'window.png'
$log | ForEach-Object { Write-Host "  $_" }
# The run must have found its files beside the exe, not in the repository.
$beside = [bool]($log | Select-String -SimpleMatch $artifacts -Quiet)
$fromRepository = [bool]($log | Select-String -SimpleMatch (Join-Path $root 'games') -Quiet)
if ($code -ne 0 -or -not (Test-Path $png) -or (Get-Item $png).Length -eq 0 -or -not $beside -or $fromRepository) {
    Write-Host "publish-game: $Game FAILED (exit $code, content beside the exe: $beside, content from the repository: $fromRepository)"
    exit 1
}
Write-Host "publish-game: $Game ok -> $png"
Write-Host 'publish-game: pass'
