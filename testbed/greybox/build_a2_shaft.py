"""A2 shaft greybox: builds the scene, saves a2_shaft.blend (next to this script) and renders 4 views,
plus control maps per camera: <view>_depth.png (log depth, near white / far and sky black,
normalized per view) and <view>_line.png (black depth/normal edges on white).
Run: pwsh tools/regen-assets.ps1 greybox -Write   (or: <blender> -b --factory-startup --python build_a2_shaft.py [-- --control-only])
--control-only skips the beauty renders and only writes the control maps.
--no-render only builds and saves a2_shaft.blend (then run tools/export-greybox.ps1 for the engine .glb).
Layer 1 base textures (testbed/greybox/textures, made by testbed/dressing/gen_base.py): every architectural group gets
UV0 here, either a box projection at 2 m per texture tile (walls, floors, slab tops) or a strip of the trim sheet
(pilasters, rails, frames, slab edges, louvers; table TRIM_STRIPS). Faces are cut into cells of at most CELL metres so
the per-vertex attribute _CAVITY (geometry-scale crevice amount, 0 = open .. 1 = deep corner, ray-cast AO) has the
resolution the engine's layer 2 grime mask needs; the engine never puts it into the lighting AO.
Detail groups, all generated here with a seed per feature (random.Random('a2:<feature>')):
  textured like the walls (uv + _CAVITY): ledge_blocks (stones sticking out of the walls), hole_frames (rims of the
  hollow_squares), rim_chunks (broken edge of the roof hole);
  untextured (no uv, no _CAVITY): lantern, door_parts, bands, pipes, pipe_parts, cables, chains, rebar, moss_caps (moss
  on rails, slab edges, ledge blocks), rags_cloth (rags on the rails), and the emissive silhouettes seen through the
  roof hole from k1: far_tower, far_ring, far_stacks, far_blocks.
Deterministic; always starts from an empty scene."""
import bpy
import bmesh
import math
import os
import random
import sys
import numpy as np
from mathutils import Matrix, Vector, noise

ARGS = sys.argv[sys.argv.index('--') + 1:] if '--' in sys.argv else []
CONTROL_ONLY = '--control-only' in ARGS
NO_RENDER = '--no-render' in ARGS

OUT = os.path.dirname(os.path.abspath(__file__))
RENDERS = os.path.join(OUT, "renders")

# ---- tunables (adjusted during verification) ----
EXPOSURE = 1.0       # k1, k2, k4
EXPOSURE_K3 = 0.0
SUN_STRENGTH = 6.0
INNER_DENSITY = 0.015
OUTER_DENSITY = 0.004
LOUVER_DEG = 40.0
RENDER_SAMPLES = 96
VOL_TILE = '2'
VOL_SAMPLES = 128

XM, YM, ZH = 25.0, 30.0, 20.0  # interior X size, Y size, wall height

# ---- layer 1 base textures ----
TEXTURES = ARGS[ARGS.index('--textures') + 1] if '--textures' in ARGS else os.path.join(OUT, "textures")
TILE_M = 2.0          # metres per texture repeat (box projection and trim length)
CELL = 1.0            # max face cell size in metres (resolution of the _CAVITY vertex attribute)
CAVITY_RAYS = 16
CAVITY_RANGE = 0.7    # metres
CAVITY_GAIN = 1.4
# thin or stacked parts: their 1 m vertex cells and embedded corners would read as one big crevice, so they stay open
CAVITY_SKIP = ('moss_caps', 'railings', 'stair_edges', 'stairs', 'hollow_squares', 'louver', 'door_frames', 'corridor_end',
               'hole_frames')
# trim sheet strips (testbed/dressing/gen_base.py): 8 strips of 256 px in a 2048 px sheet, v measured from the top
TRIM_STRIPS = {'pilaster': 0, 'slab_edge': 1, 'rail': 2, 'door_frame': 3, 'stair_nosing': 4, 'bevel': 5, 'panel': 6,
               'plain': 7}
TRIM_COUNT = 8
TRIM_PAD = 3.0 / 256.0
# material -> texture set; FloorEdge shares the Floor palette row but uses the trim sheet
TEXTURE_SET = {'Moss': 'moss', 'WallDark': 'wall', 'Floor': 'floor', 'Trough': 'floor', 'CeramicWhite': 'trim', 'FloorEdge': 'trim'}
# group -> uv policy: 'box', ('trim', strip) or ('slab', strip) (horizontal faces box, the others trim + FloorEdge)
UV_POLICY = {'moss_caps': 'box', 'floor': 'box', 'trough': 'box', 'roof': 'box', 'walkways': ('slab', 'slab_edge'), 'brackets': 'box',
             'railings': ('trim', 'rail'), 'pilasters': ('trim', 'pilaster'), 'stairs': ('slab', 'slab_edge'),
             'stair_edges': ('trim', 'stair_nosing'), 'door_frames': ('trim', 'door_frame'), 'door_dark': 'box',
             'corridor_walls': 'box', 'corridor_floor': ('slab', 'slab_edge'), 'corridor_end': ('trim', 'panel'),
             'hollow_squares': 'box', 'louver': ('trim', 'panel'), 'wall': 'box',
             'ledge_blocks': 'box', 'hole_frames': 'box', 'rim_chunks': 'box'}


def uv_policy(name):
    for key, policy in UV_POLICY.items():
        if name == key or name.startswith(key):
            return policy
    return None

# ------------------------------------------------------------------ reset
for coll in (bpy.data.objects, bpy.data.meshes, bpy.data.materials, bpy.data.lights,
             bpy.data.cameras, bpy.data.worlds):
    for item in list(coll):
        coll.remove(item)
scene = bpy.context.scene
col = scene.collection


def lin(c):
    return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4


def hexcol(h):
    h = h.lstrip('#')
    r, g, b = (int(h[i:i + 2], 16) / 255.0 for i in (0, 2, 4))
    return (lin(r), lin(g), lin(b), 1.0)


# ------------------------------------------------------------------ materials
def mat_principled(name, hexc, rough=0.9):
    m = bpy.data.materials.new(name)
    m.use_nodes = True
    nt = m.node_tree
    bsdf = next((n for n in nt.nodes if n.type == 'BSDF_PRINCIPLED'), None)
    if bsdf is None:
        bsdf = nt.nodes.new('ShaderNodeBsdfPrincipled')
        out = next(n for n in nt.nodes if n.type == 'OUTPUT_MATERIAL')
        nt.links.new(bsdf.outputs['BSDF'], out.inputs['Surface'])
    bsdf.inputs['Base Color'].default_value = hexcol(hexc)
    bsdf.inputs['Roughness'].default_value = rough
    return m, bsdf


def mat_emission(name, hexc, strength):
    m = bpy.data.materials.new(name)
    m.use_nodes = True
    nt = m.node_tree
    nt.nodes.clear()
    em = nt.nodes.new('ShaderNodeEmission')
    em.inputs['Color'].default_value = hexcol(hexc)
    em.inputs['Strength'].default_value = strength
    out = nt.nodes.new('ShaderNodeOutputMaterial')
    nt.links.new(em.outputs['Emission'], out.inputs['Surface'])
    return m


def mat_volume(name, density):
    m = bpy.data.materials.new(name)
    m.use_nodes = True
    nt = m.node_tree
    nt.nodes.clear()
    pv = nt.nodes.new('ShaderNodeVolumePrincipled')
    pv.inputs['Color'].default_value = (1, 1, 1, 1)
    pv.inputs['Density'].default_value = density
    pv.inputs['Anisotropy'].default_value = 0.6
    out = nt.nodes.new('ShaderNodeOutputMaterial')
    nt.links.new(pv.outputs['Volume'], out.inputs['Volume'])
    return m


MAT = {}
MAT['WallDark'], _ = mat_principled('WallDark', '#202528')
MAT['Ceramic'], _ = mat_principled('CeramicWhite', '#D8D5C4')
MAT['Floor'], _ = mat_principled('Floor', '#3A3D3E')
MAT['FloorEdge'], _ = mat_principled('FloorEdge', '#3A3D3E')
MAT['Trough'], _ = mat_principled('Trough', '#0E0F10')
MAT['Metal'], _ = mat_principled('Metal', '#3B3731')
MAT['LampFrame'] = mat_emission('LampFrame', '#15110E', 1.0)
MAT['Cable'], _ = mat_principled('Cable', '#4C3A27')
MAT['Moss'], _ = mat_principled('Moss', '#5C5B3D')
MAT['Cloth'], _ = mat_principled('Cloth', '#8F8676')
_m, _b = mat_principled('LampAmber', '#EAA758')
_b.inputs['Emission Color'].default_value = hexcol('#EAA758')
_b.inputs['Emission Strength'].default_value = 8.0
MAT['Lamp'] = _m
MAT['Sky'] = mat_emission('SkyPlane', '#C9CED2', 3.0)
MAT['SkyFar'] = mat_emission('SkyPlaneFar', '#C9CED2', 2.0)
MAT['FarNear'] = mat_emission('FarNear', '#AFB3B1', 2.0)
MAT['FarMist'] = mat_emission('FarMist', '#BCBFBB', 2.0)
MAT['VolIn'] = mat_volume('VolumeInner', INNER_DENSITY)
MAT['VolOut'] = mat_volume('VolumeOuter', OUTER_DENSITY)


# ------------------------------------------------------------------ mesh builder
class Group:
    def __init__(self, name, mat):
        self.name = name
        self.mat = mat
        self.v = []
        self.f = []
        self.smooth = False   # True: every face is smooth shaded; False: only the sides of tubes are
        self.tube_sides = []

    def obox(self, o, a, b, c):
        """parallelepiped o + i*a + j*b + k*c"""
        i = len(self.v)
        o, a, b, c = Vector(o), Vector(a), Vector(b), Vector(c)
        for k in (0, 1):
            for jj, ii in ((0, 0), (0, 1), (1, 1), (1, 0)):
                self.v.append(tuple(o + ii * a + jj * b + k * c))
        self.f += [(i, i + 3, i + 2, i + 1), (i + 4, i + 5, i + 6, i + 7), (i, i + 1, i + 5, i + 4),
                   (i + 1, i + 2, i + 6, i + 5), (i + 2, i + 3, i + 7, i + 6), (i + 3, i, i + 4, i + 7)]

    def box(self, x0, x1, y0, y1, z0, z1):
        self.obox((x0, y0, z0), (x1 - x0, 0, 0), (0, y1 - y0, 0), (0, 0, z1 - z0))

    def quad(self, p0, p1, p2, p3):
        i = len(self.v)
        self.v += [p0, p1, p2, p3]
        self.f.append((i, i + 1, i + 2, i + 3))

    def tube(self, points, radius, sides=6, closed=False):
        """Round tube along a polyline, frames parallel-transported so it does not twist (closed: planar loops only)."""
        pts = [Vector(p) for p in points]
        n = len(pts)
        steps = [(pts[(i + 1) % n] - pts[i]).normalized() for i in range(n if closed else n - 1)]
        if closed:
            tangents = [(steps[i - 1] + steps[i]).normalized() for i in range(n)]
        else:
            tangents = [steps[0]] + [(steps[i - 1] + steps[i]).normalized() for i in range(1, n - 1)] + [steps[-1]]
        base = len(self.v)
        side = tangents[0].orthogonal().normalized()
        for i, (p, t) in enumerate(zip(pts, tangents)):
            if i:
                side = tangents[i - 1].rotation_difference(t) @ side
                side = (side - t * side.dot(t)).normalized()
            other = t.cross(side)
            for j in range(sides):
                a = 2 * math.pi * j / sides
                self.v.append(tuple(p + (side * math.cos(a) + other * math.sin(a)) * radius))
        first = len(self.f)
        for i in range(n if closed else n - 1):
            r0, r1 = base + i * sides, base + (i + 1) % n * sides
            for j in range(sides):
                k = (j + 1) % sides
                self.f.append((r0 + j, r0 + k, r1 + k, r1 + j))
        self.tube_sides += range(first, len(self.f))
        if not closed:
            self.f.append(tuple(base + j for j in reversed(range(sides))))
            self.f.append(tuple(base + (n - 1) * sides + j for j in range(sides)))

    def build(self, recalc=True, link=True):
        policy = uv_policy(self.name)
        verts, faces, uvs, mats = self.v, self.f, None, None
        if policy is not None:
            verts, faces, uvs, mats = tessellate(self.v, self.f, policy)
        me = bpy.data.meshes.new(self.name)
        me.from_pydata(verts, [], faces)
        me.update()
        if uvs is not None:
            layer = me.uv_layers.new(name='UVMap')
            for poly in me.polygons:
                poly.material_index = mats[poly.index]
                for li in poly.loop_indices:
                    u, v = uvs[me.loops[li].vertex_index]
                    layer.data[li].uv = (u, 1.0 - v)   # glTF v (down) -> Blender v (up)
        if recalc or policy is not None:
            bm = bmesh.new()
            bm.from_mesh(me)
            if policy is not None:   # weld the per-face grids again (closed boxes for the booleans, shared corner cavity)
                bmesh.ops.remove_doubles(bm, verts=bm.verts, dist=1e-4)
            if recalc:
                bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
            bm.to_mesh(me)
            bm.free()
        for i in range(len(me.polygons)) if self.smooth else self.tube_sides:
            me.polygons[i].use_smooth = True
        me.materials.append(self.mat)
        if mats is not None and any(mats):
            me.materials.append(MAT['FloorEdge'])
        ob = bpy.data.objects.new(self.name, me)
        if link:
            col.objects.link(ob)
        return ob


def box_uv(p, n):
    """glTF uv of a box projection at TILE_M per repeat; image up = world up on vertical faces."""
    ax = max(range(3), key=lambda i: abs(n[i]))
    if ax == 2:
        return (p[0] / TILE_M, -p[1] / TILE_M)
    if ax == 0:
        return (p[1] / TILE_M, -p[2] / TILE_M)
    return (p[0] / TILE_M, -p[2] / TILE_M)


def trim_frame(corners, strip):
    """Per-face trim mapping: u along the longer edge in world metres, v across the shorter edge squeezed into the strip
    (v = 0 at the top of a vertical face)."""
    p0, p1, p3 = corners[0], corners[1], corners[3]
    e1, e3 = p1 - p0, p3 - p0
    long_dir, short = (e1, e3) if e1.length >= e3.length else (e3, e1)
    long_dir = long_dir.normalized()
    if long_dir[max(range(3), key=lambda i: abs(long_dir[i]))] < 0:
        long_dir = -long_dir
    short_dir = short.normalized()
    if abs(short_dir.z) > 0.3:
        if short_dir.z > 0:
            short_dir = -short_dir
    elif short_dir[max(range(3), key=lambda i: abs(short_dir[i]))] < 0:
        short_dir = -short_dir
    values = [c.dot(short_dir) for c in corners]
    lo, extent = min(values), max(max(values) - min(values), 1e-6)
    row = TRIM_STRIPS[strip]

    def uv(p):
        local = (p.dot(short_dir) - lo) / extent
        return (p.dot(long_dir) / TILE_M, (row + TRIM_PAD + local * (1 - 2 * TRIM_PAD)) / TRIM_COUNT)
    return uv


def tessellate(verts, faces, policy):
    """Cuts every quad into a grid of cells <= CELL and gives each grid vertex its uv (vertices are not shared between
    faces). Returns verts, faces, uvs (glTF orientation), material slot per face (1 = FloorEdge)."""
    out_v, out_f, out_uv, out_m = [], [], [], []
    for face in faces:
        corners = [Vector(verts[i]) for i in face]
        if len(corners) != 4:
            continue
        n = (corners[1] - corners[0]).cross(corners[3] - corners[0])
        if n.length < 1e-12:
            continue
        n.normalize()
        slot = 0
        if policy == 'box':
            uv = lambda p, n=n: box_uv(p, n)
        elif policy[0] == 'slab' and abs(n.z) > 0.7:
            uv = lambda p, n=n: box_uv(p, n)
        else:
            uv = trim_frame(corners, policy[1])
            slot = 1 if policy[0] == 'slab' else 0
        nu = max(1, math.ceil((corners[1] - corners[0]).length / CELL))
        nv = max(1, math.ceil((corners[3] - corners[0]).length / CELL))
        base = len(out_v)
        for j in range(nv + 1):
            t = j / nv
            a = corners[0].lerp(corners[3], t)
            b = corners[1].lerp(corners[2], t)
            for i in range(nu + 1):
                p = a.lerp(b, i / nu)
                out_v.append(tuple(p))
                out_uv.append(uv(p))
        for j in range(nv):
            for i in range(nu):
                k = base + j * (nu + 1) + i
                out_f.append((k, k + 1, k + nu + 2, k + nu + 1))
                out_m.append(slot)
    return out_v, out_f, out_uv, out_m


GROUPS = {}


def grp(name, matkey):
    if name not in GROUPS:
        GROUPS[name] = Group(name, MAT[matkey])
    return GROUPS[name]


SOLIDS = []  # AABBs (x0,x1,y0,y1,z0,z1) that ledge blocks and hollow squares must avoid


def wrect(wall, u0, u1, d0, d1):
    """wall-local box -> world (x0,x1,y0,y1). d = distance from wall face into the interior."""
    if wall == 'xmin':
        return (d0, d1, u0, u1)
    if wall == 'xmax':
        return (XM - d1, XM - d0, u0, u1)
    if wall == 'ymin':
        return (u0, u1, d0, d1)
    return (u0, u1, YM - d1, YM - d0)


def wbox(g, wall, u0, u1, d0, d1, z0, z1, reg=True):
    x0, x1, y0, y1 = wrect(wall, u0, u1, d0, d1)
    g.box(x0, x1, y0, y1, z0, z1)
    if reg:
        SOLIDS.append((min(x0, x1), max(x0, x1), min(y0, y1), max(y0, y1), z0, z1))


WALL_LEN = {'xmin': 30, 'xmax': 30, 'ymin': 25, 'ymax': 25}
WALL_OUT = {'xmin': Vector((1, 0, 0)), 'xmax': Vector((-1, 0, 0)), 'ymin': Vector((0, 1, 0)), 'ymax': Vector((0, -1, 0))}


def wpt(wall, u, d, z):
    """wall-local point -> world"""
    x, _, y, _ = wrect(wall, u, u, d, d)
    return Vector((x, y, z))


def rng_for(feature):
    return random.Random('a2:' + feature)


def catenary(p0, p1, sag, n=14):
    """n + 1 points of a parabola between two points, lowered by sag in the middle."""
    p0, p1 = Vector(p0), Vector(p1)
    return [p0.lerp(p1, k / n) - Vector((0, 0, 4 * sag * (k / n) * (1 - k / n))) for k in range(n + 1)]


def overlaps(box, others, margin):
    return any(all(box[a] < o[a + 1] + margin and box[a + 1] > o[a] - margin for a in (0, 2, 4)) for o in others)


# ------------------------------------------------------------------ floor / trough / roof
g = grp('floor', 'Floor')
g.box(-1.5, 8, -1.5, 31.5, -2, 0)
g.box(17, 26.5, -1.5, 31.5, -2, 0)
g.box(8, 17, -1.5, 10, -2, 0)
g.box(8, 17, 20, 31.5, -2, 0)
g = grp('trough', 'Trough')
g.box(8, 17, 10, 20, -2, -1.2)
g.box(8, 8.04, 10, 20, -1.2, 0)
g.box(16.96, 17, 10, 20, -1.2, 0)
g.box(8.04, 16.96, 10, 10.04, -1.2, 0)
g.box(8.04, 16.96, 19.96, 20, -1.2, 0)

g = grp('roof', 'WallDark')
g.box(-1.5, 7, -1.5, 31.5, 20, 21)
g.box(18, 26.5, -1.5, 31.5, 20, 21)
g.box(7, 18, -1.5, 12, 20, 21)
g.box(7, 18, 24, 31.5, 20, 21)

# ------------------------------------------------------------------ walls (cut by boolean afterwards)
WALLS = {}
for nm, box in (('wall_xmin', (-1.5, 0, -1.5, 31.5)), ('wall_xmax', (25, 26.5, -1.5, 31.5)),
                ('wall_ymin', (0, 25, -1.5, 0)), ('wall_ymax', (0, 25, 30, 31.5))):
    wg = Group(nm, MAT['WallDark'])
    wg.box(box[0], box[1], box[2], box[3], 0, ZH)
    WALLS[nm] = wg.build()

# ------------------------------------------------------------------ openings
SOLIDS.append((8.5, 16.5, 29.5, 31.6, 15.5, 20.0))   # Y-max large opening
SOLIDS.append((24.5, 26.6, 9, 18, 12, 19))           # slit bbox
SOLIDS.append((18, 19.2, 29.5, 31.6, 4, 6.2))        # D2 through hole
SOLIDS.append((5, 6.2, 29.5, 30.3, 9.5, 11.7))       # D1 pocket
SOLIDS.append((6.40, 6.80, 29.5, 30.0, 11.8, 12.3))  # lamp


def cutter(name, o, a, b, c):
    cg = Group(name, MAT['WallDark'])
    cg.obox(o, a, b, c)
    ob = cg.build()
    ob.hide_render = True
    return ob


def cut(obj, cutters):
    for k, c in enumerate(cutters):
        m = obj.modifiers.new("cut%d" % k, 'BOOLEAN')
        m.operation = 'DIFFERENCE'
        m.object = c
        m.solver = 'EXACT'
    dg = bpy.context.evaluated_depsgraph_get()
    me = bpy.data.meshes.new_from_object(obj.evaluated_get(dg))
    old = obj.data
    obj.modifiers.clear()
    obj.data = me
    me.materials.clear()
    me.materials.append(MAT['WallDark'])
    bpy.data.meshes.remove(old)
    for c in cutters:
        bpy.data.objects.remove(c)


cut(WALLS['wall_ymax'], [
    cutter('c_open', (8.5, 29.8, 15.5), (8, 0, 0), (0, 1.9, 0), (0, 0, 4.6)),
    cutter('c_d2', (18, 29.8, 4), (1.2, 0, 0), (0, 1.9, 0), (0, 0, 2.2)),
    cutter('c_d1', (5, 29.8, 9.5), (1.2, 0, 0), (0, 0.5, 0), (0, 0, 2.2)),
])
cut(WALLS['wall_xmax'], [
    cutter('c_slit', (24.9, 9, 12), (1.7, 0, 0), (0, 6, 0), (0, 3, 7)),
])


def reproject_box(obj):
    """Box uv from world positions (the boolean leaves the cutter faces without uvs)."""
    me = obj.data
    layer = me.uv_layers.get('UVMap') or me.uv_layers.new(name='UVMap')
    mw = obj.matrix_world
    for poly in me.polygons:
        n = (mw.to_3x3() @ poly.normal).normalized()
        for li in poly.loop_indices:
            u, v = box_uv(mw @ me.vertices[me.loops[li].vertex_index].co, n)
            layer.data[li].uv = (u, 1.0 - v)


for w_ in WALLS.values():
    reproject_box(w_)

# ------------------------------------------------------------------ pilasters
PIL = grp('pilasters', 'Ceramic')
PILASTERS = []  # (wall, u center, top z)
PLAN_OPEN = {'xmin': [], 'ymin': [], 'xmax': [(9, 18, 12.0)], 'ymax': [(8.5, 16.5, 15.5)]}
for wall, L in (('xmin', 30), ('xmax', 30), ('ymin', 25), ('ymax', 25)):
    for p in range(3, L, 6):
        zt = ZH
        for u0, u1, zb in PLAN_OPEN[wall]:
            if p + 0.4 > u0 and p - 0.4 < u1:
                zt = min(zt, zb)
        wbox(PIL, wall, p - 0.4, p + 0.4, 0, 0.6, 0, zt)
        PILASTERS.append((wall, p, zt))

# ------------------------------------------------------------------ walkways
WALK = grp('walkways', 'Floor')
BRK = grp('brackets', 'Floor')
RAIL = grp('railings', 'Ceramic')
# (wall, slab u0, u1, rail a, b, gaps)
LEVELS = [
    (4.0, 2.0, [('xmin', 0, 30, 1.95, 28.05, []), ('xmax', 0, 30, 1.95, 28.05, [(7.5, 21)]),
                ('ymin', 2, 23, 1.95, 23.05, []), ('ymax', 2, 23, 1.95, 23.05, [])]),
    (9.5, 2.5, [('xmin', 0, 30, 2.45, 27.55, [(21, 23.5)]), ('xmax', 0, 30, 2.45, 27.55, [(18, 22)]),
                ('ymax', 2.5, 22.5, 2.45, 22.55, []), ('ymin', 2.5, 9, 2.45, 9.0, []),
                ('ymin', 16, 22.5, 16.0, 22.55, [])]),
    (15.0, 2.0, [('xmin', 0, 30, 1.95, 30.0, [(8.5, 11.5)]), ('ymin', 2, 25, 1.95, 25.0, [])]),
]


def posts(a, b):
    p, k = [], 0
    while a + 1.5 * k < b - 1e-6:
        p.append(a + 1.5 * k)
        k += 1
    p.append(b)
    return p


def intervals(a, b, gaps):
    iv = [(a, b)]
    for g0, g1 in gaps:
        nw = []
        for s, e in iv:
            if g1 <= s or g0 >= e:
                nw.append((s, e))
                continue
            if s < g0:
                nw.append((s, g0))
            if e > g1:
                nw.append((g1, e))
        iv = nw
    return iv


for top, w, segs in LEVELS:
    for wall, u0, u1, ra, rb, gaps in segs:
        wbox(WALK, wall, u0, u1, 0, w, top - 0.4, top)
        k = u0 + 1.5
        while k < u1:
            wbox(BRK, wall, k - 0.15, k + 0.15, 0, 0.3, top - 1.4, top - 0.4)
            k += 3.0
        d = w - 0.05
        for p in posts(ra, rb):
            if any(g0 <= p <= g1 for g0, g1 in gaps):
                continue
            wbox(RAIL, wall, p - 0.04, p + 0.04, d - 0.04, d + 0.04, top, top + 1.0, reg=False)
        for s, e in intervals(ra, rb, gaps):
            wbox(RAIL, wall, s, e, d - 0.05, d + 0.05, top + 0.9, top + 1.0, reg=False)

# plinths where a pilaster meets the floor or a slab, metal bands around the shafts
BANDS = grp('bands', 'Metal')
rng = rng_for('bands')
for wall, p, zt in PILASTERS:
    slab_tops = [top for top, _, segs in LEVELS for seg in segs if seg[0] == wall and seg[1] <= p <= seg[2]]
    for z in [0.0] + slab_tops:
        if z < zt:
            wbox(PIL, wall, p - 0.45, p + 0.45, 0, 0.65, z, z + 0.32)
    shift = rng.uniform(-0.35, 0.35)
    for z in (2.6, 7.4, 13.1, 17.8):
        z += shift
        if z <= zt - 0.2 and not any(z < top and z + 0.07 > top - 0.4 for top in slab_tops):
            wbox(BANDS, wall, p - 0.425, p + 0.425, 0, 0.625, z, z + 0.07)

# bridge at L2 over the gap
WALK.box(9, 16, 0.5, 2.0, 9.2, 9.5)
for cy in (0.55, 1.95):
    for p in posts(9, 16):
        RAIL.box(p - 0.04, p + 0.04, cy - 0.04, cy + 0.04, 9.5, 10.5)
    RAIL.box(9, 16, cy - 0.05, cy + 0.05, 10.4, 10.5)

# ------------------------------------------------------------------ stairs
STAIR = grp('stairs', 'Floor')
EDGE = grp('stair_edges', 'Ceramic')
N = 40
RUN = 0.3
STAIR_RAILS = []  # top center line of each sloped rail


def stair(x0, x1, ystart, dirn, zstart, zend, rail_x):
    rise = (zend - zstart) / N
    tops = []
    for i in range(N):
        ya = ystart + dirn * RUN * i
        yb = ya + dirn * RUN
        lo, hi = min(ya, yb), max(ya, yb)
        top = zstart + rise * (i + 1)
        STAIR.box(x0, x1, lo, hi, top - 0.45, top)
        fy0, fy1 = (ya, ya + 0.05) if dirn > 0 else (ya - 0.05, ya)
        EDGE.box(x0, x1, fy0, fy1, top - 0.02, top + 0.005)
        tops.append(((ya + yb) / 2, top))
    idx = list(range(0, N, 5)) + [N - 1]
    for i in idx:
        yc, top = tops[i]
        RAIL.box(rail_x - 0.04, rail_x + 0.04, yc - 0.04, yc + 0.04, top, top + 1.0)
    (y0c, z0c), (y1c, z1c) = tops[idx[0]], tops[idx[-1]]
    RAIL.obox((rail_x - 0.05, y0c, z0c + 0.9), (0.1, 0, 0), (0, y1c - y0c, z1c - z0c), (0, 0, 0.1))
    STAIR_RAILS.append(((rail_x, y0c, z0c + 1.0), (rail_x, y1c, z1c + 1.0)))


stair(21.6, 23.0, 8.0, +1, 4.0, 9.5, 21.65)
stair(2.6, 4.0, 22.0, -1, 9.5, 15.0, 3.95)

# ------------------------------------------------------------------ doors
FRM = grp('door_frames', 'Ceramic')
DOOR = grp('door_dark', 'Trough')


def frame(wall, u0, u1, z0, z1):
    wbox(FRM, wall, u0 - 0.17, u0, 0, 0.10, z0, z1)
    wbox(FRM, wall, u1, u1 + 0.17, 0, 0.10, z0, z1)
    wbox(FRM, wall, u0 - 0.18, u1 + 0.18, 0, 0.14, z1, z1 + 0.24)


frame('ymax', 5.0, 6.2, 9.5, 11.7)      # D1
wbox(DOOR, 'ymax', 5.0, 6.2, -0.16, -0.10, 9.5, 11.7, reg=False)  # leaf inside the 0.3 m pocket
g = grp('door_parts', 'Metal')
for u0, u1, d0, d1, z0, z1 in ((5.0, 5.09, -0.10, -0.075, 9.5, 11.7), (6.11, 6.2, -0.10, -0.075, 9.5, 11.7),   # stiles
                               (5.09, 6.11, -0.10, -0.075, 11.6, 11.7), (5.09, 6.11, -0.10, -0.075, 9.5, 9.78),  # top rail, kick plate
                               (5.09, 6.11, -0.10, -0.075, 10.55, 10.63),                                        # mid rail
                               (5.12, 5.18, -0.075, -0.06, 10.44, 10.62), (5.13, 5.17, -0.06, 0.0, 10.50, 10.54)):  # handle
    wbox(g, 'ymax', u0, u1, d0, d1, z0, z1, reg=False)
frame('ymax', 18.0, 19.2, 4.0, 6.2)     # D2 (through opening)

# D2 corridor beyond y=31.5
CORR_W = grp('corridor_walls', 'WallDark')
CORR_F = grp('corridor_floor', 'Floor')
CORR_E = grp('corridor_end', 'Ceramic')
CORR_F.box(17.4, 19.8, 31.5, 37.8, 3.6, 4.0)
CORR_W.box(17.4, 19.8, 31.5, 37.8, 6.4, 6.8)
CORR_W.box(17.4, 17.6, 31.5, 37.8, 4.0, 6.4)
CORR_W.box(19.6, 19.8, 31.5, 37.8, 4.0, 6.4)
CORR_E.box(17.6, 19.6, 37.5, 37.8, 4.0, 6.4)

# ------------------------------------------------------------------ lamp
grp('lamp_box', 'Lamp').box(6.44, 6.76, 29.58, 29.88, 11.86, 12.20)
g = grp('lantern', 'LampFrame')   # emissive (nearly black): the frame around the light must not throw shadows on the wall
g.box(6.42, 6.78, 29.56, 29.90, 12.20, 12.235)          # cap
g.box(6.52, 6.68, 29.90, 30.0, 11.95, 12.15)            # wall bracket
for x0, x1, y0, y1 in ((6.422, 6.778, 29.562, 29.58), (6.422, 6.778, 29.88, 29.898), (6.422, 6.44, 29.58, 29.88),
                       (6.76, 6.778, 29.58, 29.88)):    # bottom rim
    g.box(x0, x1, y0, y1, 11.845, 11.863)
for x in (6.424, 6.76):
    for y in (29.564, 29.88):
        g.box(x, x + 0.016, y, y + 0.016, 11.863, 12.20)

# ------------------------------------------------------------------ pipes (d = distance of the tube center from the wall)
PIPES = grp('pipes', 'Metal')
PIPES.smooth = True
PARTS = grp('pipe_parts', 'Metal')


def clamp_positions(a, b):
    first = a + min(0.4, (b - a) / 2)
    return [first + 1.5 * k for k in range(int((b - first) / 1.5) + 1)]


def reserve(wall, u0, u1, d1, z0, z1):
    SOLIDS.append((*wrect(wall, u0, u1, 0, d1), z0, z1))


def pipe_h(wall, u0, u1, z, d, r):
    PIPES.tube([wpt(wall, u0, d, z), wpt(wall, u1, d, z)], r, 8)
    for u in clamp_positions(u0, u1):
        wbox(PARTS, wall, u - 0.035, u + 0.035, 0, d + r + 0.02, z - r - 0.025, z + r + 0.025, reg=False)
    reserve(wall, u0, u1, d + r + 0.02, z - 0.12, z + 0.12)


def pipe_v(wall, u, z0, z1, d, r):
    PIPES.tube([wpt(wall, u, d, z0), wpt(wall, u, d, z1)], r, 8)
    for z in clamp_positions(z0, z1):
        wbox(PARTS, wall, u - r - 0.025, u + r + 0.025, 0, d + r + 0.02, z - 0.035, z + 0.035, reg=False)
    reserve(wall, u - 0.15, u + 0.15, d + r + 0.02, z0, z1)


for wall, u0, u1, z, d, r in (('ymax', 3.5, 8.5, 12.95, 0.11, 0.045), ('ymax', 3.5, 8.5, 12.72, 0.09, 0.03),
                              ('ymax', 6.78, 7.12, 12.05, 0.09, 0.025),
                              ('xmax', 0.6, 8.75, 18.25, 0.12, 0.05), ('xmax', 0.6, 8.55, 17.95, 0.09, 0.03),
                              ('xmax', 18.6, 29.4, 17.6, 0.12, 0.05), ('xmax', 18.6, 29.4, 17.3, 0.09, 0.03),
                              ('xmin', 0.6, 29.4, 18.4, 0.12, 0.05), ('ymin', 0.6, 24.4, 18.0, 0.12, 0.05)):
    pipe_h(wall, u0, u1, z, d, r)
for wall, u, z0, z1, d, r in (('ymax', 6.98, 9.5, 12.95, 0.09, 0.03), ('ymax', 7.14, 9.5, 12.72, 0.08, 0.022),
                              ('xmax', 8.75, 13.0, 18.25, 0.12, 0.05), ('xmax', 8.55, 14.2, 17.95, 0.09, 0.03),
                              ('xmin', 9.62, 0, 19.9, 0.12, 0.055), ('xmin', 21.62, 0, 19.9, 0.12, 0.055),
                              ('ymin', 9.62, 0, 19.9, 0.12, 0.055), ('xmax', 27.62, 0, 19.9, 0.12, 0.055)):
    pipe_v(wall, u, z0, z1, d, r)
wbox(PARTS, 'ymax', 6.90, 7.12, 0, 0.15, 10.80, 11.08)  # junction boxes
wbox(PARTS, 'ymax', 7.05, 7.23, 0, 0.13, 11.95, 12.15)
for u0, u1, z0, z1, run_z in ((3.9, 4.3, 17.2, 17.6, 17.95), (6.3, 6.6, 16.6, 16.95, 17.95), (21.0, 21.35, 16.6, 17.0, 17.3),
                              (25.2, 25.5, 16.2, 16.5, 17.3)):
    wbox(PARTS, 'xmax', u0, u1, 0, 0.16, z0, z1)
    pipe_v('xmax', (u0 + u1) / 2, z1, run_z, 0.08, 0.025)

# ------------------------------------------------------------------ ledge blocks
BLOCKS = grp('ledge_blocks', 'WallDark')
# (wall, u, d, top z, length); the two next to the ledge blocks of k3 hang beside them, not through them
CHAINS = [('ymax', 7.40, 0.12, 12.9, 1.7), ('ymax', 7.28, 0.12, 12.9, 1.1), ('ymax', 3.75, 0.12, 12.9, 1.4),
          ('xmax', 5.2, 0.14, 18.2, 2.4), ('xmax', 7.4, 0.14, 18.2, 1.6), ('xmax', 20.3, 0.14, 17.55, 2.2),
          ('xmin', 12.0, 0.14, 18.35, 2.0)]
LEDGES = [('ymax', 7.45, 8.55, 0.38, 10.05, 10.95), ('ymax', 7.45, 8.55, 0.34, 11.55, 12.45)]  # wall, u0, u1, depth, z0, z1
for wall, u0, u1, depth, z0, z1 in LEDGES:
    wbox(BLOCKS, wall, u0, u1, 0, depth, z0, z1)
chain_boxes = [(*wrect(wall, u - 0.03, u + 0.03, 0, d + 0.03), zt - length, zt) for wall, u, d, zt, length in CHAINS]
rng = rng_for('ledge_blocks')
for i in range(12):
    wall = ('xmin', 'xmax', 'ymin', 'ymax')[i % 4]
    for attempt in range(60):
        size, height, depth = rng.uniform(1.1, 1.8), rng.uniform(0.8, 1.1), rng.uniform(0.30, 0.42)
        u0, z0 = rng.uniform(0.2, WALL_LEN[wall] - 0.2 - size), rng.uniform(0.8, 18.2)
        if not overlaps((*wrect(wall, u0, u0 + size, 0, depth), z0, z0 + height), SOLIDS + chain_boxes, 0.25):
            wbox(BLOCKS, wall, u0, u0 + size, 0, depth, z0, z0 + height)
            LEDGES.append((wall, u0, u0 + size, depth, z0, z0 + height))
            break
print("LEDGE BLOCKS", len(LEDGES))

# ------------------------------------------------------------------ cables
CABLES = grp('cables', 'Cable')
CABLES.smooth = True


def cable(rng, wall, u0, z0, u1, z1, sag, d=None):
    """Hanging cable; where it would run through a ledge block it bows out over the block's front."""
    r = rng.uniform(0.011, 0.02)
    d0, d1 = (d, d) if d is not None else (rng.uniform(0.14, 0.22), rng.uniform(0.14, 0.22))
    points = catenary((u0, d0, z0), (u1, d1, z1), sag)
    lift = [4 * k * (len(points) - 1 - k) / (len(points) - 1) ** 2 for k in range(len(points))]
    bow = 0.0
    for (u, dist, z), t in zip(points, lift):
        for w_, b0, b1, depth, zb0, zb1 in LEDGES:
            if w_ == wall and t > 0.3 and b0 - r < u < b1 + r and zb0 - r < z < zb1 + r:
                bow = max(bow, (depth + r + 0.02 - dist) / t)
    CABLES.tube([wpt(wall, u, dist + bow * t, z) for (u, dist, z), t in zip(points, lift)], r, 5)


rng = rng_for('cables')
for u0, u1, sag in ((3.5, 4.7, 0.7), (4.3, 5.9, 0.55), (4.6, 6.3, 0.9), (7.3, 8.5, 0.5), (7.2, 8.3, 0.85)):
    cable(rng, 'ymax', u0, 12.72, u1, 12.72, sag)
for sag in (0.35, 0.22):
    cable(rng, 'ymax', 7.12, 10.85, 7.5, 10.95, sag)
for wall, z, lo, hi, spans in (('xmax', 17.95, 0.8, 8.4, 7), ('xmax', 17.3, 18.8, 29.2, 9), ('xmin', 18.4, 0.8, 29.0, 12),
                               ('ymin', 18.0, 0.8, 24.2, 8)):
    for _ in range(spans):
        span, sag = rng.uniform(1.0, 2.6), rng.uniform(0.4, 1.5)
        u0 = rng.uniform(lo, hi - span)
        for strand in range(2):
            cable(rng, wall, u0, z, u0 + span, z, sag * (1 + 0.12 * strand))
for top, w, segs in LEVELS:   # under the walkway edges, never across the gaps where a stair arrives
    for wall, u0, u1, ra, rb, gaps in segs:
        count = int((u1 - u0) / 5)
        cell = (rb - ra) / count
        for k in range(count):
            if (wall, top) == ('xmin', 15.0) and k < 2:   # these would hang right in front of camera k1
                continue
            for attempt in range(20):
                span = rng.uniform(2.0, 3.5)
                a = rng.uniform(ra + cell * k, max(ra + cell * k, ra + cell * (k + 1) - span))
                if any(a < g1 and a + span > g0 for g0, g1 in gaps):
                    continue
                cable(rng, wall, a, top - 0.36, a + span, top - 0.36, rng.uniform(0.25, 0.8), w + 0.05)
                break

# ------------------------------------------------------------------ chains
g = grp('chains', 'Metal')
g.smooth = True
LINK = [(0, 0.5), (0.5, 0.25), (0.5, -0.25), (0, -0.5), (-0.5, -0.25), (-0.5, 0.25)]  # (width, length) fractions
for wall, u, d, zt, length in CHAINS:
    for k in range(int(length / 0.056)):
        c = wpt(wall, u, d, zt - 0.0375 - 0.056 * k)
        across = Vector((1, 0, 0)) if k % 2 else Vector((0, 1, 0))
        g.tube([c + across * (0.045 * a) + Vector((0, 0, 0.075 * b)) for a, b in LINK], 0.007, 4, closed=True)

# ------------------------------------------------------------------ cloth rags over the rails
CLOTH = grp('rags_cloth', 'Cloth')
CLOTH.smooth = True
RAGS = []  # AABBs around the rail piece under each rag: no moss there


def cloth(rng, wall, u, w_cloth, len_out, len_in, d_rail, ztop):
    """Rag centered at u, draped over a rail bar: inside flap, over the top, outside flap; a front and a back layer."""
    phase = rng.uniform(0, 2 * math.pi)
    side = 0.05 + 0.012
    layers = ([], [])
    for i in range(9):
        uu = u + w_cloth * (i / 8 - 0.5)
        ripple = 0.03 * math.sin(uu * 30 + phase) + 0.015 * math.sin(uu * 71 + 2 * phase)
        fall_in, fall_out = len_in * rng.uniform(0.65, 1.0), len_out * rng.uniform(0.65, 1.0)
        # (d from the bar center, z from the bar top, direction towards the bar in d and z)
        profile = [(-side - ripple * t, 0.012 - fall_in * t, 1, 0) for t in (1, 0.75, 0.5, 0.25)]
        profile += [(-side, 0.012, 0.7, -0.7), (-0.02, 0.014, 0, -1), (0.02, 0.014, 0, -1), (side, 0.012, -0.7, -0.7)]
        profile += [(side + ripple * t / 7, 0.012 - fall_out * t / 7, -1, 0) for t in range(1, 8)]
        for layer, points in enumerate(layers):
            points += [tuple(wpt(wall, uu, d_rail + d + 0.006 * layer * bd, ztop + z + 0.006 * layer * bz)) for d, z, bd, bz in profile]
    along = Vector((0, 1, 0)) if wall in ('xmin', 'xmax') else Vector((1, 0, 0))
    up_first = along.cross(WALL_OUT[wall]).z > 0
    for layer, points in enumerate(layers):
        base = len(CLOTH.v)
        CLOTH.v += points
        for i in range(8):
            for j in range(14):
                k = base + i * 15 + j
                quad = (k, k + 15, k + 16, k + 1)
                CLOTH.f.append(quad if up_first == (layer == 0) else quad[::-1])
    RAGS.append((*wrect(wall, u - w_cloth / 2 - 0.04, u + w_cloth / 2 + 0.04, d_rail - 0.15, d_rail + 0.15), ztop - 0.2, ztop + 0.2))


rng = rng_for('rags_cloth')
for wall, u, w_cloth, len_out, len_in in (('xmin', 5.3, 0.55, 0.6, 0.35), ('xmin', 6.9, 0.4, 0.35, 0.5), ('xmin', 9.0, 0.6, 0.5, 0.3),
                                          ('xmin', 13.4, 0.5, 0.55, 0.3), ('ymax', 7.7, 0.45, 0.55, 0.35), ('ymax', 4.3, 0.5, 0.4, 0.3)):
    cloth(rng, wall, u, w_cloth, len_out, len_in, 2.45, 10.5)
for i in range(6):
    top, w, segs = LEVELS[0 if i % 2 else 2]
    wall, _, _, ra, rb, gaps = rng.choice(segs)
    lo, hi = rng.choice(intervals(ra, rb, gaps))
    cloth(rng, wall, rng.uniform(lo + 0.5, hi - 0.5), rng.uniform(0.4, 0.6), rng.uniform(0.35, 0.6), rng.uniform(0.3, 0.5), w - 0.05, top + 1.0)

# ------------------------------------------------------------------ moss caps
MOSS = grp('moss_caps', 'Moss')
MOSS.smooth = True
MOSS_BIAS = {'xmin': 0.12, 'ymax': 0.10, 'ymin': 0.0, 'xmax': -0.05}


def noise01(p):
    return min(max(0.5 + 0.5 * noise.noise(p), 0.0), 1.0)


def moss_strip(p0, p1, out, half_w, side_drop, seg, bias, key):
    """Cushion of moss along an edge: a half-elliptic section swept from p0 to p1 with noisy coverage; it sinks into the
    surface where the coverage ends, at both ends and under the rags. The bottom is open. key shifts the noise field."""
    p0, p1, out, sides = Vector(p0), Vector(p1), Vector(out), 8
    n = max(2, math.ceil((p1 - p0).length / seg))
    up = (p1 - p0).cross(out).normalized()
    up_first = up.z > 0
    if not up_first:
        up = -up
    rng = rng_for('moss_caps:' + key)
    shift = Vector([rng.uniform(-50, 50) for _ in range(3)])
    points = [p0.lerp(p1, i / n) for i in range(n + 1)]
    cover = []
    for i, p in enumerate(points):
        q = p + shift
        m = min(max(0.5 + 0.9 * noise.noise(q * 0.55) + 0.35 * noise.noise(q * 2.1) + bias, 0.0), 1.0)
        x = min(max((m - 0.42) / 0.24, 0.0), 1.0)
        hidden = i in (0, n) or overlaps((p.x, p.x, p.y, p.y, p.z, p.z), RAGS, 0.0)
        cover.append(0.0 if hidden else x * x * (3 - 2 * x))
    base = len(MOSS.v)
    for p, s in zip(points, cover):
        crown = s * (0.022 + 0.045 * noise01((p + shift) * 6) + 0.03 * noise01((p + shift) * 17))
        width = half_w * (0.85 + 0.15 * min(1.0, 4 * s)) + 0.02 * s
        for k in range(sides + 1):
            c, h = math.cos(math.pi * k / sides), math.sin(math.pi * k / sides)
            v = p + out * (c * width) + up * (h * crown - 0.004 * (1 - s))
            if k in (0, sides):   # ragged hem
                v -= up * (s * side_drop * 2.2 * noise01((v + shift) * 11) ** 2)
            v += (out * c + up * h) * (s * (0.014 * noise.noise((v + shift) * 19) + 0.012 * noise.noise((v + shift) * 43)))
            MOSS.v.append(tuple(v))
    for i in range(n):
        if cover[i] == 0 and cover[i + 1] == 0:
            continue
        for k in range(sides):
            a = base + i * (sides + 1) + k
            quad = (a, a + 1, a + sides + 2, a + sides + 1)
            MOSS.f.append(quad if up_first else quad[::-1])


for top, w, segs in LEVELS:
    for wall, u0, u1, ra, rb, gaps in segs:
        for s, e in intervals(ra, rb, gaps):
            moss_strip(wpt(wall, s, w - 0.05, top + 1.0), wpt(wall, e, w - 0.05, top + 1.0), WALL_OUT[wall], 0.055, 0.10,
                       0.045 if top == 9.5 else 0.1, MOSS_BIAS[wall], 'rail')
        # ra..rb is the free outer edge, the rest of u0..u1 joins the neighbouring slab
        moss_strip(wpt(wall, ra, w - 0.09, top), wpt(wall, rb, w - 0.09, top), WALL_OUT[wall], 0.11, 0.16,
                   0.06 if top == 9.5 else 0.12, MOSS_BIAS[wall], 'slab')
for cy, side in ((0.55, -1), (1.95, 1)):
    moss_strip((9, cy, 10.5), (16, cy, 10.5), (0, side, 0), 0.055, 0.10, 0.16, 0.0, 'rail')
for p0, p1 in STAIR_RAILS:
    moss_strip(p0, p1, (1, 0, 0), 0.055, 0.10, 0.16, 0.0, 'rail')
for wall, u0, u1, depth, z0, z1 in LEDGES:
    moss_strip(wpt(wall, u0, depth - 0.12, z1), wpt(wall, u1, depth - 0.12, z1), WALL_OUT[wall], 0.14, 0.16, 0.045, 0.35, 'ledge')

# ------------------------------------------------------------------ hollow squares (dark back + stone frame)
SQ = grp('hollow_squares', 'Trough')
HOLE = grp('hole_frames', 'WallDark')
M = 0.04
count = skipped = 0
rng = rng_for('hollow_squares')
for wall, L in WALL_LEN.items():
    u = 0.6
    while u + 0.6 <= L - 0.6 + 1e-6:
        z = 0.6
        while z + 0.6 <= 19.4 + 1e-6:
            kept = rng.random() < 0.22
            if kept and overlaps((*wrect(wall, u, u + 0.6, 0.0, 0.07), z, z + 0.6), SOLIDS, M):
                skipped += 1
            elif kept:
                a0, a1, b0, b1 = u + 0.14, u + 0.46, z + 0.14, z + 0.46
                wbox(SQ, wall, a0, a1, 0.0, 0.02, b0, b1, reg=False)
                wbox(HOLE, wall, a0 - 0.05, a0, 0, 0.07, b0 - 0.05, b1 + 0.05, reg=False)
                wbox(HOLE, wall, a1, a1 + 0.05, 0, 0.07, b0 - 0.05, b1 + 0.05, reg=False)
                wbox(HOLE, wall, a0, a1, 0, 0.07, b0 - 0.05, b0, reg=False)
                wbox(HOLE, wall, a0, a1, 0, 0.07, b1, b1 + 0.05, reg=False)
                count += 1
            z += 1.2
        u += 1.2
print("SQUARES placed", count, "skipped", skipped)

# ------------------------------------------------------------------ broken roof rim
RIM_EDGES = [((7, 12), (1, 0), (0, 1), 11), ((7, 24), (1, 0), (0, -1), 11), ((7, 12), (0, 1), (1, 0), 12),
             ((18, 12), (0, 1), (-1, 0), 12)]  # start, direction along the edge, direction into the hole, length
CHUNK = grp('rim_chunks', 'WallDark')
rng = rng_for('rim_chunks')
for start, along, into, length in RIM_EDGES:
    start, along, into = Vector((*start, 0)), Vector((*along, 0)), Vector((*into, 0))
    t = 0.0
    while t < length - 0.2:
        size = min(rng.uniform(0.5, 1.7), length - t)
        if rng.random() >= 0.3:
            z0, z1 = 20.0 + rng.uniform(0, 0.35), 20.95 - rng.uniform(0, 0.4)
            reach = Matrix.Rotation(math.radians(rng.uniform(-12, 12)), 3, 'Z') @ into * rng.uniform(0.08, 0.5)
            CHUNK.obox(start + along * t + Vector((0, 0, z0)), along * size, reach, (0, 0, z1 - z0))
        t += size
g = grp('rebar', 'Metal')
g.smooth = True
rng = rng_for('rebar')
for i in range(46):   # the rim is 46 m long
    t = i + rng.random()
    for start, along, into, length in RIM_EDGES:
        if t < length:
            break
        t -= length
    p = Vector((*start, rng.uniform(20.2, 20.7))) + Vector((*along, 0)) * t
    reach = Matrix.Rotation(math.radians(rng.uniform(-20, 20)), 3, 'Z') @ Vector((*into, 0)) * rng.uniform(0.25, 0.8)
    drop = Vector((0, 0, -reach.length * rng.uniform(0.2, 0.9)))
    g.tube([p + reach * (k / 4) + drop * (k / 4) ** 2 for k in range(5)], 0.011, 5)

# ------------------------------------------------------------------ chimney ring (far)
R, r = 14.0, 2.5
CX, CY, CZ = 12.5, 95.0, 32.0
NU, NV = 96, 24
tv, tf = [], []


def tvert(i, j):
    return (i % NU) * NV + (j % NV)


for i in range(NU):
    ph = 2 * math.pi * i / NU
    for j in range(NV):
        th = 2 * math.pi * j / NV
        rr = R + r * math.cos(th)
        tv.append((CX + rr * math.cos(ph), CY + r * math.sin(th), CZ + rr * math.sin(ph)))
WEDGE = (30, 60)
for i in range(NU):
    mid = (i + 0.5) * 360.0 / NU
    if WEDGE[0] <= mid <= WEDGE[1]:
        continue
    for j in range(NV):
        tf.append((tvert(i, j), tvert(i + 1, j), tvert(i + 1, j + 1), tvert(i, j + 1)))
for i in (int(WEDGE[0] / 360 * NU), int(WEDGE[1] / 360 * NU)):  # end caps
    ph = 2 * math.pi * i / NU
    ci = len(tv)
    tv.append((CX + R * math.cos(ph), CY, CZ + R * math.sin(ph)))
    for j in range(NV):
        tf.append((ci, tvert(i, j), tvert(i, j + 1)))
ring = Group('chimney_ring', MAT['FarNear'])
ring.v, ring.f = tv, tf
ring_ob = ring.build()
for obj_ in (ring_ob,):
    for p in obj_.data.polygons:
        p.use_smooth = True

teeth = Group('chimney_teeth', MAT['FarNear'])
for k in range(8):
    ang = 22.5 + 45 * k
    if k == 2:  # the missing tooth (112.5 deg, upper left)
        continue
    ph = math.radians(ang)
    u_ = Vector((math.cos(ph), 0, math.sin(ph)))
    t_ = Vector((-math.sin(ph), 0, math.cos(ph)))
    cen = Vector((CX, CY, CZ)) + u_ * (R + r + 2.0 - 0.5)
    a, b, c = t_ * 2, Vector((0, 3, 0)), u_ * 4
    teeth.obox(cen - (a + b + c) / 2, a, b, c)
GROUPS['chimney_teeth'] = teeth
grp('chimney_column', 'FarNear').box(11, 14, 93.5, 96.5, -2, CZ - R - r + 0.5)

# ------------------------------------------------------------------ silhouettes seen from k1 through the roof hole
def far(az_deg, dist):
    """World x, y at an azimuth (0 = +Y, towards +X) and horizontal distance from camera k1."""
    a = math.radians(az_deg)
    return 1.6 + dist * math.sin(a), 3 + dist * math.cos(a)


def far_z(elevation_deg, dist):
    return 11.1 + dist * math.tan(math.radians(elevation_deg))


g = grp('far_tower', 'FarNear')
fx, fy = far(27, 110)
g.tube([(fx, fy, -2), (fx, fy, 60)], 6, 32)
g.tube([(fx, fy, 53), (fx, fy, 55.5)], 7.3, 32)
for k in range(1, 18):   # k = 0 (the camera's right) is the missing pillar
    a = math.radians(-27 + 20 * k)
    radial, tangent = Vector((math.cos(a), math.sin(a), 0)), Vector((-math.sin(a), math.cos(a), 0))
    g.obox(Vector((fx, fy, 60)) + radial * 5.5 - tangent * 0.6, radial * 1.4, tangent * 1.2, (0, 0, 4))
base = len(g.v)
for k in range(65):      # ring on the pillars: 320 degrees, open on the camera's right
    a = math.radians(-27 + 20 + 5 * k)
    g.v += [(fx + rr * math.cos(a), fy + rr * math.sin(a), z) for rr, z in ((5.2, 64), (7.0, 64), (7.0, 66), (5.2, 66))]
    if k:
        i = base + 4 * (k - 1)
        g.f += [(i + j, i + (j + 1) % 4, i + 4 + (j + 1) % 4, i + 4 + j) for j in range(4)]
g.f += [(base, base + 1, base + 2, base + 3), (base + 259, base + 258, base + 257, base + 256)]

g = grp('far_ring', 'FarMist')
g.smooth = True
c = Vector((*far(36, 130), far_z(25.0, 130)))
az = math.radians(36)
right, ahead = Vector((math.cos(az), -math.sin(az), 0)), Vector((math.sin(az), math.cos(az), 0))
tilt = math.radians(82)  # nearly level; the axis leans to the camera's right
slope = right * math.sin(tilt) - Vector((0, 0, math.cos(tilt)))


def ring_point(deg):
    return c + (slope * math.cos(math.radians(deg)) + ahead * math.sin(math.radians(deg))) * 9


g.tube([ring_point(5 * k) for k in range(72)], 1.1, 10, closed=True)
for deg in (20, 200):
    p = ring_point(deg)
    g.tube([(p.x, p.y, 0), p], 0.6, 8)

g = grp('far_stacks', 'FarMist')
for az, dist, radius, elevation in ((19, 125, 1.1, 24.5), (21.5, 135, 0.8, 23.2), (31.5, 140, 0.9, 25.8), (33, 128, 1.3, 23.8),
                                    (41, 135, 1.0, 24.6), (43.5, 140, 0.7, 23.4), (48, 130, 1.2, 24.9)):
    fx, fy = far(az, dist)
    g.tube([(fx, fy, -2), (fx, fy, far_z(elevation, dist))], radius, 12)

g = grp('far_blocks', 'FarMist')
rng = rng_for('far_blocks')
for k in range(11):
    dist, width = rng.uniform(138, 144), rng.uniform(6, 13)
    fx, fy = far(14 + 38 * (k + rng.random()) / 11, dist)
    g.box(fx - width / 2, fx + width / 2, fy - 2.5, fy + 2.5, -2, far_z(rng.uniform(21.3, 23.3), dist))


# ------------------------------------------------------------------ sky planes / volumes
sk = grp('sky_top', 'Sky')
sk.quad((-20, -20, 40), (-20, 50, 40), (45, 50, 40), (45, -20, 40))        # normal -Z
sf = grp('sky_far', 'SkyFar')
sf.quad((-150, 160, -30), (175, 160, -30), (175, 160, 120), (-150, 160, 120))  # normal -Y
vi = grp('volume_inner', 'VolIn')
vi.box(-2, 27, -2, 32, -1, 22)
vo = grp('volume_outer', 'VolOut')
vo.box(-60, 85, 30, 130, -1, 70)

# ------------------------------------------------------------------ build all grouped objects
OBJ = {}
for name, gr in GROUPS.items():
    open_surface = name in ('sky_top', 'sky_far', 'moss_caps', 'rags_cloth')  # wound correctly by hand
    OBJ[name] = gr.build(recalc=not open_surface)
for n_ in ('sky_top', 'sky_far', 'far_tower', 'far_ring', 'far_stacks', 'far_blocks'):
    OBJ[n_].visible_shadow = False
for n_ in ('volume_inner', 'volume_outer'):
    OBJ[n_].visible_shadow = False
    OBJ[n_].display_type = 'WIRE'

# ------------------------------------------------------------------ louvers
louvers = []
slit_y0 = lambda z: 9 + (z - 12) * 3.0 / 7.0
for i in range(6):
    zc = 12 + 7.0 * (i + 0.5) / 6
    lg = Group('louver%d' % i, MAT['Ceramic'])
    lg.box(-0.65, 0.65, -3.3, 3.3, -0.075, 0.075)
    lo = lg.build()
    lo.location = (25.75, slit_y0(zc) + 3.0, zc)
    lo.rotation_euler = (0, -math.radians(LOUVER_DEG), 0)
    louvers.append(lo)

# ------------------------------------------------------------------ lights
sun_d = (Vector((6, 18, 2)) - Vector((25, 13.5, 15.5))).normalized()
sun_data = bpy.data.lights.new('sun', 'SUN')
sun_data.energy = SUN_STRENGTH
sun_data.color = (1, 1, 1)
sun_data.angle = math.radians(1.0)
sun_data.use_shadow = True
sun = bpy.data.objects.new('sun', sun_data)
sun.location = (25, 13.5, 15.5)
sun.rotation_euler = sun_d.to_track_quat('-Z', 'Y').to_euler()
col.objects.link(sun)

pl = bpy.data.lights.new('amber_point', 'POINT')
pl.energy = 6.5
pl.color = hexcol('#EAA758')[:3]
pl.shadow_soft_size = 0.1
pl.use_shadow = True
try:
    pl.use_soft_falloff = True
except AttributeError:
    pass
plo = bpy.data.objects.new('amber_point', pl)
plo.location = (6.5, 29.35, 11.9)   # in front of the lantern, so that pipes and door frame throw short shadows
col.objects.link(plo)

# skylight: the sky seen through the roof opening, as one wide soft source below it. The probes alone leave the walkways
# and rails without any direction of light, so their texture and relief would not show.
fl = bpy.data.lights.new('sky_fill', 'POINT')
fl.energy = 1104
fl.color = (0.93, 0.97, 1.0)
fl.shadow_soft_size = 1.5
fl.use_shadow = True
flo = bpy.data.objects.new('sky_fill', fl)
flo.location = (9.5, 12.5, 17.5)
col.objects.link(flo)

al = bpy.data.lights.new('d2_corridor', 'AREA')
al.shape = 'SQUARE'
al.size = 1.2
al.energy = 500
al.color = (1.0, 0.86, 0.68)
alo = bpy.data.objects.new('d2_corridor', al)
alo.location = (18.6, 35.0, 6.2)
alo.rotation_euler = (math.radians(65), 0, 0)  # faces +Y, tilted down onto the end wall
col.objects.link(alo)

# ------------------------------------------------------------------ world
world = bpy.data.worlds.new('World')
world.use_nodes = True
bg = next(n for n in world.node_tree.nodes if n.type == 'BACKGROUND')
bg.inputs['Color'].default_value = hexcol('#0B0D10')
bg.inputs['Strength'].default_value = 1.0
scene.world = world

# ------------------------------------------------------------------ cameras
def make_cam(name, loc, target, lens):
    cd = bpy.data.cameras.new(name)
    cd.sensor_width = 36
    cd.lens = lens
    cd.clip_start = 0.05
    cd.clip_end = 400
    co = bpy.data.objects.new(name, cd)
    co.location = loc
    d = Vector(target) - Vector(loc)
    co.rotation_euler = d.to_track_quat('-Z', 'Y').to_euler()
    col.objects.link(co)
    return co


CAMS = [
    ('k1_mid_wide', make_cam('k1_mid_wide', (1.6, 3.0, 11.1), (18, 26, 12.5), 20)),
    ('k2_look_up', make_cam('k2_look_up', (12.5, 6.0, 1.2), (15, 20, 15), 16)),
    ('k3_close_lamp', make_cam('k3_close_lamp', (8.9, 26.5, 11.55), (5.75, 29.8, 10.75), 24)),
]

# ------------------------------------------------------------------ render settings
engines = [e.identifier for e in bpy.types.RenderSettings.bl_rna.properties['engine'].enum_items]
scene.render.engine = next(e for e in engines if 'EEVEE' in e)
scene.render.resolution_x = 1536
scene.render.resolution_y = 864
scene.render.resolution_percentage = 100
scene.render.image_settings.file_format = 'PNG'
scene.render.image_settings.color_mode = 'RGB'
scene.render.film_transparent = False
try:
    scene.view_settings.view_transform = 'AgX'
except TypeError:
    scene.view_settings.view_transform = 'Filmic'
scene.view_settings.exposure = EXPOSURE
ev = scene.eevee


def setp(obj, prop, val):
    try:
        setattr(obj, prop, val)
    except Exception as e:  # report but continue
        print("WARN could not set", prop, e)


setp(ev, 'taa_render_samples', RENDER_SAMPLES)
setp(ev, 'use_shadows', True)
setp(ev, 'use_raytracing', True)
setp(ev, 'use_volume_custom_range', True)
setp(ev, 'volumetric_start', 0.1)
setp(ev, 'volumetric_end', 150.0)
setp(ev, 'volumetric_tile_size', VOL_TILE)
setp(ev, 'volumetric_samples', VOL_SAMPLES)
setp(ev, 'use_volumetric_shadows', True)
setp(ev, 'volumetric_shadow_samples', 32)
setp(ev, 'volumetric_light_clamp', 0.0)

# ------------------------------------------------------------------ layer 1 textures
def gltf_output_group():
    ng = bpy.data.node_groups.get('glTF Material Output')
    if ng is None:
        ng = bpy.data.node_groups.new('glTF Material Output', 'ShaderNodeTree')
        ng.interface.new_socket('Occlusion', in_out='INPUT', socket_type='NodeSocketFloat')
    return ng


def image(name, color):
    path = os.path.join(TEXTURES, name + '.png')
    if not os.path.exists(path):
        raise FileNotFoundError(path + ' (run testbed/dressing/gen_base.py first)')
    img = bpy.data.images.load(path, check_existing=True)
    img.colorspace_settings.name = 'sRGB' if color else 'Non-Color'
    return img


def texture_material(mat, set_name):
    """Base color = texture x the material color (exported as baseColorTexture x baseColorFactor), normal map, occlusion
    through the glTF Material Output group."""
    nt = mat.node_tree
    bsdf = next(n for n in nt.nodes if n.type == 'BSDF_PRINCIPLED')
    color = tuple(bsdf.inputs['Base Color'].default_value)
    tc = nt.nodes.new('ShaderNodeTexImage')
    tc.image = image(set_name + '_color', True)
    mix = nt.nodes.new('ShaderNodeMix')
    mix.data_type = 'RGBA'
    mix.blend_type = 'MULTIPLY'
    mix.inputs['Factor'].default_value = 1.0
    mix.inputs[7].default_value = color
    nt.links.new(tc.outputs['Color'], mix.inputs[6])
    nt.links.new(mix.outputs[2], bsdf.inputs['Base Color'])
    tn = nt.nodes.new('ShaderNodeTexImage')
    tn.image = image(set_name + '_normal', False)
    nm = nt.nodes.new('ShaderNodeNormalMap')
    nt.links.new(tn.outputs['Color'], nm.inputs['Color'])
    nt.links.new(nm.outputs['Normal'], bsdf.inputs['Normal'])
    to = nt.nodes.new('ShaderNodeTexImage')
    to.image = image(set_name + '_occlusion', False)
    sep = nt.nodes.new('ShaderNodeSeparateColor')
    nt.links.new(to.outputs['Color'], sep.inputs['Color'])
    out = nt.nodes.new('ShaderNodeGroup')
    out.node_tree = gltf_output_group()
    nt.links.new(sep.outputs[0], out.inputs['Occlusion'])


for m_ in bpy.data.materials:
    if m_.name in TEXTURE_SET:
        texture_material(m_, TEXTURE_SET[m_.name])


# ------------------------------------------------------------------ _CAVITY vertex attribute
def bake_cavity():
    from mathutils.bvhtree import BVHTree
    dg = bpy.context.evaluated_depsgraph_get()
    textured = [o for o in col.objects if o.type == 'MESH' and uv_policy(o.name) is not None]
    verts, polys = [], []
    for o in textured:
        mw = o.matrix_world
        base = len(verts)
        verts += [mw @ v.co for v in o.data.vertices]
        polys += [[base + i for i in p.vertices] for p in o.data.polygons]
    tree = BVHTree.FromPolygons(verts, polys)
    # fixed cosine-weighted hemisphere pattern (golden angle spiral) around +Z
    pattern = []
    for k in range(CAVITY_RAYS):
        r = math.sqrt((k + 0.5) / CAVITY_RAYS)
        a = k * 2.399963
        pattern.append(Vector((r * math.cos(a), r * math.sin(a), math.sqrt(max(0.0, 1 - r * r)))))
    total = 0
    for o in textured:
        me = o.data
        mw = o.matrix_world
        normals = [Vector() for _ in me.vertices]
        for p in me.polygons:
            for i in p.vertices:
                normals[i] += p.normal * p.area
        attr = me.attributes.new('_CAVITY', 'FLOAT', 'POINT')
        if o.name.startswith(CAVITY_SKIP):
            continue
        values = []
        for v, n in zip(me.vertices, normals):
            n = (mw.to_3x3() @ n)
            if n.length < 1e-12:
                values.append(0.0)
                continue
            n.normalize()
            rot = n.to_track_quat('Z', 'Y')
            origin = mw @ v.co + n * 0.01
            occl = 0.0
            for d in pattern:
                hit = tree.ray_cast(origin, rot @ d, CAVITY_RANGE)
                if hit[0] is not None:
                    occl += (1.0 - hit[3] / CAVITY_RANGE) ** 2
            values.append(min(1.0, CAVITY_GAIN * occl / CAVITY_RAYS))
        attr.data.foreach_set('value', values)
        total += len(values)
    print("CAVITY baked", total, "vertices on", len(textured), "objects")


bake_cavity()

# ------------------------------------------------------------------ save + render
os.makedirs(RENDERS, exist_ok=True)
bpy.ops.wm.save_as_mainfile(filepath=os.path.join(OUT, "a2_shaft.blend"))


def render(name, cam):
    scene.camera = cam
    scene.view_settings.exposure = EXPOSURE_K3 if name == 'k3_close_lamp' else EXPOSURE
    scene.render.filepath = os.path.join(RENDERS, name + ".png")
    bpy.ops.render.render(write_still=True)
    print("RENDERED", name)


# ------------------------------------------------------------------ control maps (depth / line)
DEPTH_EDGE = 0.04    # log-depth jump between neighbours that counts as a silhouette edge
NORMAL_EDGE = 0.25   # 1 - cos(angle) between neighbour normals that counts as a crease (~41 deg)
LINE_WIDTH = 2       # px


def control_material(kind):
    m = bpy.data.materials.new('ctl_' + kind)
    m.use_nodes = True
    nt = m.node_tree
    nt.nodes.clear()
    em = nt.nodes.new('ShaderNodeEmission')
    out = nt.nodes.new('ShaderNodeOutputMaterial')
    nt.links.new(em.outputs['Emission'], out.inputs['Surface'])
    if kind == 'depth':
        cam_data = nt.nodes.new('ShaderNodeCameraData')
        comb = nt.nodes.new('ShaderNodeCombineXYZ')
        nt.links.new(cam_data.outputs['View Z Depth'], comb.inputs['X'])
        nt.links.new(comb.outputs['Vector'], em.inputs['Color'])
    else:
        geo = nt.nodes.new('ShaderNodeNewGeometry')
        vt = nt.nodes.new('ShaderNodeVectorTransform')
        vt.vector_type = 'NORMAL'
        vt.convert_from = 'WORLD'
        vt.convert_to = 'CAMERA'
        enc = nt.nodes.new('ShaderNodeVectorMath')  # 0.5 + 0.5 * n, so no channel goes negative
        enc.operation = 'MULTIPLY_ADD'
        enc.inputs[1].default_value = (0.5, 0.5, 0.5)
        enc.inputs[2].default_value = (0.5, 0.5, 0.5)
        nt.links.new(geo.outputs['Normal'], vt.inputs['Vector'])
        nt.links.new(vt.outputs['Vector'], enc.inputs[0])
        nt.links.new(enc.outputs['Vector'], em.inputs['Color'])
    return m


def render_float(cam, mat, path):
    scene.camera = cam
    bpy.context.view_layer.material_override = mat
    scene.render.filepath = path
    bpy.ops.render.render(write_still=True)
    img = bpy.data.images.load(path)
    w, h = img.size
    px = np.empty(w * h * 4, np.float32)
    img.pixels.foreach_get(px)
    bpy.data.images.remove(img)
    return px.reshape(h, w, 4)[::-1, :, :3]  # top row first


def save_gray(arr, path):
    h, w = arr.shape
    img = bpy.data.images.new(os.path.basename(path), w, h)
    img.colorspace_settings.name = 'Non-Color'
    rgba = np.ones((h, w, 4), np.float32)
    rgba[..., :3] = np.clip(arr, 0, 1)[::-1, :, None]
    img.pixels.foreach_set(rgba.ravel())
    img.filepath_raw = path
    img.file_format = 'PNG'
    img.save()
    bpy.data.images.remove(img)


def thicken(mask, width):
    out = mask.copy()
    for _ in range(width - 1):
        grown = out.copy()
        grown[1:, :] |= out[:-1, :]
        grown[:, 1:] |= out[:, :-1]
        out = grown
    return out


def render_controls(views):
    """Emission-only override passes: camera Z depth and camera-space normals, written as float EXR,
    then turned into a normalized log-depth map and an edge line map with numpy."""
    saved = dict(engine_samples=ev.taa_render_samples, fmt=scene.render.image_settings.file_format,
                 view=scene.view_settings.view_transform, exposure=scene.view_settings.exposure,
                 world=bg.inputs['Strength'].default_value)
    # hollow_squares are only 2 cm deep: their edges come out as broken dashes, i.e. texture noise, not structure
    hidden = [o for o in scene.objects if o.name in ('volume_inner', 'volume_outer', 'sky_top', 'sky_far', 'hollow_squares') and not o.hide_render]
    for o in hidden:
        o.hide_render = True
    bg.inputs['Strength'].default_value = 0.0
    setp(ev, 'taa_render_samples', 8)
    scene.render.image_settings.file_format = 'OPEN_EXR'
    scene.render.image_settings.color_depth = '32'
    scene.view_settings.view_transform = 'Standard'
    scene.view_settings.exposure = 0.0
    mats = {k: control_material(k) for k in ('depth', 'normal')}
    tmp = os.path.join(RENDERS, '_tmp_ctl.exr')
    for name, cam in views:
        z = render_float(cam, mats['depth'], tmp)[..., 0]
        n = render_float(cam, mats['normal'], tmp)
        geo = z > 1e-4  # background (sky, openings) renders 0
        logz = np.log(np.where(geo, z, 1.0))
        lo, hi = np.percentile(logz[geo], [0.5, 99.5])
        depth = np.where(geo, 1.0 - np.clip((logz - lo) / (hi - lo), 0, 1) * 0.9, 0.0)  # far geometry 0.1, sky 0
        save_gray(depth, os.path.join(RENDERS, name + '_depth.png'))
        n = n * 2.0 - 1.0
        n = n / np.maximum(np.linalg.norm(n, axis=-1, keepdims=True), 1e-6)
        edge = np.zeros(z.shape, bool)
        for dy, dx in ((0, 1), (1, 0)):
            a = (slice(0, z.shape[0] - dy), slice(0, z.shape[1] - dx))
            b = (slice(dy, None), slice(dx, None))
            geo_jump = geo[a] != geo[b]
            both = geo[a] & geo[b]
            dz = np.abs(logz[a] - logz[b]) > DEPTH_EDGE
            dn = (1.0 - np.sum(n[a] * n[b], axis=-1)) > NORMAL_EDGE
            edge[a] |= geo_jump | (both & (dz | dn))
        save_gray(np.where(thicken(edge, LINE_WIDTH), 0.0, 1.0), os.path.join(RENDERS, name + '_line.png'))
        print("CONTROL", name)
    os.remove(tmp)
    bpy.context.view_layer.material_override = None
    for o in hidden:
        o.hide_render = False
    bg.inputs['Strength'].default_value = saved['world']
    setp(ev, 'taa_render_samples', saved['engine_samples'])
    scene.render.image_settings.file_format = saved['fmt']
    scene.render.image_settings.color_mode = 'RGB'
    scene.render.image_settings.color_depth = '8'
    scene.view_settings.view_transform = saved['view']
    scene.view_settings.exposure = saved['exposure']


if NO_RENDER:
    print("DONE (no render)")
    sys.exit(0)
if not CONTROL_ONLY:
    for name, cam in CAMS:
        render(name, cam)
render_controls(CAMS)

# k4: same camera as k1, sun off, louvers closed (chord vertical so the slit is blocked)
sun.hide_render = True
for lo in louvers:
    lo.rotation_euler = (0, math.radians(90), 0)
if not CONTROL_ONLY:
    render('k4_louver_closed', CAMS[0][1])
render_controls([('k4_louver_closed', CAMS[0][1])])

print("DONE")
