#requires -Version 7
<#
.SYNOPSIS
  The one entry to the asset generator scripts (testbed/dressing, testbed/greybox). Finds Blender and a Python with numpy itself.
    pwsh tools/regen-assets.ps1                      # every target: writes to out/regen-assets/<target> and compares with the repository
    pwsh tools/regen-assets.ps1 atlas meadow         # only these
    pwsh tools/regen-assets.ps1 atlas -Write         # writes into the repository (the files that are checked in)
    pwsh tools/regen-assets.ps1 -List                # the targets
.DESCRIPTION
  Every generator is deterministic, so without -Write the result must be the same as the checked-in files, byte for byte
  (compared with HEAD, so the line endings of the checkout do not matter). A file that differs means the script, its
  inputs, or the Python it ran on changed; nothing in the repository is touched.
  Pictures that Blender renders (the model thumbnails) carry the time they were written, so for a .png that differs the
  picture itself is compared (size and pixel data) and reported as "same picture".
  greybox (build_a2_shaft.py: the .blend and, through tools/export-greybox.ps1, a2_shaft.glb) runs only when named, and only
  with -Write: Blender does not write the same bytes twice.
  Paths: tools/blender.ps1. Shared code of the scripts: testbed/dressing/gen_common.py.
.OUTPUTS
  Exit code 0 when every regenerated file is the same as in the repository (or with -Write: every script succeeded), else 1.
#>
param(
    [Parameter(Position = 0, ValueFromRemainingArguments)][string[]]$Targets,
    [switch]$Write,
    [switch]$List,
    [string]$Blender
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new()
$root = (Split-Path -Parent $PSScriptRoot) -replace '\\', '/'
. "$PSScriptRoot/blender.ps1"

# with: python = any Python 3, numpy = a Python with numpy, blender = Blender itself. In this order when several are run.
$all = [ordered]@{
    'base'         = @{ with = 'numpy';   script = 'testbed/dressing/gen_base.py';        about = 'wall, floor, moss, trim textures (testbed/greybox/textures)' }
    'atlas'        = @{ with = 'numpy';   script = 'testbed/dressing/gen_atlas.py';       about = 'foliage and decal atlas, atlas.tiles (testbed/assets/dressing)' }
    'meadow'       = @{ with = 'python';  script = 'testbed/greybox/gen_meadow.py';       about = 'height and density maps of the meadow and the pond' }
    'dressing'     = @{ with = 'numpy';   script = 'testbed/greybox/dress_a2_shaft.py';   about = 'testbed/assets/a2_shaft.dressing' }
    'greybox'      = @{ with = 'blender'; script = 'testbed/greybox/build_a2_shaft.py';   about = 'a2_shaft.blend and a2_shaft.glb; only with -Write'; args = @('--no-render'); writeOnly = $true }
}
if ($List) {
    $all.GetEnumerator() | ForEach-Object { '{0,-13} {1,-8} {2}' -f $_.Key, $_.Value.with, $_.Value.about }
    exit 0
}
$unknown = @($Targets | Where-Object { $_ -and -not $all.Contains($_) })
if ($unknown) {
    Write-Host "regen-assets: no target $($unknown -join ', ') (targets: $($all.Keys -join ', '))"
    exit 2
}
$names = @($all.Keys | Where-Object { $Targets ? ($_ -in $Targets) : (-not $all[$_].writeOnly) })
$skipped = @($names | Where-Object { $all[$_].writeOnly -and -not $Write })
if ($skipped) { Write-Host "regen-assets: $($skipped -join ', ') only runs with -Write (Blender does not write the same bytes twice)" }
$names = @($names | Where-Object { $_ -notin $skipped })

$blenderExe = Find-Blender $Blender
$tools = @{ blender = $blenderExe; numpy = (Find-NumpyPython $Blender) }
$tools.python = (Get-Command python -All -ErrorAction SilentlyContinue | Where-Object { $_.Source -like '*.exe' } | Select-Object -First 1 -ExpandProperty Source) ?? $tools.numpy
Write-Host "regen-assets: blender = $($tools.blender ?? 'not found'), python with numpy = $($tools.numpy ?? 'not found')"

# Size and pixel data of a PNG, without the chunks that carry times and the like.
function Get-PictureHash([byte[]]$Bytes) {
    $kept = [IO.MemoryStream]::new()
    for ($at = 8; $at + 12 -le $Bytes.Length; ) {
        $length = ($Bytes[$at] -shl 24) -bor ($Bytes[$at + 1] -shl 16) -bor ($Bytes[$at + 2] -shl 8) -bor $Bytes[$at + 3]
        if ([Text.Encoding]::ASCII.GetString($Bytes, $at + 4, 4) -in 'IHDR', 'IDAT') { $kept.Write($Bytes, $at + 8, $length) }
        $at += 12 + $length
    }
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($kept.ToArray()))
}

# A file kept in Git LFS (.gitattributes) is a small pointer in the repository: the name of the real file, its SHA-256,
# and where that file is in the LFS store of the repository. $null for a file that is in git itself.
function Get-LfsObject([string]$Blob) {
    if ([long](git -C $root cat-file -s $Blob) -gt 1024) { return $null }
    $pointer = @(git -C $root cat-file blob $Blob)
    if (-not "$($pointer[0])".StartsWith('version https://git-lfs')) { return $null }
    $oid = $pointer | ForEach-Object { if ($_ -match '^oid sha256:([0-9a-f]{64})$') { $Matches[1] } } | Select-Object -First 1
    if (-not $oid) { return $null }
    $store = git -C $root rev-parse --path-format=absolute --git-common-dir
    return [pscustomobject]@{ Oid = $oid; Path = "$store/lfs/objects/$($oid.Substring(0, 2))/$($oid.Substring(2, 2))/$oid" }
}

$failed, $different, $missing, $same, $samePicture = @(), @(), @(), 0, 0
foreach ($name in $names) {
    $target = $all[$name]
    $tool = $tools[$target.with]
    if (-not $tool) {
        Write-Host "regen-assets: $name skipped, it needs $($target.with) (set BLENDER_EXE, see tools/blender.ps1)"
        $missing += $name
        continue
    }
    $out = "$root/out/regen-assets/$name"
    if ($Write) { $env:ZENGINE_ASSET_OUT = $null }
    else {
        if (Test-Path $out) { Remove-Item -Recurse -Force $out }
        $env:ZENGINE_ASSET_OUT = $out
    }
    Write-Host "regen-assets: $name ..."
    $extra = @($target.args | Where-Object { $_ })
    $env:PYTHONDONTWRITEBYTECODE = '1'
    $timer = [Diagnostics.Stopwatch]::StartNew()
    if ($target.with -eq 'blender') { $log = & $tool -b --factory-startup --python-exit-code 1 -P "$root/$($target.script)" -- @extra 2>&1 }
    else { $log = & $tool -I -B "$root/$($target.script)" @extra 2>&1 }
    $code = $LASTEXITCODE
    $env:ZENGINE_ASSET_OUT = $null
    if ($code -ne 0) {
        $log | Select-Object -Last 30 | ForEach-Object { Write-Host "    $_" }
        Write-Host "regen-assets: $name failed ($code)"
        $failed += $name
        continue
    }
    if ($Write) {
        if ($name -eq 'greybox') {
            & "$PSScriptRoot/export-greybox.ps1" -Blender $blenderExe
            if ($LASTEXITCODE -ne 0) { $failed += $name; continue }
        }
        Write-Host ("regen-assets: {0} written into the repository in {1:F0} s" -f $name, $timer.Elapsed.TotalSeconds)
        continue
    }
    $files = @(Get-ChildItem $out -File -Recurse -ErrorAction SilentlyContinue)
    $bad = @()
    foreach ($file in $files) {
        $relative = ($file.FullName -replace '\\', '/').Substring($out.Length + 1)
        $mine = git -C $root hash-object --no-filters -- $file.FullName
        $theirs = git -C $root rev-parse -q --verify "HEAD:$relative" 2>$null
        if ($mine -eq $theirs) { $same++; continue }
        $lfs = $theirs ? (Get-LfsObject $theirs) : $null
        if ($lfs -and $lfs.Oid -eq (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()) { $same++; continue }
        if ($theirs -and $file.Extension -eq '.png' -and (-not $lfs -or (Test-Path -LiteralPath $lfs.Path))) {
            $checkedIn = "$out.checked-in.png"
            if ($lfs) { Copy-Item -LiteralPath $lfs.Path $checkedIn }
            else { Start-Process git -ArgumentList '-C', "`"$root`"", 'cat-file', 'blob', $theirs -RedirectStandardOutput $checkedIn -NoNewWindow -Wait }
            $equal = (Get-PictureHash ([IO.File]::ReadAllBytes($file.FullName))) -eq (Get-PictureHash ([IO.File]::ReadAllBytes($checkedIn)))
            Remove-Item $checkedIn
            if ($equal) { $samePicture++; continue }
        }
        $bad += ($theirs ? "different  $relative" : "not in the repository  $relative")
    }
    $different += $bad
    Write-Host ("regen-assets: {0}: {1} files in {2:F0} s, {3}" -f $name, $files.Count, $timer.Elapsed.TotalSeconds, ($bad ? "$($bad.Count) NOT the same" : 'all the same as in the repository'))
    $bad | ForEach-Object { Write-Host "    $_" }
    if (-not $files) { $failed += $name; Write-Host "regen-assets: $name wrote nothing to $out" }
}
if ($Write) {
    Write-Host "regen-assets: done$($failed ? ", failed: $($failed -join ', ')" : '')"
    exit ($failed ? 1 : 0)
}
Write-Host "regen-assets: $same files the same as in the repository$($samePicture ? ", $samePicture the same picture (other bytes of the .png differ)" : ''), $($different.Count) not$($failed ? ", failed: $($failed -join ', ')" : '')$($missing ? ", not run: $($missing -join ', ')" : ''); output in out/regen-assets"
exit (($failed -or $different -or $missing) ? 1 : 0)
