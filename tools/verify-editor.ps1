#requires -Version 7
<#
.SYNOPSIS
  Level editor check (docs/编辑器.md): drives editor windows with UI scripts through what a person does without touching code
  or text — new scene, room, light, sound, prefab, play, stop, save, open again — in the empty game, and checks the files it
  wrote, the pictures before and after reopening, and that an idle editor allocates nothing per frame.
.OUTPUTS
  Screenshots, logs and the written scenes under -Out (default out/verify-editor). Prints one line per check; exit 0 when all pass,
  1 otherwise. Needs a Debug build (the editor is not in Release) and a desktop session. No window
  appears (-Show opens them; leave the mouse off them then).
#>
param(
    [string]$Exe = 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe',
    [string]$Out = 'out/verify-editor',
    # Only the scenarios whose name matches.
    [string]$Only = '*',
    # Watch it: opens the windows, which are hidden otherwise (docs/离线测试与检查入口.md, 4.1).
    [switch]$Show
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'gpu-lock.ps1')
if (-not (Test-GpuLock)) { Invoke-WithGpuLock $PSCommandPath $PSBoundParameters }
$visibility = $Show ? '--show' : '--hidden'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new()
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$Exe = [IO.Path]::GetFullPath((Join-Path $root $Exe))
$Out = [IO.Path]::GetFullPath((Join-Path $root $Out))
if (-not (Test-Path $Exe)) { Write-Host "verify-editor: $Exe not found; build first (dotnet build ZEngine.slnx -c Debug)"; exit 1 }
if (Test-Path $Out) { Remove-Item -Recurse -Force $Out }
New-Item -ItemType Directory -Force $Out | Out-Null
$script:failed = 0
# What the editor writes goes here, not into games/Empty.
$content = Join-Path $Out 'content'
# The same folder as the asset panel names it.
$asset = [IO.Path]::GetRelativePath($root, $Out).Replace('\', '/')

function Test-That([bool]$Condition, [string]$What) {
    if ($Condition) { Write-Host "  ok    $What" } else { Write-Host "  FAIL  $What"; $script:failed++ }
}

# Runs one editor with a UI script and checks its exit code, its script errors and that every shot was written; returns the log.
function Invoke-Scenario([string]$Name, [string]$Steps, [string[]]$Arguments) {
    $dir = Join-Path $Out $Name
    New-Item -ItemType Directory -Force $dir | Out-Null
    $scriptPath = Join-Path $dir 'steps.uiscript'
    Set-Content -Path $scriptPath -Value $Steps -Encoding utf8NoBOM
    $env:ZTESTBED_UI_SCRIPT = $scriptPath
    try { $log = & $Exe @('--edit', '--no-audio', $visibility) @Arguments --out $dir 2>&1 | ForEach-Object { "$_" } }
    finally { Remove-Item Env:ZTESTBED_UI_SCRIPT }
    $code = $LASTEXITCODE
    Set-Content -Path (Join-Path $dir 'run.log') -Value $log -Encoding utf8NoBOM
    Write-Host "verify-editor: $Name (exit $code)"
    $errors = @($log | Select-String -Pattern 'error: |Assertion failed|Unhandled exception')
    Test-That ($code -eq 0 -and $errors.Count -eq 0) "$Name`: ran to the end$(if ($errors.Count) { " ($($errors[0]))" })"
    $shots = @([regex]::Matches($Steps, '(?m)\sshot\s+(\S+)') | ForEach-Object { $_.Groups[1].Value })
    $missing = @($shots | Where-Object { -not (Test-Path (Join-Path $dir $_)) })
    Test-That ($missing.Count -eq 0) "$Name`: $($shots.Count) screenshots$(if ($missing.Count) { ", missing $($missing -join ', ')" })"
    return $log
}

# An idle editor allocates nothing that repeats every frame (the smallest object, 24 bytes, would add up to 1440 in 60).
function Test-NoAllocation($Log, [int]$Count, [string]$Name) {
    $reports = @($Log | Select-String -Pattern 'ui-script: alloc: (\d+) bytes' | ForEach-Object { $_.Matches[0].Groups[1].Value })
    # While the game runs its menu reports too; closed, it must allocate nothing either.
    $menu = @($Log | Select-String -Pattern 'menu alloc: (\d+) bytes' | ForEach-Object { $_.Matches[0].Groups[1].Value })
    Test-That ($reports.Count -eq $Count -and @($reports + $menu | Where-Object { [int]$_ -ge 1440 }).Count -eq 0) "$Name`: no managed allocation per frame while idle (bytes over 60 frames: $($reports -join ', '))"
}

# Mean difference (0..255) of two screenshots inside the viewport.
function Get-Difference([string]$First, [string]$Second) {
    Add-Type -AssemblyName System.Drawing
    $a = [Drawing.Bitmap]::new($First)
    $b = [Drawing.Bitmap]::new($Second)
    try {
        $sum = 0; $count = 0
        for ($y = 100; $y -lt 600; $y += 10) {
            for ($x = 300; $x -lt 1200; $x += 10) {
                $p = $a.GetPixel($x, $y); $q = $b.GetPixel($x, $y)
                $sum += [Math]::Abs($p.R - $q.R) + [Math]::Abs($p.G - $q.G) + [Math]::Abs($p.B - $q.B)
                $count += 3
            }
        }
        return $sum / $count
    }
    finally { $a.Dispose(); $b.Dispose() }
}

function Read-Text([string]$Path) { if (Test-Path $Path) { [IO.File]::ReadAllText($Path) } else { '' } }

# Dragging from the asset panel into the picture.
# The search brings the item up whatever the size of the panel.
function Find-Asset([string]$Text) { "0.2s click assets.search`n5 key Ctrl+A`n5 text $Text`n" }
function Drop([string]$Item, [string]$To) { "0.3s move asset.$Item`n5 press asset.$Item`n5 move viewport@0,0`n5 move $To`n10 release $To`n" }

# Types a place, and a turn around the vertical axis, into the inspector.
function Set-Place([double]$X, [double]$Y, [double]$Z, [double]$Turn = 0) {
    $steps = Set-Number 'position' 0 $X
    $steps += Set-Number 'position' 60 $Y
    $steps += Set-Number 'position' 120 $Z
    if ($Turn -ne 0) { $steps += Set-Number 'rotation' 60 $Turn }
    return $steps
}
function Set-Number([string]$Field, [int]$Offset, [double]$Value) {
    $text = $Value.ToString([Globalization.CultureInfo]::InvariantCulture)
    return "0.2s hold Ctrl`n5 click field.$Field@$Offset,0`n10 hold none`n5 key Ctrl+A`n5 text $text`n5 key Return`n"
}

# A glTF made of boxes (min x y z, max x y z), everything in one file.
function Write-Model([string]$Path, [double[][]]$Boxes) {
    $points = [Collections.Generic.List[float]]::new()
    $normals = [Collections.Generic.List[float]]::new()
    $indices = [Collections.Generic.List[uint32]]::new()
    foreach ($box in $Boxes) {
        foreach ($axis in 0..2) {
            foreach ($side in 0, 1) {
                $u = ($axis + 1) % 3; $v = ($axis + 2) % 3
                $start = $points.Count / 3
                foreach ($corner in @(0, 0), @(1, 0), @(1, 1), @(0, 1)) {
                    $point = [float[]]::new(3)
                    $point[$axis] = $box[$axis + 3 * $side]
                    $point[$u] = $box[$u + 3 * $corner[0]]
                    $point[$v] = $box[$v + 3 * $corner[1]]
                    $points.AddRange($point)
                    $normal = [float[]]::new(3)
                    $normal[$axis] = 2 * $side - 1
                    $normals.AddRange($normal)
                }
                $order = if ($side) { 0, 1, 2, 0, 2, 3 } else { 0, 2, 1, 0, 3, 2 }
                $order | ForEach-Object { $indices.Add([uint32]($start + $_)) }
            }
        }
    }
    $bytes = [Collections.Generic.List[byte]]::new()
    $points + $normals | ForEach-Object { $bytes.AddRange([BitConverter]::GetBytes([float]$_)) }
    $indices | ForEach-Object { $bytes.AddRange([BitConverter]::GetBytes($_)) }
    $count = $points.Count / 3
    $low = 0..2 | ForEach-Object { $axis = $_; ($Boxes | ForEach-Object { $_[$axis] } | Measure-Object -Minimum).Minimum }
    $high = 0..2 | ForEach-Object { $axis = $_; ($Boxes | ForEach-Object { $_[$axis + 3] } | Measure-Object -Maximum).Maximum }
    $size = $points.Count * 4
    [ordered]@{
        asset = @{ version = '2.0' }
        scene = 0
        scenes = @(@{ nodes = @(0) })
        nodes = @(@{ mesh = 0 })
        meshes = @(@{ primitives = @(@{ attributes = @{ POSITION = 0; NORMAL = 1 }; indices = 2 }) })
        accessors = @(
            @{ bufferView = 0; componentType = 5126; count = $count; type = 'VEC3'; min = @($low); max = @($high) },
            @{ bufferView = 1; componentType = 5126; count = $count; type = 'VEC3' },
            @{ bufferView = 2; componentType = 5125; count = $indices.Count; type = 'SCALAR' })
        bufferViews = @(@{ buffer = 0; byteOffset = 0; byteLength = $size }, @{ buffer = 0; byteOffset = $size; byteLength = $size }, @{ buffer = 0; byteOffset = 2 * $size; byteLength = $indices.Count * 4 })
        buffers = @(@{ byteLength = $bytes.Count; uri = 'data:application/octet-stream;base64,' + [Convert]::ToBase64String($bytes.ToArray()) })
    } | ConvertTo-Json -Depth 8 | Set-Content -Path $Path -Encoding utf8NoBOM
}

$empty = @('--game', 'empty', '--content', $content, '--size', '1600x900')
$scene = Join-Path $content 'scenes/hall.scene'
$prefab = Join-Path $content 'prefabs/room.prefab'

# 1. The way of the author: new scene to saved scene, without code or text.
if ('build' -like $Only) {
    $log = Invoke-Scenario 'build' @"
1.5s shot  01-start.png
0    click scenes.new
0.5s text  hall
0.3s click name.ok
1s   shot  02-new.png
$(Drop 'item:room' 'viewport@0,80')
1s   shot  03-room.png
0    key   Ctrl+Z
0.5s shot  04-undone.png
0    key   Ctrl+Y
0.5s rclick row.room
0.5s shot  05-menu.png
0    click object.prefab
0.5s shot  06-prefab-name.png
0    click name.ok
$(Drop 'item:point_light' 'viewport@-60,60')
$(Drop 'item:box' 'viewport@-250,140')
0.5s click row.box
0.3s shot  07-box.png
0.3s press handle.x
5    move  handle.x@30,8
5    move  handle.x@80,24
5    release handle.x@80,24
0.5s key   Ctrl+D
0.3s click viewport.scale
0.5s shot  08-scale.png
0.3s click viewport.move
0.3s move  viewport@0,-200
7s   alloc 60
1.5s key   Ctrl+S
0.5s shot  09-saved.png
0    click play.toggle
1.5s shot  10-playing.png
0    alloc 60
1.5s click play.pause
0.5s click play.step
0.5s shot  11-paused.png
0.3s press handle.x
5    move  handle.x@30,8
5    move  handle.x@90,26
5    release handle.x@90,26
0.5s shot  12-edited-in-play.png
0    click play.toggle
0.5s shot  13-keep.png
0    click keep.none
7s   shot  14-stopped.png
0.5s quit  now
"@ $empty
    Test-NoAllocation $log 2 'build'
    Test-That ((Test-Path $scene) -and (Test-Path $prefab)) 'build: wrote the scene and the prefab'
    $text = Read-Text $scene
    Test-That ($text -match '(?m)^entity\.box\.transform\.position = .* @tuned$') 'build: the place a person gave an object is marked @tuned'
    Test-That ($text -match '(?m)^entity\.room\.prefab = prefab\.room') 'build: the room is an instance of its prefab'
    Test-That ((Get-Difference (Join-Path $Out 'build/09-saved.png') (Join-Path $Out 'build/14-stopped.png')) -lt 1) 'build: after play the picture is the one before'
}

# 2. Opened again (without --scene: the editor remembers the last one) it is the same scene, and saving it changes nothing.
if ('reopen' -like $Only -and (Test-Path $scene)) {
    Copy-Item -Recurse (Join-Path $Out 'build/editor') (Join-Path $Out 'reopen/editor')
    $before = (Get-FileHash $scene).Hash, (Get-FileHash $prefab).Hash
    Invoke-Scenario 'reopen' @"
1s   click viewport.scale
0.3s click viewport.move
8s   shot  01-reopened.png
0    click viewport@-250,140
0.5s key   Ctrl+S
1s   shot  02-saved.png
0    quit  now
"@ $empty | Out-Null
    Test-That (((Get-FileHash $scene).Hash, (Get-FileHash $prefab).Hash -join ' ') -eq ($before -join ' ')) 'reopen: saving without a change leaves the text as it was'
    $difference = Get-Difference (Join-Path $Out 'build/09-saved.png') (Join-Path $Out 'reopen/01-reopened.png')
    Test-That ($difference -lt 3) "reopen: the picture is the same (mean difference $($difference.ToString('F2')) of 255)"
}

# The decor library: opened from the menu, a model dragged into the view, nothing allocated while it lies open.
$decorModel = 'assets/decor/models/rubble/rubble_c.glb'
if ('decor' -like $Only -and -not (Test-Path (Join-Path $root $decorModel))) {
    Write-Host "verify-editor: decor skipped ($decorModel is not in this checkout: a copy of the engine without the decor library)"
}
elseif ('decor' -like $Only) {
    $item = "decor.$decorModel"
    $log = Invoke-Scenario 'decor' @"
1s   click scenes.new
0.5s text  decor
0.3s click name.ok
0.5s click menu.window
0.3s click window.decor
0.3s click menu.window
0.3s click window.decor
0.5s click decor.folder.rubble
0.5s move  $item
5    press $item
5    move  viewport@0,0
5    move  viewport@0,80
10   release viewport@0,80
1.5s alloc 60
1s   shot  01-library.png
0    key   Ctrl+S
0.5s quit  now
"@ @('--game', 'empty', '--content', "$Out/content-decor", '--size', '1600x900')
    Test-NoAllocation $log 1 'decor'
    Test-That ((Get-Content (Join-Path $Out 'content-decor/scenes/decor.scene') -Raw) -match 'model\.source = assets/decor/models/rubble/rubble_c\.glb') 'decor: the model dragged from the library is in the scene'
}

# 3. Prefabs: edited alone (breadcrumbs), renamed, a part removed and an override taken back in one instance.
if ('prefab' -like $Only) {
    $folder = Join-Path $Out 'content-prefab'
    $log = Invoke-Scenario 'prefab' @"
1s   click scenes.new
0.5s text  two
0.3s click name.ok
$(Drop 'item:room' 'viewport@0,80')
0.5s rclick row.room
0.5s click object.prefab
0.5s click name.ok
1s   key   Ctrl+D
0.5s click inspector.prefab.open
1s   shot  01-prefab-alone.png
0    click row.ceiling
0.3s key   Delete
0.5s shot  02-without-ceiling.png
0    click crumbs.0
1s   shot  03-both-follow.png
0    key   Ctrl+S
$(Find-Asset 'room.prefab')
0.3s rclick asset.$asset/content-prefab/prefabs/room.prefab
0.5s click asset.rename
0.5s text  shed
0.3s click name.ok
0.5s shot  04-renamed.png
0    key   Ctrl+S
1s   quit  now
"@ @('--game', 'empty', '--content', $folder, '--size', '1600x900')
    $text = Read-Text (Join-Path $folder 'scenes/two.scene')
    Test-That ((Test-Path (Join-Path $folder 'prefabs/shed.prefab')) -and -not (Test-Path (Join-Path $folder 'prefabs/room.prefab')) -and ([regex]::Matches($text, 'prefab = prefab\.shed').Count -eq 2)) 'prefab: renaming changed the file and both instances'
    $text = Read-Text (Join-Path $folder 'prefabs/shed.prefab')
    Test-That ($text.Length -gt 0 -and $text -notmatch 'ceiling') 'prefab: the part removed in the prefab is gone from its text'
}

# 4. The file changes on disk while it is open and unsaved: what does not collide is merged, the rest is asked.
if ('external' -like $Only) {
    $folder = Join-Path $Out 'content-external'
    New-Item -ItemType Directory -Force (Join-Path $folder 'scenes') | Out-Null
    $file = Join-Path $folder 'scenes/shared.scene'
    $place = 'transform.rotation = 0 0 0', 'transform.scale = 1 1 1'
    $lines = foreach ($box in @(@{ Name = 'left'; X = -1.5 }, @{ Name = 'right'; X = 1.5 })) {
        "entity.$($box.Name).transform.position = $($box.X) 0.5 0"
        $place | ForEach-Object { "entity.$($box.Name).$_" }
        "entity.$($box.Name).box.material = default"
        "entity.$($box.Name).box.size = 1 1 1"
        ''
    }
    Set-Content -Path $file -Value $lines -Encoding utf8NoBOM
    $marker = Join-Path $Out 'external/01-mine.png'
    $job = Start-ThreadJob {
        while (-not (Test-Path $using:marker)) { Start-Sleep -Milliseconds 100 }
        Start-Sleep -Milliseconds 300
        $text = [IO.File]::ReadAllText($using:file)
        $text = $text.Replace('entity.left.transform.position = -1.5 0.5 0', 'entity.left.transform.position = -3 0.5 0')
        [IO.File]::WriteAllText($using:file, $text.Replace('entity.right.box.size = 1 1 1', 'entity.right.box.size = 1 3 1'))
    }
    try {
        Invoke-Scenario 'external' @"
1.5s click row.left
0.3s press handle.y
5    move  handle.y@0,-20
5    move  handle.y@0,-60
5    release handle.y@0,-60
0.5s shot  01-mine.png
3s   shot  02-asked.png
0    click conflicts.mine
1s   shot  03-merged.png
0    key   Ctrl+S
1s   quit  now
"@ @('--game', 'empty', '--content', $folder, '--scene', $file, '--size', '1600x900') | Out-Null
    }
    finally { Stop-Job $job; Remove-Job $job -Force }
    $text = Read-Text $file
    Test-That ($text -match 'entity\.right\.box\.size = 1 3 1' -and $text -match 'entity\.left\.transform\.position = -1\.5 \S+ 0 @tuned') 'external: the other change was taken, the colliding one is mine'
}

# 5. Sound zones and the example extensions, on a 150 % display and in a narrow window.
foreach ($case in @(@{ Name = 'parts-150'; Scale = 1.5; Size = '1920x1080' }, @{ Name = 'parts-narrow'; Scale = 1.0; Size = '1024x640' })) {
    if ($case.Name -notlike $Only) { continue }
    $log = Invoke-Scenario $case.Name @"
0    scale $($case.Scale)
1s   click scenes.new
0.5s text  parts
0.3s click name.ok
$(Drop 'item:room' 'viewport@0,40')
$(Find-Asset '混响')
$(Drop 'item:reverb_zone' 'viewport@-40,60')
0.5s shot  01-reverb.png
$(Find-Asset '回声')
$(Drop 'item:echo_zone' 'viewport@40,60')
1.5s shot  02-echo.png
0    hold  Alt
0.3s click viewport@20,60
0.3s move  viewport.listener
0.8s shot  03-listener.png
0    hold  none
0.3s click menu.工具
0.5s click menu.在这里贴便签
0.5s click menu.window
0.3s click window.notes
0.5s shot  04-note.png
0    move  viewport@0,-100
7s   alloc 60
1.5s quit  now
"@ @('--game', 'empty', '--content', (Join-Path $Out "content-$($case.Name)"), '--size', $case.Size)
    Test-NoAllocation $log 1 $case.Name
}

# 6. A scene whose model is gone still opens; Esc takes a drag back for good; a stretched box grows on the dragged side only.
if ('repair' -like $Only) {
    $folder = Join-Path $Out 'content-repair'
    New-Item -ItemType Directory -Force (Join-Path $folder 'scenes') | Out-Null
    $file = Join-Path $folder 'scenes/repair.scene'
    Set-Content -Path $file -Encoding utf8NoBOM -Value @"
entity.block.transform.position = 0 1 0
entity.block.transform.rotation = 0 0 0
entity.block.transform.scale = 2 2 2
entity.block.box.material = default
entity.block.box.size = 1 1 1

entity.lost.transform.position = 2 0 0
entity.lost.transform.rotation = 0 0 0
entity.lost.transform.scale = 1 1 1
entity.lost.model.cameras = 0
entity.lost.model.lights = 0
entity.lost.model.source = gone/nowhere.glb
"@
    Invoke-Scenario 'repair' @"
1.5s shot  01-opened.png
0    click row.block
0.3s press handle.y
5    move  handle.y@0,-20
5    move  handle.y@0,-60
5    key   Escape
5    move  handle.y@0,-90
5    release handle.y@0,-90
0.5s shot  02-cancelled.png
0    click viewport.scale
0.5s shot  03-faces.png
0    move  face.x+
5    press face.x+
5    move  face.x+@20,0
5    move  face.x+@70,0
5    release face.x+@70,0
0.5s shot  04-wider.png
0    key   Ctrl+S
1s   quit  now
"@ @('--game', 'empty', '--content', $folder, '--scene', $file, '--size', '1600x900') | Out-Null
    $text = Read-Text $file
    $place = [regex]::Match($text, 'entity\.block\.transform\.position = (\S+) (\S+) ')
    $size = [regex]::Match($text, 'entity\.block\.box\.size = (\S+) ')
    Test-That ($place.Success -and $place.Groups[2].Value -eq '1') 'repair: Esc put the object back and the rest of the drag did nothing'
    Test-That ($size.Success -and [double]$size.Groups[1].Value -gt 1 -and [Math]::Abs([double]$place.Groups[1].Value - [double]$size.Groups[1].Value + 1) -lt 0.01) "repair: the face dragged of a box scaled by 2 moved, the opposite one stayed (x $($place.Groups[1].Value), size $($size.Groups[1].Value))"
    Test-That ($text -match 'gone/nowhere\.glb') 'repair: the missing model is still in the text'
}

# 7. A scene with a creature: it only exists in play mode.
if ('creature' -like $Only) {
    Invoke-Scenario 'creature' @"
2s   shot  01-edit.png
0    click play.toggle
2s   shot  02-play.png
0    click play.pause
0.5s shot  03-paused.png
0    click play.step
0.3s click play.toggle
1s   shot  04-stopped.png
0    quit  now
"@ @('--game', 'proto', '--scene', (Join-Path $root 'games/Proto/assets/scenes/lizard_field.scene'), '--size', '1600x900') | Out-Null
}

# 8. The acceptance of the MVP (docs/引擎MVP开工问题.md E1; making the pause menu is in verify-ui-editor.ps1): a world of two rooms from models, with
#    lights, particles, a sound source, a creature and the player; played through both rooms; saved, closed, opened again.
$worldFolder = Join-Path $Out 'content-world'
$worldFile = Join-Path $worldFolder 'worlds/twin_rooms/twin_rooms.world'
if ('world' -like $Only) {
    # What a person would bring along: a floor, a wall and a wall with a door, as glTF.
    $models = Join-Path $worldFolder 'models'
    New-Item -ItemType Directory -Force $models | Out-Null
    Write-Model (Join-Path $models 'floor.gltf') @(, @(-8, -0.2, -8, 8, 0, 8))
    Write-Model (Join-Path $models 'wall.gltf') @(, @(-8, 0, -0.1, 8, 3, 0.1))
    Write-Model (Join-Path $models 'door_wall.gltf') @(@(-8, 0, -0.1, -1.5, 3, 0.1), @(1.5, 0, -0.1, 8, 3, 0.1), @(-1.5, 2.4, -0.1, 1.5, 3, 0.1))
    $model = "$asset/content-world/models"
    $log = Invoke-Scenario 'world' @"
1.5s click scenes.new_world
0.5s text  twin_rooms
0.3s click name.ok
1.5s shot  01-new-world.png
$(Find-Asset 'content-world')
$(Drop "$model/floor.gltf" 'viewport@0,60')
$(Set-Place 0 0 0)
$(Drop "$model/wall.gltf" 'viewport@0,60')
$(Set-Place 0 0 -7.9)
0.5s key   Ctrl+D
$(Set-Place 0 0 7.9)
0.5s key   Ctrl+D
$(Set-Place -7.9 0 0 90)
$(Drop "$model/door_wall.gltf" 'viewport@0,60')
$(Set-Place 7.9 0 0 90)
1s   shot  02-first-room.png
0    click 100,45
0.5s click regions.add
0.5s text  room_2
0.3s click name.ok
0.7s click regions.connect
0.4s click connect.room_1
0.5s shot  03-second-region.png
0    click 35,45
0.5s click row.floor
0.5s key   Ctrl+D
$(Set-Place 16 0 0)
0.5s click row.wall
0.5s key   Ctrl+D
$(Set-Place 16 0 -7.9)
0.5s key   Ctrl+D
$(Set-Place 16 0 7.9)
0.5s key   Ctrl+D
$(Set-Place 23.9 0 0 90)
1s   shot  04-second-room.png
$(Find-Asset '点光')
$(Drop 'item:point_light' 'viewport@0,60')
$(Set-Place 0 2.6 0)
0.5s key   Ctrl+D
$(Set-Place 16 2.6 0)
$(Find-Asset 'rain')
$(Drop 'testbed/assets/particles/rain.particle' 'viewport@0,60')
$(Set-Place 10 2.6 -2.5)
$(Set-Number 'rate' 0 400)
$(Find-Asset 'demo_noise')
$(Drop 'testbed/assets/audio/sounds/demo_noise.sound' 'viewport@0,60')
$(Set-Place 20 1 -4)
$(Find-Asset '混响')
$(Drop 'item:reverb_zone' 'viewport@0,60')
$(Set-Place 16 1.5 0)
$(Find-Asset '玩家')
$(Drop 'item:player' 'viewport@0,60')
$(Set-Place 2 0 0 -90)
$(Find-Asset '漫步')
$(Drop 'item:wanderer' 'viewport@0,60')
$(Set-Place 4 0 -3)
1s   shot  05-all-placed.png
0.3s move  viewport@0,-200
0.5s alloc 60
1.5s key   Ctrl+S
0.5s shot  06-saved.png
0    click play.toggle
0.3s move  viewport@0,-200
1.5s shot  07-playing.png
# East, to the door: the camera of a new world looks 37 degrees to the west of north.
0    pad   left_stick 0.8,-0.6
6s   shot  08-at-the-door.png
9s   shot  09-second-room.png
0    pad   left_stick 0,0
# The game's own pause menu, in the picture: start opens it, the mouse goes to the settings, Esc goes back and closes.
0.3s pad   start 1
5    pad   start 0
0.3s expect pause
0.3s shot  09a-pause-menu.png
0    click menu.settings
0.3s expect settings
0.3s shot  09b-settings.png
0    key   Escape
0.3s expect pause
0    key   Escape
0.3s expect none
0.5s alloc 60
1.5s click assets.search
$(Find-Asset '盒子')
$(Drop 'item:box' 'viewport@-250,100')
1s   shot  10-edited-in-play.png
# "退出游戏" in the menu stops the game as the stop button does.
0    key   Escape
0.3s expect pause
0    click menu.quit
0.5s shot  11-keep.png
0    click keep.none
1s   shot  12-stopped.png
0    click row.floor_2
0.3s key   F
0.3s move  viewport@0,-200
1s   shot  13-from-above.png
0.5s quit  now
"@ @('--game', 'empty', '--content', $worldFolder, '--size', '1600x900')
    Test-NoAllocation $log 2 'world'
    $first = Read-Text (Join-Path $worldFolder 'worlds/twin_rooms/room_1.scene')
    $second = Read-Text (Join-Path $worldFolder 'worlds/twin_rooms/room_2.scene')
    Test-That ((Test-Path $worldFile) -and (Read-Text $worldFile) -match '(?m)^passage\.') 'world: wrote the world with a passage'
    Test-That (([regex]::Matches($first, 'model\.source = ').Count -eq 5) -and ([regex]::Matches($second, 'model\.source = ').Count -eq 4)) 'world: every object is in the file of the room it stands in'
    Test-That ($first -match '(?m)^entity\.player\.player\.' -and $second -match '\.emitter\.type = ' -and $second -match '\.sound_source\.sound = ') 'world: player, particles and sound source are in the text'
    $walked = $log | Select-String -Pattern 'play: .*player at \((\S+), (\S+), (\S+)\)' | Select-Object -Last 1
    Test-That ($walked -and [double]$walked.Matches[0].Groups[1].Value -gt 9) "world: the player walked into the second room$(if ($walked) { " (x $($walked.Matches[0].Groups[1].Value))" })"
    Test-That ([bool]($log | Select-String -Pattern 'the simulation waited 0 time')) 'world: the second room was there in time'
    Test-That ((Get-Difference (Join-Path $Out 'world/06-saved.png') (Join-Path $Out 'world/12-stopped.png')) -lt 1) 'world: after play the picture is the one before'
}
if ('world-reopen' -like $Only -and (Test-Path $worldFile)) {
    New-Item -ItemType Directory -Force (Join-Path $Out 'world-reopen') | Out-Null
    Copy-Item -Recurse (Join-Path $Out 'world/editor') (Join-Path $Out 'world-reopen/editor')
    $files = Get-ChildItem (Split-Path $worldFile)
    $before = ($files | Get-FileHash).Hash -join ' '
    Invoke-Scenario 'world-reopen' @"
3s   click row.floor_2
0.3s key   F
0.3s move  viewport@0,-200
1s   shot  01-reopened.png
0    key   Ctrl+S
1s   quit  now
"@ @('--game', 'empty', '--content', $worldFolder, '--size', '1600x900') | Out-Null
    Test-That ((($files | Get-FileHash).Hash -join ' ') -eq $before) 'world-reopen: saving without a change leaves every file as it was'
    $difference = Get-Difference (Join-Path $Out 'world/13-from-above.png') (Join-Path $Out 'world-reopen/01-reopened.png')
    Test-That ($difference -lt 3) "world-reopen: the picture is the same (mean difference $($difference.ToString('F2')) of 255)"
}

# 9. Somebody uses the mouse while a script runs: the wheel over the picture must not move the camera, or pictures taken
#    before and after something differ now and then.
if ('real-mouse' -like $Only) {
    $first = Join-Path $Out 'real-mouse/01-before.png'
    $wheel = Start-ThreadJob -ArgumentList $first, $Exe {
        param($First, $Exe)
        Add-Type -Namespace Win32 -Name Messages -MemberDefinition '[DllImport("user32.dll")] public static extern bool PostMessageW(System.IntPtr window, uint message, System.IntPtr wParam, System.IntPtr lParam);'
        $deadline = (Get-Date).AddMinutes(1)
        while (-not (Test-Path $First) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 50 }
        Start-Sleep -Milliseconds 300
        $window = (Get-Process ZTestbed -ErrorAction SilentlyContinue | Where-Object Path -eq $Exe | Select-Object -First 1).MainWindowHandle
        # WM_MOUSEWHEEL, one notch each.
        if ($window) { 1..3 | ForEach-Object { [Win32.Messages]::PostMessageW($window, 0x020A, [IntPtr](120 -shl 16), [IntPtr]((400 -shl 16) -bor 600)); Start-Sleep -Milliseconds 100 } }
    }
    $null = Invoke-Scenario 'real-mouse' @"
2s   move  viewport@0,0
1s   shot  01-before.png
3s   shot  02-after.png
0.5s quit  now
"@ (@('--game', 'empty', '--content', (Join-Path $Out 'content-real-mouse'), '--size', '1600x900') + @('--scene', 'testbed/assets/worlds/three_rooms/three_rooms.world'))
    $posted = @($wheel | Receive-Job -Wait -AutoRemoveJob)
    Test-That ($posted.Count -eq 3 -and $posted -notcontains $false) 'real-mouse: the wheel was turned over the window'
    Test-That ((Get-Difference $first (Join-Path $Out 'real-mouse/02-after.png')) -lt 0.1) 'real-mouse: the picture stayed'
}

# 9b. How damp a region is by itself, set in the region panel, and the windows of the rain map, the moisture field and the probes in 流式格子.
if ('damp' -like $Only) {
    $dampFolder = Join-Path $Out 'content-damp'
    New-Item -ItemType Directory -Force (Join-Path $dampFolder 'worlds') | Out-Null
    Copy-Item -Recurse 'testbed/assets/worlds/rain_house' (Join-Path $dampFolder 'worlds/rain_house')
    Copy-Item -Recurse 'testbed/assets/palettes', 'testbed/assets/particles' $dampFolder
    $null = Invoke-Scenario 'damp' @"
2s   click 100,45
0.5s click region.upper
0.5s shot  01-default.png
0    click regions.moisture
0.5s hold  Ctrl
5    click regions.moisture_base
10   hold  none
5    key   Ctrl+A
5    text  0.9
5    key   Return
0.5s shot  02-own.png
0    key   Ctrl+S
1s   click play.toggle
0.5s click toolbar.stream
0.2s shot  03-baking.png
9s   shot  03-windows.png
0    click play.toggle
1s   click regions.moisture
0.5s shot  04-default-again.png
0    key   Ctrl+Z
0.5s quit  now
"@ @('--game', 'empty', '--content', $dampFolder, '--scene', (Join-Path $dampFolder 'worlds/rain_house/rain_house.world'), '--size', '1600x900')
    $upper = Read-Text (Join-Path $dampFolder 'worlds/rain_house/upper.scene')
    Test-That ($upper -match '(?m)^entity\.upper\.region_moisture\.base = 0\.9\b') 'damp: the moisture of the region is in its file'
    Test-That ($upper -match '(?m)^entity\.upper\.region_moisture\.height = 0 10 1 0\.8\b') 'damp: its height ramp starts as that of the world'
}

# 10. An extension added while the editor runs under dotnet watch is there without a restart (builds first, about a minute).
if ('hotreload' -like $Only) {
    $dir = Join-Path $Out 'hotreload'
    New-Item -ItemType Directory -Force $dir | Out-Null
    $source = Join-Path $root 'games/Empty.Editor/Notes.cs'
    $original = [IO.File]::ReadAllText($source)
    $anchor = '    internal static string Place('
    if (-not $original.Contains($anchor)) { throw 'Notes.cs no longer contains the line this check edits' }
    $steps = Join-Path $dir 'steps.uiscript'
    Set-Content -Path $steps -Encoding utf8NoBOM -Value @"
2s   click scenes.new
0.5s text  watched
0.3s click name.ok
1s   shot  01-before.png
25s  click menu.工具
0.5s shot  02-menu.png
0    click menu.热重载的菜单
1s   shot  03-clicked.png
0    quit  now
"@
    $env:ZTESTBED_UI_SCRIPT = $steps
    $arguments = @('-NoProfile', '-File', "`"$(Join-Path $PSScriptRoot 'editor.ps1')`"", '--watch', '--no-audio', $visibility, '--game', 'empty', '--content', "`"$(Join-Path $Out 'content-hotreload')`"", '--out', "`"$dir`"")
    try { $launcher = Start-Process -FilePath 'pwsh' -ArgumentList $arguments -RedirectStandardOutput (Join-Path $dir 'run.log') -PassThru -NoNewWindow }
    finally { Remove-Item Env:ZTESTBED_UI_SCRIPT }
    try {
        $deadline = (Get-Date).AddMinutes(5)
        while (-not (Test-Path (Join-Path $dir '01-before.png')) -and -not $launcher.HasExited -and (Get-Date) -lt $deadline -and -not (Select-String -Quiet -Path (Join-Path $dir 'run.log') -Pattern 'Exited with error code')) { Start-Sleep -Milliseconds 200 }
        $added = "    [MenuItem(`"工具/热重载的菜单`")]`r`n    public static void Reloaded(EditorContext editor) => editor.Say(`"热重载后的扩展在运行`");`r`n`r`n"
        [IO.File]::WriteAllText($source, $original.Replace($anchor, $added + $anchor))
        [void]$launcher.WaitForExit(120000)
    }
    finally {
        [IO.File]::WriteAllText($source, $original)
        if (-not $launcher.HasExited) { $launcher.Kill($true) }
    }
    Write-Host 'verify-editor: hotreload'
    $log = @(Get-Content (Join-Path $dir 'run.log'))
    Test-That ((Test-Path (Join-Path $dir '03-clicked.png')) -and -not ($log | Select-String -SimpleMatch 'error: ui-script')) 'hotreload: a menu item added while the editor runs appears and works'
}

if ($script:failed -gt 0) { Write-Host "verify-editor: FAILED ($($script:failed) check(s)); logs and screenshots in $Out"; exit 1 }
Write-Host "verify-editor: pass -> $Out (look at the screenshots: clipping, overflow, crowding and Chinese text need eyes)"
exit 0
