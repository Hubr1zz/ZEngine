#requires -Version 7
<#
.SYNOPSIS
  Moves the pictures embedded in the .glb files of a folder into <folder>/textures/, one file per distinct picture, and
  makes the models refer to them. Needs neither Blender nor Python.
.DESCRIPTION
  A level whose models each carry their own copy of a shared texture stores that texture once per model, and repainting
  it means committing every one of those models again (docs/素材复用与仓库体积.md 2.2 甲). After this the .glb files hold
  only geometry; a picture is stored once and named after the glTF image (two different pictures with one name: the one
  used by fewer models gets a piece of its hash appended).
  The picture bytes are written as they were, so what the engine draws does not change. Models without embedded pictures
  are left alone, so running it again changes nothing.
.OUTPUTS
  One line per rewritten model and a summary. Exit code 0, or 1 with the reason (nothing is written then).
.EXAMPLE
  pwsh tools/externalize-textures.ps1 games/MyGame/assets/worlds/my_world/geo
#>
param([Parameter(Mandatory)][string]$Folder, [string]$Textures = 'textures')
$ErrorActionPreference = 'Stop'
$Folder = (Resolve-Path $Folder).Path
$unsupported = 'EXT_meshopt_compression', 'KHR_draco_mesh_compression'   # their data sits in buffer views this script does not follow

function Read-Glb([string]$path) {
    $bytes = [IO.File]::ReadAllBytes($path)
    if ($bytes.Length -lt 28 -or [BitConverter]::ToUInt32($bytes, 0) -ne 0x46546C67 -or [BitConverter]::ToUInt32($bytes, 4) -ne 2) { throw "${path}: not a binary glTF 2 file" }
    $jsonLength = [BitConverter]::ToUInt32($bytes, 12)
    if ([BitConverter]::ToUInt32($bytes, 16) -ne 0x4E4F534A) { throw "${path}: the first chunk is not JSON" }
    $binHeader = 20 + $jsonLength
    $bin = [byte[]]::new(0)
    if ($binHeader + 8 -le $bytes.Length) {
        if ([BitConverter]::ToUInt32($bytes, $binHeader + 4) -ne 0x004E4942) { throw "${path}: the second chunk is not binary data" }
        $bin = [byte[]]::new([BitConverter]::ToUInt32($bytes, $binHeader))
        [Array]::Copy($bytes, $binHeader + 8, $bin, 0, $bin.Length)
    }
    $doc = [Text.Json.Nodes.JsonNode]::Parse([Text.Encoding]::UTF8.GetString($bytes, 20, $jsonLength))
    return @{ Path = $path; Doc = $doc; Bin = $bin }
}

function Get-Int($node, [string]$key, [int]$default = 0) {
    $value = $node[$key]
    if ($null -eq $value) { return $default }
    return $value.GetValue[int]()
}

function Get-ViewBytes($glb, [int]$view) {
    $node = $glb.Doc['bufferViews'][$view]
    if ((Get-Int $node 'buffer') -ne 0) { throw "$($glb.Path): buffer view $view is not in the file's own buffer" }
    $bytes = [byte[]]::new((Get-Int $node 'byteLength'))
    [Array]::Copy($glb.Bin, (Get-Int $node 'byteOffset'), $bytes, 0, $bytes.Length)
    return , $bytes
}

function Set-Reference($node, [string]$key, [int[]]$map, [string]$what) {
    if ($null -eq $node -or $null -eq $node[$key]) { return }
    $new = $map[$node[$key].GetValue[int]()]
    if ($new -lt 0) { throw "$what refers to a picture's buffer view" }
    $node[$key] = [Text.Json.Nodes.JsonValue]::Create($new)
}

# ---- 1. every embedded picture of the folder ---------------------------------------------------------------------
$models = [Collections.Generic.List[object]]::new()
$pictures = @{}   # sha256 -> @{ Name; Bytes; Extension; Users }
foreach ($file in Get-ChildItem $Folder -Filter '*.glb' | Sort-Object Name) {
    $glb = Read-Glb $file.FullName
    $images = $glb.Doc['images']
    $embedded = @()
    if ($null -ne $images) {
        for ($i = 0; $i -lt $images.Count; $i++) {
            if ($null -ne $images[$i]['bufferView']) { $embedded += $i }
        }
    }
    if ($embedded.Count -eq 0) { continue }
    $used = @()
    if ($null -ne $glb.Doc['extensionsUsed']) { $used = @($glb.Doc['extensionsUsed'].AsArray() | ForEach-Object { $_.GetValue[string]() }) }
    $blocked = @($used | Where-Object { $_ -in $unsupported })
    if ($blocked.Count -gt 0) { Write-Host "externalize-textures: $($file.Name) uses $($blocked -join ', '), not supported"; exit 1 }
    $glb.Images = @{}
    foreach ($i in $embedded) {
        $image = $images[$i]
        $bytes = Get-ViewBytes $glb (Get-Int $image 'bufferView')
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
        $mime = $image['mimeType']?.GetValue[string]()
        $extension = switch ($mime) { 'image/png' { '.png' } 'image/jpeg' { '.jpg' } default { $null } }
        if (-not $extension) { Write-Host "externalize-textures: $($file.Name) image $i has the type '$mime', only png and jpeg are handled"; exit 1 }
        $name = $image['name']?.GetValue[string]()
        if (-not $name) { $name = "image_$($hash.Substring(0, 8))" }
        $name = $name -replace '[^A-Za-z0-9_.-]', '_'
        if (-not $pictures.ContainsKey($hash)) { $pictures[$hash] = @{ Name = $name; Bytes = $bytes; Extension = $extension; Users = 0; Hash = $hash } }
        $pictures[$hash].Users++
        $glb.Images[$i] = $hash
    }
    $models.Add($glb)
}
if ($models.Count -eq 0) { Write-Host "externalize-textures: no embedded pictures in $Folder, nothing to do"; exit 0 }

# ---- 2. file names: the image name; of two pictures with one name the more used one keeps it ---------------------------
$taken = @{}
foreach ($picture in $pictures.Values | Sort-Object @{ Expression = { $_.Users }; Descending = $true }, @{ Expression = { $_.Hash } }) {
    $fileName = $picture.Name + $picture.Extension
    if ($taken.ContainsKey($fileName)) { $fileName = "$($picture.Name)_$($picture.Hash.Substring(0, 6))$($picture.Extension)" }
    $taken[$fileName] = $picture.Hash
    $picture.File = $fileName
}
$textureDir = Join-Path $Folder $Textures
foreach ($picture in $pictures.Values) {
    $target = Join-Path $textureDir $picture.File
    if (-not (Test-Path $target)) { continue }
    $existing = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([IO.File]::ReadAllBytes($target))).ToLowerInvariant()
    if ($existing -ne $picture.Hash) { Write-Host "externalize-textures: $target exists with other content"; exit 1 }
}

# ---- 3. the models without their pictures (all built in memory before anything is written) ---------------------------
$relaxed = [Text.Json.JsonSerializerOptions]::new()
$relaxed.Encoder = [Text.Encodings.Web.JavaScriptEncoder]::UnsafeRelaxedJsonEscaping
$outputs = [Collections.Generic.List[object]]::new()
foreach ($glb in $models) {
    $doc = $glb.Doc
    $name = Split-Path $glb.Path -Leaf
    if ($doc['buffers'].Count -ne 1 -or $null -ne $doc['buffers'][0]['uri']) { Write-Host "externalize-textures: $name does not keep its data in one embedded buffer"; exit 1 }
    $views = $doc['bufferViews']
    $drop = [Collections.Generic.HashSet[int]]::new()
    foreach ($i in $glb.Images.Keys) { [void]$drop.Add((Get-Int $doc['images'][$i] 'bufferView')) }
    # remaining views keep their order; each starts on a multiple of four, as glTF asks for
    $map = [int[]]::new($views.Count)
    $stream = [IO.MemoryStream]::new()
    $kept = [Collections.Generic.List[object]]::new()
    for ($v = 0; $v -lt $views.Count; $v++) {
        if ($drop.Contains($v)) { $map[$v] = -1; continue }
        $bytes = Get-ViewBytes $glb $v
        while ($stream.Length % 4 -ne 0) { $stream.WriteByte(0) }
        $view = $views[$v]
        $view['byteOffset'] = [Text.Json.Nodes.JsonValue]::Create([int]$stream.Length)
        $stream.Write($bytes, 0, $bytes.Length)
        $map[$v] = $kept.Count
        $kept.Add($view)
    }
    while ($stream.Length % 4 -ne 0) { $stream.WriteByte(0) }
    $views.Clear()
    foreach ($view in $kept) { $views.Add($view) }
    try {
        if ($null -ne $doc['accessors']) {
            for ($a = 0; $a -lt $doc['accessors'].Count; $a++) {
                $accessor = $doc['accessors'][$a]
                Set-Reference $accessor 'bufferView' $map "accessor $a"
                Set-Reference $accessor['sparse']?['indices'] 'bufferView' $map "accessor $a"
                Set-Reference $accessor['sparse']?['values'] 'bufferView' $map "accessor $a"
            }
        }
    }
    catch { Write-Host "externalize-textures: ${name}: $($_.Exception.Message)"; exit 1 }
    foreach ($i in $glb.Images.Keys) {
        $image = $doc['images'][$i].AsObject()
        [void]$image.Remove('bufferView')
        [void]$image.Remove('mimeType')
        $image['uri'] = [Text.Json.Nodes.JsonValue]::Create("$Textures/$($pictures[$glb.Images[$i]].File)")
    }
    $bin = $stream.ToArray()
    $doc['buffers'][0]['byteLength'] = [Text.Json.Nodes.JsonValue]::Create($bin.Length)
    $json = [Text.Encoding]::UTF8.GetBytes($doc.ToJsonString($relaxed))
    $jsonPadded = [byte[]]::new([Math]::Ceiling($json.Length / 4) * 4)
    [Array]::Fill($jsonPadded, [byte]0x20)
    [Array]::Copy($json, $jsonPadded, $json.Length)
    $out = [IO.MemoryStream]::new()
    $writer = [IO.BinaryWriter]::new($out)
    $writer.Write([uint32]0x46546C67); $writer.Write([uint32]2); $writer.Write([uint32](12 + 8 + $jsonPadded.Length + 8 + $bin.Length))
    $writer.Write([uint32]$jsonPadded.Length); $writer.Write([uint32]0x4E4F534A); $writer.Write($jsonPadded)
    $writer.Write([uint32]$bin.Length); $writer.Write([uint32]0x004E4942); $writer.Write($bin)
    $writer.Flush()
    $outputs.Add(@{ Path = $glb.Path; Bytes = $out.ToArray(); Before = (Get-Item $glb.Path).Length; Pictures = $glb.Images.Count })
}

# ---- 4. write: pictures first, so a model never refers to a file that is not there yet --------------------------------
New-Item -ItemType Directory -Force $textureDir | Out-Null
$written = 0
foreach ($picture in $pictures.Values) {
    $target = Join-Path $textureDir $picture.File
    if (Test-Path $target) { continue }
    [IO.File]::WriteAllBytes($target, $picture.Bytes)
    $written++
}
foreach ($output in $outputs) {
    $temp = "$($output.Path).tmp"
    [IO.File]::WriteAllBytes($temp, $output.Bytes)
    Move-Item -LiteralPath $temp -Destination $output.Path -Force
    Write-Host ("externalize-textures: {0}: {1} picture(s) out, {2:F1} MB -> {3:F1} MB" -f (Split-Path $output.Path -Leaf), $output.Pictures, ($output.Before / 1MB), ($output.Bytes.Length / 1MB))
}
$before = ($outputs | ForEach-Object { $_.Before } | Measure-Object -Sum).Sum
$after = ($outputs | ForEach-Object { $_.Bytes.Length } | Measure-Object -Sum).Sum + ($pictures.Values | ForEach-Object { $_.Bytes.Length } | Measure-Object -Sum).Sum
Write-Host ("externalize-textures: {0} model(s), {1} distinct picture(s) ({2} new file(s)) in {3}; {4:F1} MB -> {5:F1} MB" -f $outputs.Count, $pictures.Count, $written, $textureDir, ($before / 1MB), ($after / 1MB))
