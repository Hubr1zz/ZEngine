"""A2 shaft dressing: deterministic placement of foliage cards and decals -> testbed/assets/a2_shaft.dressing.

Run:  pwsh tools/regen-assets.ps1 dressing          (or: <python> -I testbed/greybox/dress_a2_shaft.py)
(any Python 3 with numpy, the entry finds one; reads testbed/assets/a2_shaft.glb for ray casts and testbed/assets/dressing/atlas.tiles).

P1: the rules and SEED below are the source of the placement; the written .dressing text is what the engine reads, one
line per card / decal, so a person or a tool can move or delete single entries (re-running the script regenerates the
whole file). Every rule draws from its own random stream ("<SEED>:<rule>"), so changing one rule does not reshuffle
the others.

Layout constants mirror build_a2_shaft.py (Blender coordinates, Z up, metres); output is converted to glTF (Y up):
gltf = (x, z, -y). Moisture (the concept's "cold side dense, warm side sparse") comes from the shared moisture sources
in a2_shaft.params (moisture.*) and a2_shaft.scene (moisture_source), also meant for the material mask, multiplied by a
low-frequency clump field so growth comes in colonies with bare dark wall between them.

Flags: --budget prints the decal budget per camera (ray grid); --layer2-standin also writes the area-weathering decals
that stand in for the material mask (layer 2) - for comparison only, it breaks the A2 decal budget.
"""
import math
import os
import random
import sys
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'dressing'))   # gen_common.py; -I and Blender's -P leave this folder out
import gen_common as common  # noqa: E402
from gen_common import unit  # noqa: E402

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), '..', '..'))
GLB = os.path.join(ROOT, 'testbed', 'assets', 'a2_shaft.glb')
TILES = os.path.join(ROOT, 'testbed', 'assets', 'dressing', 'atlas.tiles')
OUT = common.out_path('testbed/assets/a2_shaft.dressing')
PARAMS = os.path.join(ROOT, 'testbed', 'assets', 'a2_shaft.params')
SCENE = os.path.join(ROOT, 'testbed', 'assets', 'a2_shaft.scene')
SEED = 7

XM, YM, ZH = 25.0, 30.0, 20.0
# (top z, width, [(wall, slab u0, u1, rail a, b, rail gaps)]) - mirror of build_a2_shaft.py LEVELS
LEVELS = [
    (4.0, 2.0, [('xmin', 0, 30, 1.95, 28.05, []), ('xmax', 0, 30, 1.95, 28.05, [(7.5, 21)]),
                ('ymin', 2, 23, 1.95, 23.05, []), ('ymax', 2, 23, 1.95, 23.05, [])]),
    (9.5, 2.5, [('xmin', 0, 30, 2.45, 27.55, [(21, 23.5)]), ('xmax', 0, 30, 2.45, 27.55, [(18, 22)]),
                ('ymax', 2.5, 22.5, 2.45, 22.55, []), ('ymin', 2.5, 9, 2.45, 9.0, []),
                ('ymin', 16, 22.5, 16.0, 22.55, [])]),
    (15.0, 2.0, [('xmin', 0, 30, 1.95, 30.0, [(8.5, 11.5)]), ('ymin', 2, 25, 1.95, 25.0, [])]),
]
WALL_LEN = {'xmin': 30.0, 'xmax': 30.0, 'ymin': 25.0, 'ymax': 25.0}
LAMP = np.array([6.6, 29.73, 12.03])
CAMERAS = [np.array(c) for c in ((1.6, 3.0, 11.1), (12.5, 6.0, 1.2), (8.9, 26.5, 11.55))]
DOORS = [('ymax', 5.0, 6.2, 9.5), ('ymax', 18.0, 19.2, 4.0)]  # (wall, u0, u1, floor z)
# Layer split (预研规划 第 5 节"场景旧化与装扮的核心能力"): decals are only for marks that follow a concrete source
# (bolts/brackets, post bases, leaks, puddle rims, lamp soot). Area weathering that follows orientation, crevices, edges
# or moisture belongs to the material mask (layer 2, not in the engine yet); its stand-in decals are generated with
# layer=2 and written only when LAYER2_STANDIN is True (default off: the A2 decal budget is 100-200 on screen, <= 2-3
# layers per pixel, <= 15-20 % of the screen; check with --budget).
LAYER2_STANDIN = '--layer2-standin' in sys.argv
LEAK_COUNT = 30


# ------------------------------------------------------------------ helpers
def wpt(wall, u, d, z):
    if wall == 'xmin':
        return np.array([d, u, z])
    if wall == 'xmax':
        return np.array([XM - d, u, z])
    if wall == 'ymin':
        return np.array([u, d, z])
    return np.array([u, YM - d, z])


def wnorm(wall):
    return np.array({'xmin': (1, 0, 0), 'xmax': (-1, 0, 0), 'ymin': (0, 1, 0), 'ymax': (0, -1, 0)}[wall], float)


def wtan(wall):
    return np.array((0, 1, 0) if wall in ('xmin', 'xmax') else (1, 0, 0), float)


UP = np.array([0.0, 0.0, 1.0])
DOWN = -UP


def hash3(ix, iy, iz, seed):
    h = (ix * 73856093) ^ (iy * 19349663) ^ (iz * 83492791) ^ (seed * 2654435761)
    h &= 0xFFFFFFFF
    h = ((h >> 16) ^ h) * 0x45D9F3B & 0xFFFFFFFF
    h = ((h >> 16) ^ h) * 0x45D9F3B & 0xFFFFFFFF
    return ((h >> 16) ^ h) / 4294967295.0


def vnoise(p, scale, seed):
    q = np.asarray(p) / scale
    i = np.floor(q).astype(int)
    f = q - i
    f = f * f * (3 - 2 * f)
    total = 0.0
    for dx in (0, 1):
        for dy in (0, 1):
            for dz in (0, 1):
                w = (f[0] if dx else 1 - f[0]) * (f[1] if dy else 1 - f[1]) * (f[2] if dz else 1 - f[2])
                total += w * hash3(i[0] + dx, i[1] + dy, i[2] + dz, seed)
    return total


def clump(p):
    """Colonies with gaps: two octaves of value noise through a threshold (0 = bare wall). The threshold is high, so growth
    sits in fewer, thicker masses and the walls between them stay quiet."""
    n = 0.7 * vnoise(p, 3.6, 11) + 0.3 * vnoise(p, 1.3, 12)
    return min(max((n - 0.42) / 0.2, 0.0), 1.0)


def near_lamp(p, radius=1.25):
    """The wall around the lamp stays bare: the light area is the only warm accent of the shaft."""
    return np.linalg.norm(p - LAMP) < radius


def layer_lum(rng, back):
    """Luminance of one card: the back layer of a clump (0) is dark, the front layer (1) light, so clumps get depth."""
    return (0.5 + 0.6 * back) * rng.uniform(0.88, 1.14)


def seg_dist(p, a, b):
    ab = b - a
    t = min(max(np.dot(p - a, ab) / np.dot(ab, ab), 0.0), 1.0)
    return np.linalg.norm(p - (a + ab * t))


def nearest_wall(p):
    d = {'xmin': p[0], 'xmax': XM - p[0], 'ymin': p[1], 'ymax': YM - p[1]}
    return min(d, key=d.get)


def bl(v):
    """Engine (glTF, Y up) -> Blender (Z up)."""
    return np.array([v[0], -v[2], v[1]], float)


def read_values(path, prefix):
    """Key = value lines of scene or params text whose key starts with prefix."""
    values = {}
    for line in open(path, encoding='utf-8'):
        line = line.split('#')[0].replace(' @tuned', '').strip()
        if line.startswith(prefix) and '=' in line:
            key, value = (t.strip() for t in line.split('=', 1))
            values[key] = value
    return values


def load_moisture():
    """The shared moisture field: moisture.* of a2_shaft.params and the moisture_source entities of a2_shaft.scene."""
    values = read_values(PARAMS, 'moisture.')
    base = float(values['moisture.base'])
    y0, y1, f0, f1 = (float(t) for t in values['moisture.height'].split())
    entities = read_values(SCENE, 'entity.')
    sources = []
    for entity in sorted(k.split('.')[1] for k in entities if k.endswith('.moisture_source.shape')):
        def numbers(name):
            return [float(t) for t in entities['entity.%s.%s' % (entity, name)].split()]
        if 'entity.%s.parent' % entity in entities or any(numbers('transform.rotation')):
            raise SystemExit('%s: entity.%s: this script reads moisture sources without parent and rotation only' % (SCENE, entity))
        position = numbers('transform.position')
        radius, delta = numbers('moisture_source.radius')[0], numbers('moisture_source.delta')[0]
        shape = entities['entity.%s.moisture_source.shape' % entity]
        normal = unit(bl(numbers('moisture_source.normal'))) if shape == 'plane' else None
        end = bl([p + e for p, e in zip(position, numbers('moisture_source.end'))]) if shape == 'segment' else None
        sources.append((shape, bl(position), normal, end, radius, delta))
    return base, (y0, y1, f0, f1), sources


MOISTURE = None


def moisture(p, wall=None):
    """Shared moisture field at p (Blender coordinates), 0..1; wall is unused (kept for call sites)."""
    base, (y0, y1, f0, f1), sources = MOISTURE
    wet, dry = base, 1.0
    for kind, a, n, b, radius, delta in sources:
        if kind == 'plane':
            d = abs(np.dot(p - a, n))
        elif kind == 'point':
            d = np.linalg.norm(p - a)
        else:
            d = seg_dist(p, a, b)
        g = math.exp(-(d / radius) ** 2)
        if delta > 0:
            wet += delta * g
        else:
            dry *= 1.0 + delta * g
    t = min(max((p[2] - y0) / (y1 - y0), 0.0), 1.0)
    return min(max(wet * dry * (f0 + (f1 - f0) * t), 0.0), 1.0)


def growth(p, wall=None):
    return moisture(p, wall) * clump(p)


def near_camera(p, radius):
    return any(np.linalg.norm(p - c) < radius for c in CAMERAS)


def strip_near_camera(top, length, radius=1.7):
    bottom = top + DOWN * length
    return any(seg_dist(c, top, bottom) < radius for c in CAMERAS)


def near_door(wall, u, z):
    return any(w == wall and u0 - 0.5 < u < u1 + 0.5 and abs(z - fz) < 3.0 for w, u0, u1, fz in DOORS)


# ------------------------------------------------------------------ glb ray casts
def load_triangles(only=None):
    """Greybox triangles in Blender coordinates: everything things grow on, or only the mesh node with that name."""
    doc, data = common.read_glb(GLB)
    # thin or soft parts nothing grows on (and the many moss triangles would only slow the casts down)
    skip = ('sky', 'volume', 'chimney', 'far_', 'louver', 'moss_caps', 'rags_cloth', 'pipes', 'pipe_parts', 'cables', 'chains', 'rebar', 'lantern', 'bands')

    def accessor(index, comps):
        acc = doc['accessors'][index]
        view = doc['bufferViews'][acc['bufferView']]
        offset = view.get('byteOffset', 0) + acc.get('byteOffset', 0)
        dtype = {5126: np.float32, 5125: np.uint32, 5123: np.uint16, 5121: np.uint8}[acc['componentType']]
        count = acc['count'] * comps
        return np.frombuffer(data, dtype, count, offset).reshape(-1, comps) if comps > 1 else np.frombuffer(data, dtype, count, offset)

    tris = []
    for node in doc['nodes']:
        name = node.get('name', '')
        if 'mesh' not in node or (name != only if only else any(s in name for s in skip)):
            continue
        for prim in doc['meshes'][node['mesh']]['primitives']:
            pos = accessor(prim['attributes']['POSITION'], 3).astype(np.float64)
            pos = np.stack([pos[:, 0], -pos[:, 2], pos[:, 1]], 1)  # glTF -> Blender
            idx = accessor(prim['indices'], 1).astype(np.int64).reshape(-1, 3)
            tris.append(pos[idx])
    return np.concatenate(tris)


MOISTURE = load_moisture()
TRIS = load_triangles()
V0 = TRIS[:, 0]
E1 = TRIS[:, 1] - V0
E2 = TRIS[:, 2] - V0
TRI_LO, TRI_HI = TRIS.min(1), TRIS.max(1)


def raycast(origin, direction, tmax=60.0):
    """Distance to the nearest greybox triangle along the ray (Moller-Trumbore over the triangles whose box meets the ray's box), or tmax."""
    end = origin + direction * tmax
    near = np.flatnonzero(((TRI_LO <= np.maximum(origin, end) + 1e-6) & (TRI_HI >= np.minimum(origin, end) - 1e-6)).all(1))
    if len(near) == 0:
        return tmax
    v0, e1, e2 = V0[near], E1[near], E2[near]
    p = np.cross(direction, e2)
    det = np.einsum('ij,ij->i', e1, p)
    ok = np.abs(det) > 1e-9
    inv = np.where(ok, 1.0 / np.where(ok, det, 1.0), 0.0)
    s = origin - v0
    u = np.einsum('ij,ij->i', s, p) * inv
    q = np.cross(s, e1)
    v = (q @ direction) * inv
    t = np.einsum('ij,ij->i', e2, q) * inv
    hit = ok & (u >= 0) & (v >= 0) & (u + v <= 1) & (t > 1e-4) & (t < tmax)
    return float(t[hit].min()) if hit.any() else tmax


# ------------------------------------------------------------------ tiles
def load_tiles():
    tiles = {}
    for line in open(TILES, encoding='utf-8'):
        line = line.split('#')[0].strip()
        if not line:
            continue
        key, value = (s.strip() for s in line.split('=', 1))
        _, name, field = key.split('.', 2)
        tiles.setdefault(name, {})[field] = value
    return tiles


TILE = load_tiles()


def tile_size(name):
    w, h = (float(v) for v in TILE[name]['size'].split())
    return w, h


# ------------------------------------------------------------------ output
FOLIAGE = []   # (group, kind, material, tile, p, a, n, w, h, bend, lum)
DECALS = []    # (group, tile, p, n, u, w, h, depth, weights, core)


def gl(v):
    return (v[0], v[2], -v[1])


def add_foliage(group, kind, material, tile, p, a, n, w, h, bend=0.0, lum=1.0):
    FOLIAGE.append((group, kind, material, tile, np.asarray(p, float), unit(np.asarray(a, float)), unit(np.asarray(n, float)), w, h, bend, lum))


def add_decal(group, tile, p, n, u, w, h, depth, weights, core=(0, 0, 0, 0), layer=3):
    """layer 3 = source-bound decal (always written); layer 2 = stand-in for the material mask (LAYER2_STANDIN only)."""
    if layer == 2 and not LAYER2_STANDIN:
        return
    DECALS.append((group, tile, np.asarray(p, float), unit(np.asarray(n, float)), unit(np.asarray(u, float)), w, h, depth, weights, core))


def rng_for(rule):
    return random.Random('%d:%s' % (SEED, rule))


def pick(rng, table):
    total = sum(w for _, w in table)
    r = rng.uniform(0, total)
    for item, w in table:
        r -= w
        if r <= 0:
            return item
    return table[-1][0]


RIM_HANGERS = [('vine_a', 0.3), ('vine_b', 0.3), ('vine_c', 0.2), ('moss_hang_a', 0.1), ('moss_hang_b', 0.1)]
HANGERS = [('vine_a', 0.17), ('vine_b', 0.17), ('vine_c', 0.12), ('roots_a', 0.15), ('roots_b', 0.13),
           ('moss_hang_a', 0.13), ('moss_hang_b', 0.13)]


def hanger(rng, group, anchor, facing, max_len, wet, flush=False, table=HANGERS, layer=1.0):
    """One hanging strand: tile, material, length (clamped by a ray cast down), bend away from the wall."""
    tile = pick(rng, table)
    base_w, base_h = tile_size(tile)
    free = raycast(anchor + facing * 0.04, DOWN, 30.0) - 0.12
    length = min(max_len, free, base_h * rng.uniform(0.6, 1.6) * (0.7 + 0.9 * wet))
    if rng.random() < 0.28 * wet:
        length = min(free, max_len * 1.8, rng.uniform(2.5, 6.5))
    length = min(length, max_len * 1.8)
    if length < 0.25 or strip_near_camera(anchor, length, 3.2) or near_lamp(anchor + DOWN * min(length, max(anchor[2] - LAMP[2], 0.0))):
        return
    width = base_w * min(max(length / base_h, 0.7), 1.25) * rng.uniform(0.85, 1.15)
    material = 'root' if tile.startswith('roots') else ('leaf_dry' if rng.random() < 0.18 else 'leaf')
    bend = rng.uniform(0.0, 0.03) if flush else rng.uniform(0.02, 0.14)
    add_foliage(group, 'hang', material, tile, anchor, DOWN, facing, width, length, bend, layer_lum(rng, layer))


# ------------------------------------------------------------------ rules: foliage
def rule_walkway_edges():
    rng = rng_for('walkway_edges')
    for li, (top, w, segs) in enumerate(LEVELS):
        for wall, u0, u1, _, _, _ in segs:
            out = wnorm(wall)
            u = u0 + rng.uniform(0.1, 0.4)
            while u < u1 - 0.1:
                anchor = wpt(wall, u, w + 0.03, top - 0.38)
                g = growth(anchor, wall)
                if rng.random() < g * 2.0:
                    count = 2 + int(rng.random() * 5 * g)
                    for i in range(count):
                        layer = i / (count - 1)
                        uu = min(max(u + rng.uniform(-0.3, 0.3), u0 + 0.05), u1 - 0.05)
                        hanger(rng, 'edge_l%d_%s' % (li + 1, wall), wpt(wall, uu, w - 0.06 + 0.2 * layer, top - 0.38), out, 1.0 + 3.6 * g * (1.15 - 0.6 * layer), g, layer=layer)
                u += rng.uniform(0.15, 0.4)
            # moss fringe draped over the slab edge
            u = u0 + rng.uniform(0.3, 1.0)
            while u < u1 - 0.6:
                anchor = wpt(wall, u, w + 0.03, top + 0.02)
                g = growth(anchor, wall)
                if rng.random() < 0.2 + g * 2.0:
                    tile = rng.choice(('fringe_a', 'fringe_b'))
                    fw, fh = tile_size(tile)
                    add_foliage('fringe_l%d_%s' % (li + 1, wall), 'hang', 'leaf', tile, anchor, DOWN, out,
                                fw * rng.uniform(0.7, 1.1), fh * rng.uniform(0.9, 1.6), rng.uniform(0.01, 0.06), rng.uniform(0.85, 1.1))
                u += rng.uniform(0.5, 1.0)


def rule_stair_undersides():
    rng = rng_for('stair_undersides')
    # (x0, x1, ystart, dir, zstart, zend) - mirror of build_a2_shaft.py stair() calls
    for name, (x0, x1, ys, dirn, zs, ze) in (('stair_xmin', (2.6, 4.0, 22.0, -1, 9.5, 15.0)), ('stair_xmax', (21.6, 23.0, 8.0, 1, 4.0, 9.5))):
        rise = (ze - zs) / 40
        for i in range(40):
            yc = ys + dirn * 0.3 * (i + 0.5)
            zb = zs + rise * (i + 1) - 0.46
            for x in np.linspace(x0 + 0.15, x1 - 0.15, 4):
                p = np.array([x + rng.uniform(-0.1, 0.1), yc + rng.uniform(-0.1, 0.1), zb])
                g = growth(p, 'xmin' if name == 'stair_xmin' else 'xmax')
                if rng.random() > g * 1.8:
                    continue
                angle = rng.uniform(0, math.pi)
                facing = np.array([math.cos(angle), math.sin(angle), 0.0])
                hanger(rng, name, p, facing, 2.6, g, layer=rng.random())
                if rng.random() < 0.45:
                    hanger(rng, name, p, np.array([-facing[1], facing[0], 0.0]), 2.6, g, layer=rng.random())


def rule_wall_tops():
    rng = rng_for('wall_tops')
    for wall in ('xmin', 'xmax', 'ymin', 'ymax'):
        u = rng.uniform(0.1, 0.5)
        while u < WALL_LEN[wall] - 0.1:
            anchor = wpt(wall, u, 0.09, 19.92)
            g = growth(anchor, wall)
            if rng.random() < g * 2.2:
                for _ in range(rng.choice((1, 2, 3, 4))):
                    uu = u + rng.uniform(-0.3, 0.3)
                    hanger(rng, 'walltop_' + wall, wpt(wall, uu, 0.09, 19.92), wnorm(wall), rng.uniform(2.5, 8.0), g, flush=True)
            u += rng.uniform(0.2, 0.45)
    # roof opening rim (x 7..18, y 12..24, z 20): a nearly closed fringe of strands, ferns and bushes against the sky
    rim = [((7, 12), (18, 12), (0, 1)), ((18, 12), (18, 24), (-1, 0)), ((18, 24), (7, 24), (0, -1)), ((7, 24), (7, 12), (1, 0))]
    for (ax, ay), (bx, by), (nx, ny) in rim:
        length = math.hypot(bx - ax, by - ay)
        t = rng.uniform(0.1, 0.4)
        while t < length:
            f = t / length
            p = np.array([ax + (bx - ax) * f + nx * 0.05, ay + (by - ay) * f + ny * 0.05, 19.95])
            g = 0.3 + 0.7 * clump(p)
            inward = np.array([nx, ny, 0.0])
            for i in range(1 + int(rng.random() * 4 * g)):
                q = p + inward * rng.uniform(0.0, 0.35) + np.array([-ny, nx, 0.0]) * rng.uniform(-0.2, 0.2)
                hanger(rng, 'roofrim', q, inward, 0.7 + 2.6 * g, g, table=RIM_HANGERS, layer=rng.random())
            if rng.random() < 0.75 * g:
                tile = pick(rng, [('fern_a', 0.35), ('fern_b', 0.35), ('bush_a', 0.12), ('bush_b', 0.12), ('weed_a', 0.06)])
                tw, th = tile_size(tile)
                s = rng.uniform(0.8, 1.5)
                axis = unit(inward * rng.uniform(0.5, 1.5) + UP * rng.uniform(0.2, 1.0))
                add_foliage('roofrim_plant', 'cross', 'leaf_dry' if rng.random() < 0.12 else 'leaf', tile, p + UP * rng.uniform(0.2, 0.9), axis, np.array([-ny, nx, 0.0]), tw * s, th * s, 0.15, layer_lum(rng, rng.uniform(0.3, 1.0)))
            t += rng.uniform(0.15, 0.4)


def rule_brackets():
    rng = rng_for('brackets')
    for li, (top, w, segs) in enumerate(LEVELS):
        for wall, u0, u1, _, _, _ in segs:
            k = u0 + 1.5
            while k < u1:
                p = wpt(wall, k, 0.3, top - 1.42)
                g = growth(p, wall)
                if rng.random() < g * 1.8:
                    tile = rng.choice(('moss_hang_a', 'moss_hang_b', 'roots_a'))
                    bw, bh = tile_size(tile)
                    length = bh * rng.uniform(0.3, 0.8)
                    material = 'root' if tile.startswith('roots') else 'leaf'
                    add_foliage('bracket_l%d_%s' % (li + 1, wall), 'hang', material, tile, p, DOWN, wnorm(wall), bw * 0.7, length, 0.05, rng.uniform(0.9, 1.1))
                k += 3.0


def slab_blocks(wall, z0, z1):
    """True when a wall band z0..z1 overlaps a walkway slab on that wall."""
    for top, w, segs in LEVELS:
        if any(s[0] == wall for s in segs) and z0 < top + 0.05 and z1 > top - 0.45:
            return True
    return False


def rule_wall_ivy():
    rng = rng_for('wall_ivy')
    for wall in ('xmin', 'xmax', 'ymin', 'ymax'):
        u = rng.uniform(0.3, 0.9)
        while u < WALL_LEN[wall] - 0.4:
            z = rng.uniform(0.6, 1.4)
            while z < 19.5:
                p = wpt(wall, u, 0.09, z)
                g = growth(p, wall)
                if rng.random() < g * 0.95 and not slab_blocks(wall, z - 0.6, z + 0.6) and not near_door(wall, u, z) and not near_lamp(p, 2.0):
                    count = 2 + int(rng.random() * 2.2 * g)
                    for i in range(count):   # back cards large, dark and flat; front cards small, light and tilted off the wall
                        layer = i / (count - 1)
                        size = rng.uniform(0.75, 1.05) * (1.0 - 0.35 * layer)
                        turn, lean, yaw = rng.uniform(-0.6, 0.6), rng.uniform(-0.1, 0.35) * layer, rng.uniform(-0.3, 0.3) * layer
                        normal = unit(wnorm(wall) + UP * lean + wtan(wall) * yaw)
                        up = UP * math.cos(turn) + wtan(wall) * math.sin(turn)
                        up = unit(up - normal * np.dot(up, normal))
                        q = p + wtan(wall) * rng.uniform(-0.35, 0.35) + UP * rng.uniform(-0.35, 0.35) + wnorm(wall) * (0.01 + 0.13 * layer)
                        add_foliage('ivy_' + wall, 'flat', 'leaf_dry' if rng.random() < 0.12 else 'leaf', rng.choice(('ivy_wall_a', 'ivy_wall_b')), q, up, normal, size, size, 0.0, layer_lum(rng, layer))
                z += rng.uniform(0.5, 1.1)
            u += rng.uniform(0.45, 0.9)


PLANTS = [('fern_a', 0.41), ('fern_b', 0.41), ('weed_a', 0.18)]


def plant(rng, group, p, g, axis=UP, scale=1.0):
    tile = pick(rng, PLANTS)
    tw, th = tile_size(tile)
    s = rng.uniform(0.55, 1.1) * (0.7 + 0.5 * g) * scale
    if near_camera(p, 1.4):
        return
    material = 'leaf_dry' if rng.random() < 0.1 else 'leaf'
    angle = rng.uniform(0, 2 * math.pi)
    facing = np.array([math.cos(angle), math.sin(angle), 0.0])
    add_foliage(group, 'cross', material, tile, p, axis, facing, tw * s, th * s, rng.uniform(0.0, 0.12), layer_lum(rng, rng.uniform(0.25, 1.0)))


def rule_walkway_plants():
    rng = rng_for('walkway_plants')
    for li, (top, w, segs) in enumerate(LEVELS):
        for wall, u0, u1, _, _, _ in segs:
            u = u0 + rng.uniform(0.1, 0.6)
            while u < u1 - 0.1:
                for d, chance in ((rng.uniform(0.1, 0.55), 1.0), (w - rng.uniform(0.12, 0.3), 0.45)):
                    p = wpt(wall, u, d, top)
                    g = growth(p + UP * 0.5, wall)
                    if rng.random() < g * chance * 1.7 and not near_door(wall, u, top):
                        plant(rng, 'plant_l%d_%s' % (li + 1, wall), p, g)
                u += rng.uniform(0.35, 0.9)


def rule_floor_plants():
    rng = rng_for('floor_plants')
    for wall in ('xmin', 'xmax', 'ymin', 'ymax'):
        u = rng.uniform(0.2, 0.6)
        while u < WALL_LEN[wall] - 0.2:
            p = wpt(wall, u, rng.uniform(0.7, 1.6), 0.0)
            g = growth(p + UP, wall)
            if rng.random() < g * 0.9:
                plant(rng, 'plant_floor_' + wall, p, g, scale=1.3)
            u += rng.uniform(0.5, 1.1)


def rule_brick_holes():
    """Ferns and weeds sprouting from the hollow brick squares (grid of build_a2_shaft.py), tilted out of the wall."""
    rng = rng_for('brick_holes')
    for wall in ('xmin', 'xmax', 'ymin', 'ymax'):
        u = 0.6
        while u + 0.6 <= WALL_LEN[wall] - 0.6 + 1e-6:
            z = 0.6
            while z + 0.6 <= 19.4 + 1e-6:
                p = wpt(wall, u + 0.3, 0.05, z + 0.17)
                g = 0.45 + 0.4 * growth(p, wall)
                # the center of a kept hole is its dark back, 0.02 m in front of the wall (build_a2_shaft.py hollow_squares)
                if abs(raycast(wpt(wall, u + 0.3, 0.5, z + 0.3), -wnorm(wall), 1.0) - 0.48) < 0.01 and rng.random() < g:
                    axis = unit(wnorm(wall) * rng.uniform(0.4, 0.9) + UP)
                    tile = rng.choice(('fern_a', 'fern_b', 'weed_a', 'fern_a'))
                    tw, th = tile_size(tile)
                    s = rng.uniform(0.45, 0.75)
                    material = 'leaf_dry' if rng.random() < 0.2 else 'leaf'
                    add_foliage('brick_' + wall, 'cross', material, tile, p, axis, wtan(wall), tw * s, th * s, rng.uniform(0.05, 0.2), rng.uniform(0.85, 1.1))
                z += 1.2
            u += 1.2


def rule_litter():
    rng = rng_for('litter')
    for li, (top, w, segs) in enumerate(LEVELS):
        for wall, u0, u1, _, _, _ in segs:
            u = u0 + rng.uniform(0.2, 1.0)
            while u < u1 - 0.2:
                p = wpt(wall, u, rng.uniform(0.15, 0.9), top)
                if rng.random() < 0.35 + 0.4 * moisture(p, wall):
                    tile = 'litter_a' if rng.random() < 0.75 else 'shards_a'
                    tw, th = tile_size(tile)
                    s = rng.uniform(0.7, 1.2)
                    angle = rng.uniform(0, 2 * math.pi)
                    add_foliage('litter_l%d_%s' % (li + 1, wall), 'flat', 'litter', tile, p, np.array([math.cos(angle), math.sin(angle), 0.0]), UP, tw * s, th * s, 0.0, rng.uniform(0.85, 1.1))
                u += rng.uniform(0.6, 1.6)


def rule_rail_drapes():
    """Short moss tufts and strands draped over the top rail bar, hanging on both sides (concept: rails furred with moss)."""
    rng = rng_for('rail_drapes')
    for li, (top, w, segs) in enumerate(LEVELS):
        for wall, _, _, ra, rb, gaps in segs:
            out = wnorm(wall)
            u = ra + rng.uniform(0.1, 0.4)
            while u < rb - 0.1:
                p = wpt(wall, u, w - 0.05, top + 1.0)
                g = growth(p, wall)
                if rng.random() < 0.12 + g * 0.8 and not any(g0 - 0.3 <= u <= g1 + 0.3 for g0, g1 in gaps) and not near_camera(p, 0.8):
                    side = out if rng.random() < 0.6 else -out
                    tile = pick(rng, [('moss_hang_a', 0.35), ('moss_hang_b', 0.35), ('vine_c', 0.15), ('fringe_a', 0.15)])
                    tw, th = tile_size(tile)
                    length = min(0.95, th * rng.uniform(0.15, 0.45) * (0.6 + 0.8 * g))
                    add_foliage('rail_l%d_%s' % (li + 1, wall), 'hang', 'leaf', tile, p + side * 0.03, DOWN, side, tw * rng.uniform(0.35, 0.6), length, rng.uniform(0.0, 0.05), rng.uniform(0.85, 1.1))
                u += rng.uniform(0.2, 0.55)


def ledge_blocks():
    """Bounding boxes (min, max) of the protruding wall blocks (mesh ledge_blocks of build_a2_shaft.py)."""
    boxes = []
    for tri in load_triangles(only='ledge_blocks'):
        lo, hi = tri.min(0) - 0.05, tri.max(0) + 0.05
        while True:   # merge every box this one touches (the blocks keep 0.25 m distance)
            touching = [b for b in boxes if (b[0] <= hi).all() and (b[1] >= lo).all()]
            if not touching:
                break
            boxes = [b for b in boxes if not any(b is o for o in touching)]
            lo, hi = np.min([lo] + [b[0] for b in touching], 0), np.max([hi] + [b[1] for b in touching], 0)
        boxes.append((lo, hi))
    return sorted(((lo + 0.05, hi - 0.05) for lo, hi in boxes), key=lambda b: tuple(np.round(b[0], 3)))


def rule_moss_fringe():
    """Short ragged fringes on the hem of the modelled moss (mesh moss_caps), so its outline is leafy and not a smooth roll."""
    rng = rng_for('moss_fringe')
    tris = load_triangles(only='moss_caps')
    normals = np.cross(tris[:, 1] - tris[:, 0], tris[:, 2] - tris[:, 0])
    area = np.linalg.norm(normals, axis=1)
    steep = np.flatnonzero((area > 1e-7) & (np.abs(normals[:, 2]) < 0.45 * area))
    placed = {}
    for index in steep[np.argsort([rng.random() for _ in steep])]:
        p = tris[index].mean(0)
        cell = tuple(np.floor(p / 0.3).astype(int))
        if cell in placed or near_camera(p, 0.6):
            continue
        placed[cell] = True
        n = unit(np.array([normals[index][0], normals[index][1], 0.0]))
        tile = pick(rng, [('fringe_a', 0.4), ('fringe_b', 0.4), ('moss_hang_a', 0.1), ('moss_hang_b', 0.1)])
        width, height = (rng.uniform(0.28, 0.5), rng.uniform(0.1, 0.24)) if tile.startswith('fringe') else (rng.uniform(0.15, 0.25), rng.uniform(0.25, 0.6))
        add_foliage('moss_fringe', 'hang', 'leaf', tile, p - n * 0.004 + UP * 0.01, DOWN, n, width, height, rng.uniform(0.0, 0.03), layer_lum(rng, rng.uniform(0.4, 1.0)))


def rule_foreground():
    """The walkways in front of cameras k1 and k3 (level 9.5): for k1 (xmin) ferns and litter along the wall and the slab edge, both sides of
    the path, as the concept's frame. Placed by hand rule, because the growth field happens to be bare there."""
    rng = rng_for('foreground')
    u = 4.4
    while u < 16.0:
        plant(rng, 'plant_front', wpt('xmin', u, rng.uniform(0.12, 0.4), 9.5), 0.9, scale=rng.uniform(0.7, 1.15))
        if rng.random() < 0.6:
            plant(rng, 'plant_front', wpt('xmin', u + rng.uniform(-0.2, 0.2), rng.uniform(2.1, 2.32), 9.5), 0.5, scale=0.6)
        for _ in range(3):
            angle, s = rng.uniform(0, 2 * math.pi), rng.uniform(0.5, 1.0)
            tile = 'litter_a' if rng.random() < 0.8 else 'shards_a'
            tw, th = tile_size(tile)
            add_foliage('litter_front', 'flat', 'litter', tile, wpt('xmin', u + rng.uniform(-0.4, 0.4), rng.uniform(0.3, 2.2), 9.505), np.array([math.cos(angle), math.sin(angle), 0.0]), UP, tw * s, th * s, 0.0, rng.uniform(0.7, 1.1))
        u += rng.uniform(0.45, 0.95)
    # camera k3: ferns at the foot of the wall on both sides of the lamp door, thinner toward the door
    for lo, hi, count in ((3.55, 4.6, 5), (6.9, 8.5, 9)):
        for _ in range(count):
            u = rng.uniform(lo, hi)
            plant(rng, 'plant_door', wpt('ymax', u, rng.uniform(0.1, 0.4), 9.5), 0.7, scale=rng.uniform(0.45, 0.95))
        for _ in range(count):
            angle, s = rng.uniform(0, 2 * math.pi), rng.uniform(0.45, 0.9)
            tw, th = tile_size('litter_a')
            add_foliage('litter_door', 'flat', 'litter', 'litter_a', wpt('ymax', rng.uniform(lo - 0.4, hi), rng.uniform(0.2, 1.6), 9.505), np.array([math.cos(angle), math.sin(angle), 0.0]), UP, tw * s, th * s, 0.0, rng.uniform(0.7, 1.1))


def rule_ledge_blocks():
    """Protruding wall blocks (concept k3): strands over the front edge, ferns and weeds on top, a water stain below."""
    rng = rng_for('ledge_blocks')
    for lo, hi in ledge_blocks():
        center = (lo + hi) / 2
        wall = nearest_wall(center)
        out, tan = wnorm(wall), wtan(wall)
        half, depth = float(np.dot(hi - lo, tan)) / 2, float(abs(np.dot(hi - lo, out)))
        front = np.array([center[0], center[1], hi[2]]) + out * depth / 2
        for i in range(int(half * 2 * 11)):
            layer = rng.random()
            tile = pick(rng, [('moss_hang_a', 0.4), ('moss_hang_b', 0.4), ('vine_c', 0.1), ('fringe_a', 0.1)])
            tw, th = tile_size(tile)
            length = min(hi[2] - lo[2] + 0.3, th * rng.uniform(0.15, 0.75))
            add_foliage('ledge_' + wall, 'hang', 'leaf', tile, front + tan * rng.uniform(-half, half) + out * (0.01 + 0.05 * layer), DOWN, out, tw * rng.uniform(0.45, 0.8), length, rng.uniform(0.0, 0.05), layer_lum(rng, layer))
        for i in range(int(half * 2 * 4)):
            tile = pick(rng, PLANTS)
            tw, th = tile_size(tile)
            s = rng.uniform(0.35, 0.7)
            add_foliage('ledge_plant_' + wall, 'cross', 'leaf', tile, front + tan * rng.uniform(-half, half) - out * rng.uniform(0.05, depth), unit(UP + out * rng.uniform(0.0, 0.6)), tan, tw * s, th * s, 0.1, layer_lum(rng, rng.uniform(0.2, 1.0)))


# ------------------------------------------------------------------ rules: decals
RUST = (0, 0.85, 0, 0.2)
RUST_CORE = (0, 0.15, 0, 0.35)


def rule_rust():
    rng = rng_for('rust')
    drips = ('drip_a', 'drip_b', 'drip_c', 'drip_d')
    for li, (top, w, segs) in enumerate(LEVELS):
        for wall, u0, u1, ra, rb, gaps in segs:
            out = wnorm(wall)
            k = u0 + 1.5
            while k < u1:   # under brackets, down the wall
                for off in (-0.1, 0.1):
                    if rng.random() < 0.8:
                        length = rng.uniform(0.8, 2.4)
                        p = wpt(wall, k + off + rng.uniform(-0.05, 0.05), 0.0, top - 1.4 - length * 0.45)
                        add_decal('rust_bracket_l%d_%s' % (li + 1, wall), rng.choice(drips), p, out, UP, rng.uniform(0.22, 0.35), length, 0.7, RUST, RUST_CORE)
                k += 3.0
            p_post = ra
            while p_post < rb:   # rail post bases, down the slab edge face
                if rng.random() < 0.45 and not any(g0 <= p_post <= g1 for g0, g1 in gaps):
                    length = rng.uniform(0.5, 1.0)
                    p = wpt(wall, p_post, w, top - length * 0.4)
                    add_decal('rust_post_l%d_%s' % (li + 1, wall), rng.choice(drips), p, out, UP, 0.2, length, 0.3, RUST, RUST_CORE)
                if rng.random() < 0.55 and not any(g0 <= p_post <= g1 for g0, g1 in gaps):   # the post itself, below the top bar
                    length = rng.uniform(0.35, 0.8)
                    for side in (-out, out):
                        q = wpt(wall, p_post, w - 0.05, top + 0.9 - length * 0.5)
                        add_decal('rust_railpost_l%d_%s' % (li + 1, wall), rng.choice(('drip_c', 'drip_d')), q, side, UP, 0.12, length, 0.14, (0, 1.0, 0, 0.2), (0, 0, 0, 0.3), layer=2)
                p_post += 1.5
    for wall in ('xmin', 'xmax', 'ymin', 'ymax'):   # pilaster faces
        for pu in range(3, int(WALL_LEN[wall]), 6):
            z = rng.uniform(1.0, 3.0)
            while z < 19.0:
                if rng.random() < 0.85:
                    length = rng.uniform(0.9, 3.0)
                    p = wpt(wall, pu + rng.uniform(-0.2, 0.2), 0.6, z)
                    # stain tendrils, not drip tiles: the drips' round source blob reads as a wound on a bare face
                    add_decal('rust_pilaster_' + wall, rng.choice(('stain_a', 'stain_b')), p, wnorm(wall), UP, rng.uniform(0.3, 0.5), length, 0.5, (0, 0.7, 0, 0.25), (0, 0, 0, 0), layer=2)
                z += rng.uniform(1.0, 2.6)
            for z0 in (2.6, 7.4, 13.1, 17.8):   # below the steel bands (build_a2_shaft.py bands, their height varies by 0.35)
                if rng.random() < 0.6:
                    length = rng.uniform(1.0, 2.6)
                    add_decal('rust_band_' + wall, rng.choice(('stain_a', 'stain_b')), wpt(wall, pu + rng.uniform(-0.2, 0.2), 0.6, z0 + 0.1 - length * 0.5), wnorm(wall), UP, rng.uniform(0.25, 0.5), length, 0.4, (0, 0.75, 0, 0.25), RUST_CORE)
            for z0 in [lv[0] - 0.4 for lv in LEVELS] + [20.0]:   # grime streak under each slab line / the wall top
                if rng.random() < 0.8:
                    length = rng.uniform(1.5, 3.5)
                    add_decal('grime_pilaster_' + wall, rng.choice(('stain_a', 'stain_b')), wpt(wall, pu + rng.uniform(-0.15, 0.15), 0.6, z0 - length * 0.5), wnorm(wall), UP, rng.uniform(0.6, 0.85), length, 0.5, (0.1, 0.15, 0, 0.5), (0, 0.2, 0, 0.25), layer=2)


def rule_stains():
    rng = rng_for('stains')
    for wall in ('xmin', 'xmax', 'ymin', 'ymax'):
        u = rng.uniform(0.5, 2.0)
        while u < WALL_LEN[wall] - 0.5:   # from the wall top down
            length = rng.uniform(2.5, 6.0)
            p = wpt(wall, u, 0.0, 20.0 - length * 0.5)
            m = moisture(p, wall)
            if rng.random() < 0.3 + 0.7 * m:
                add_decal('stain_top_' + wall, rng.choice(('stain_a', 'stain_b')), p, wnorm(wall), UP, rng.uniform(0.6, 1.3), length, 0.8, (0.25 * m, 0, 0, 0.55), (0, 0, 0, 0.2), layer=2)
            u += rng.uniform(1.2, 3.0)
    for li, (top, w, segs) in enumerate(LEVELS):   # below each slab, on the wall
        for wall, u0, u1, _, _, _ in segs:
            u = u0 + rng.uniform(0.3, 1.5)
            while u < u1 - 0.3:
                length = rng.uniform(1.2, 3.2)
                p = wpt(wall, u, 0.0, top - 0.4 - length * 0.5)
                m = moisture(p, wall)
                if rng.random() < 0.25 + 0.6 * m:
                    add_decal('stain_slab_l%d_%s' % (li + 1, wall), rng.choice(('stain_a', 'stain_b')), p, wnorm(wall), UP, rng.uniform(0.5, 1.1), length, 0.8, (0.3 * m, 0, 0, 0.5), (0, 0, 0, 0.15), layer=2)
                if rng.random() < moisture(p, wall) * 0.7:
                    q = wpt(wall, u + rng.uniform(-0.5, 0.5), 0.0, top - 0.4 - 0.5)
                    add_decal('mossdrip_slab_l%d_%s' % (li + 1, wall), 'moss_drip_a', q, wnorm(wall), UP, rng.uniform(0.9, 1.5), 1.1, 0.8, (0.9, 0, 0, 0.1), (0.1, 0, 0, 0.1), layer=2)
                u += rng.uniform(1.0, 2.5)


def rule_leaks():
    """Layer 3 water stains at leak points: the LEAK_COUNT wettest spots under the walkway slabs (water runs off the slab
    edge into the wall joint), each a dark stain with moss in its core running down the wall."""
    rng = rng_for('leaks')
    candidates = []
    for li, (top, w, segs) in enumerate(LEVELS):
        for wall, u0, u1, _, _, _ in segs:
            u = u0 + rng.uniform(0.5, 1.5)
            while u < u1 - 0.5:
                length = rng.uniform(1.4, 3.2)
                p = wpt(wall, u, 0.0, top - 0.4 - length * 0.5)
                if not near_door(wall, u, top - 2.0):
                    candidates.append((moisture(p, wall) * rng.uniform(0.6, 1.0), li, wall, p, length, rng.uniform(0.5, 0.9)))
                u += rng.uniform(1.5, 3.0)
    for score, li, wall, p, length, width in sorted(candidates, key=lambda c: -c[0])[:LEAK_COUNT]:
        add_decal('leak_l%d_%s' % (li + 1, wall), rng.choice(('stain_a', 'stain_b')), p, wnorm(wall), UP, width, length, 0.6, (0.35, 0, 0, 0.55), (0.3, 0, 0, 0.2))
        # the leak's water pools on the floor below: a puddle with a dirty rim
        start = p + wnorm(wall) * 0.35
        fall = raycast(start, DOWN, 20.0)
        if fall < 19.0:
            s = rng.uniform(0.6, 1.1)
            add_decal('leakpool_l%d_%s' % (li + 1, wall), 'puddle_a', start + DOWN * fall, UP, wtan(wall), s * 1.3, s, 0.4, (0.1, 0, 0, 0.5))


def rule_moss_floors():
    rng = rng_for('moss_floors')
    for li, (top, w, segs) in enumerate(LEVELS):
        for wall, u0, u1, ra, rb, gaps in segs:
            out = wnorm(wall)
            u = u0 + rng.uniform(0.2, 1.0)
            while u < u1 - 0.2:   # patches on the slab top near the wall and edge
                p = wpt(wall, u, rng.uniform(0.3, w - 0.3), top)
                g = growth(p + UP * 0.5, wall)
                if rng.random() < g * 1.3:
                    s = rng.uniform(0.8, 1.8)
                    add_decal('moss_floor_l%d_%s' % (li + 1, wall), rng.choice(('moss_patch_a', 'moss_patch_b')), p, UP, out, s, s, 0.5, (0.9, 0, 0, 0.1), (0.1, 0, 0, 0.15), layer=2)
                u += rng.uniform(0.6, 1.4)
            u = u0 + 0.8
            while u < u1 - 0.3:   # band along the slab edge (solid at the edge, ragged inward)
                p = wpt(wall, u, w - 0.15, top)
                g = growth(p + UP * 0.3, wall)
                if rng.random() < g * 1.5:
                    add_decal('moss_edge_l%d_%s' % (li + 1, wall), 'edge_band_a', p, UP, out, 1.6, 0.4, 0.5, (0.95, 0, 0, 0.05), layer=2)
                u += rng.uniform(1.0, 1.6)
            u = ra + 0.8
            while u < rb - 0.3:   # rail top bars
                if not any(g0 - 0.5 <= u <= g1 + 0.5 for g0, g1 in gaps):
                    p = wpt(wall, u, w - 0.05, top + 1.0)
                    g = growth(p, wall)
                    if rng.random() < 0.35 + g * 2.0:
                        add_decal('moss_rail_l%d_%s' % (li + 1, wall), rng.choice(('moss_patch_a', 'moss_patch_b')), p, UP, -out, rng.uniform(1.0, 1.8), 0.16, 0.25, (1.0, 0, 0, 0.1), (0.2, 0, 0, 0.1), layer=2)
                        for side in (-out, out):   # both side faces of the bar: solid band at the top, drips below
                            q = wpt(wall, u + rng.uniform(-0.2, 0.2), w - 0.05, top + 0.87)
                            add_decal('moss_railside_l%d_%s' % (li + 1, wall), 'edge_band_a', q, side, UP, rng.uniform(1.2, 1.8), 0.3, 0.16, (1.0, 0, 0, 0.1), (0.15, 0, 0, 0.1), layer=2)
                u += rng.uniform(1.0, 1.7)
            u = u0 + rng.uniform(0.3, 1.0)
            while u < u1 - 0.3:   # wall base, just above the walkway (water pools against the wall)
                p = wpt(wall, u, 0.0, top + 0.18)
                g = growth(p, wall)
                if rng.random() < g * 1.2 and not near_door(wall, u, top):
                    add_decal('moss_base_l%d_%s' % (li + 1, wall), 'edge_band_a', p, out, DOWN, 1.6, 0.45, 0.6, (0.9, 0, 0, 0.1), layer=2)
                u += rng.uniform(1.0, 1.8)


def rule_peel_soot_puddles():
    rng = rng_for('peel_soot_puddles')
    for wall in ('xmin', 'xmax', 'ymin', 'ymax'):
        for pu in range(3, int(WALL_LEN[wall]), 6):   # pilaster faces: chipped ceramic
            z = rng.uniform(0.5, 2.0)
            while z < 19.0:
                if rng.random() < 0.5:
                    s = rng.uniform(0.5, 0.9)
                    add_decal('peel_pilaster_' + wall, rng.choice(('peel_a', 'peel_b')), wpt(wall, pu + rng.uniform(-0.2, 0.2), 0.6, z), wnorm(wall), UP, s, s, 0.4, (0, 0, 0.9, 0), layer=2)
                z += rng.uniform(1.2, 3.0)
        u = rng.uniform(0.5, 3.0)
        while u < WALL_LEN[wall] - 0.5:   # dark walls: rare light patches
            z = rng.uniform(1.0, 19.0)
            if rng.random() < 0.6:
                s = rng.uniform(0.8, 1.8)
                add_decal('peel_wall_' + wall, rng.choice(('peel_a', 'peel_b')), wpt(wall, u, 0.0, z), wnorm(wall), UP, s, s, 0.4, (0, 0, 0.6, 0), layer=2)
            u += rng.uniform(1.2, 3.0)
    add_decal('soot_lamp', 'soot_a', LAMP + np.array([0.0, 0.0, 0.85]), wnorm('ymax'), UP, 1.0, 1.2, 0.8, (0, 0, 0, 0.5))
    for x in (6.5, 6.72):   # rust running down from the lamp bracket
        add_decal('rust_lamp', 'drip_a' if x < 6.6 else 'drip_b', np.array([x, YM, 11.0]), wnorm('ymax'), UP, 0.22, 1.7, 0.4, RUST, RUST_CORE)
    add_decal('soot_d2', 'soot_a', wpt('ymax', 18.6, 0.0, 6.9), wnorm('ymax'), UP, 1.6, 1.4, 0.6, (0, 0, 0, 0.45))
    for li, (top, w, segs) in enumerate(LEVELS):
        for wall, u0, u1, _, _, _ in segs:
            u = u0 + rng.uniform(0.5, 2.0)
            while u < u1 - 0.5:
                p = wpt(wall, u, rng.uniform(0.4, w - 0.3), top)
                if rng.random() < moisture(p, wall) * 0.5:
                    s = rng.uniform(0.7, 1.4)
                    add_decal('puddle_l%d_%s' % (li + 1, wall), 'puddle_a', p, UP, wtan(wall), s, s * 0.8, 0.4, (0.05, 0, 0, 0.45))
                u += rng.uniform(1.5, 3.5)


# ------------------------------------------------------------------ budget check (--budget)
BUDGET_CAMERAS = [('k1_mid_wide', (1.6, 3.0, 11.1), (18, 26, 12.5), 20), ('k2_look_up', (12.5, 6.0, 1.2), (15, 20, 15), 16),
                  ('k3_close_lamp', (8.9, 26.5, 11.55), (5.75, 29.8, 10.75), 24)]   # mirror of build_a2_shaft.py make_cam


def load_decal_mask():
    """R channel of the decal atlas, 0..1 (pure-Python PNG decoder of tools/concept-compare.py: RGB rows)."""
    helpers = {}
    source = open(os.path.join(ROOT, 'tools', 'concept-compare.py'), encoding='utf-8').read()
    exec(source.rsplit('main()', 1)[0], helpers)
    width, height, rows = helpers['load_png'](os.path.join(ROOT, 'testbed', 'assets', 'dressing', 'decal_atlas.png'))
    return np.frombuffer(b''.join(rows), np.uint8).reshape(height, width, 3)[:, :, 0] / 255.0


def budget():
    """Per camera (16:9, ray grid 160x90): decals on screen, screen coverage of the decal masks and overlap layers."""
    mask = load_decal_mask()
    height, width = mask.shape
    rects = {name: [float(v) for v in TILE[name]['rect'].split()] for name in TILE if TILE[name].get('atlas') == 'decal'}
    count = len(DECALS)
    P = np.array([d[2] for d in DECALS]); N = np.array([d[3] for d in DECALS])
    Y = np.array([unit(d[4] - d[3] * np.dot(d[4], d[3])) for d in DECALS]); X = np.cross(Y, N)
    S = np.array([(d[5], d[6], d[7]) for d in DECALS]); R = np.array([rects[d[1]] for d in DECALS])
    gw, gh = 160, 90
    for name, pos, target, lens in BUDGET_CAMERAS:
        pos = np.array(pos, float); f = unit(np.array(target, float) - pos)
        r = unit(np.cross(f, UP)); u = np.cross(r, f)
        half_w = 18.0 / lens; half_h = half_w * 9 / 16
        layers = np.zeros((gh, gw), int); touched = np.zeros(count, bool)
        for j in range(gh):
            for i in range(gw):
                d = unit(f + r * half_w * ((i + 0.5) / gw * 2 - 1) + u * half_h * (1 - (j + 0.5) / gh * 2))
                t, tri = raycast_hit(pos, d)
                if tri < 0:
                    continue
                q = pos + d * t
                n = unit(np.cross(E1[tri], E2[tri]))
                if np.dot(n, d) > 0:
                    n = -n
                rel = q - P
                lx = np.einsum('ij,ij->i', rel, X) / S[:, 0]; ly = np.einsum('ij,ij->i', rel, Y) / S[:, 1]; lz = np.einsum('ij,ij->i', rel, N) / S[:, 2]
                inside = (np.abs(lx) <= 0.5) & (np.abs(ly) <= 0.5) & (np.abs(lz) <= 0.5) & (N @ n > 0.15)
                if not inside.any():
                    continue
                k = np.nonzero(inside)[0]
                px = (R[k, 0] + (lx[k] + 0.5) * R[k, 2]).astype(int).clip(0, width - 1)
                py = (R[k, 1] + (0.5 - ly[k]) * R[k, 3]).astype(int).clip(0, height - 1)
                hit = mask[py, px] > 0.02
                layers[j, i] = int(hit.sum())
                touched[k[hit]] = True
        covered = layers > 0
        print('budget %-14s on screen %4d  coverage %5.1f %%  overlap max %d  >3 layers %.2f %% of covered' % (
            name, touched.sum(), 100 * covered.mean(), layers.max(), 100 * (layers > 3).sum() / max(covered.sum(), 1)))


def raycast_hit(origin, direction, tmax=80.0):
    """Like raycast, also returning the triangle index (-1 = miss)."""
    p = np.cross(direction, E2)
    det = np.einsum('ij,ij->i', E1, p)
    ok = np.abs(det) > 1e-9
    inv = np.where(ok, 1.0 / np.where(ok, det, 1.0), 0.0)
    s = origin - V0
    u = np.einsum('ij,ij->i', s, p) * inv
    q = np.cross(s, E1)
    v = (q @ direction) * inv
    t = np.einsum('ij,ij->i', E2, q) * inv
    hit = ok & (u >= 0) & (v >= 0) & (u + v <= 1) & (t > 1e-4) & (t < tmax)
    if not hit.any():
        return tmax, -1
    index = int(np.argmin(np.where(hit, t, np.inf)))
    return float(t[index]), index


# ------------------------------------------------------------------ write
MATERIALS = {
    # name: row, row2, row2_weight, alpha_cutoff, wrap, wind, avg_color
    'leaf': ('leaf', 'root', 1, 0.45, 0.5, 1, 'C4C4C4'),
    'leaf_dry': ('leaf_dry', 'root', 1, 0.45, 0.5, 1, 'C4C4C4'),
    'litter': ('dust', 'leaf_dry', 1, 0.5, 0.2, 0, 'C4C4C4'),
    'root': ('root', 'root', 1, 0.45, 0.4, 0.8, 'C4C4C4'),
}


# Density gates read by the engine at load from the baked moisture field (DressingFile.cs header, MoistureData): the
# share of a group kept = saturate((moisture - lo) / (hi - lo)). The thresholds sit below the moisture of every item this
# script places, so today nothing is thinned; drying a place with a moisture source fades its leaks and thins its ivy
# without running this script again.
GATES = {
    'moisture.decal.leak': (0.35, 0.7),
    'moisture.decal.leakpool': (0.3, 0.65),
    'moisture.decal.puddle': (0.1, 0.3),
    'moisture.foliage.fringe': (0.02, 0.15),
    'moisture.foliage.ivy': (0.02, 0.15),
}


def fmt(x):
    s = '%.3f' % x
    s = s.rstrip('0').rstrip('.') if '.' in s else s
    return '0' if s in ('-0', '') else s


def vec(v):
    return ' '.join(fmt(c) for c in gl(v))


def main():
    for rule in (rule_walkway_edges, rule_stair_undersides, rule_wall_tops, rule_brackets, rule_wall_ivy,
                 rule_walkway_plants, rule_floor_plants, rule_brick_holes, rule_litter, rule_rail_drapes, rule_ledge_blocks, rule_moss_fringe, rule_foreground,
                 rule_rust, rule_stains, rule_leaks, rule_moss_floors, rule_peel_soot_puddles):
        before = (len(FOLIAGE), len(DECALS))
        rule()
        print('%-24s foliage %5d  decals %5d' % (rule.__name__, len(FOLIAGE) - before[0], len(DECALS) - before[1]))
    lines = {
        'dressing.decal_atlas': 'dressing/decal_atlas.png',
        'dressing.foliage_atlas': 'dressing/foliage_atlas.png',
        'dressing.tiles': 'dressing/atlas.tiles',
    }
    for name, (row, row2, w2, cutoff, wrap, wind, avg) in MATERIALS.items():
        p = 'material.%s.' % name
        lines[p + 'row'] = row
        lines[p + 'row2'] = row2
        lines[p + 'row2_weight'] = fmt(w2)
        lines[p + 'alpha_cutoff'] = fmt(cutoff)
        lines[p + 'wrap'] = fmt(wrap)
        lines[p + 'wind'] = fmt(wind)
        lines[p + 'avg_color'] = avg
    for key, (lo, hi) in GATES.items():
        lines[key] = '%s %s' % (fmt(lo), fmt(hi))
    counters = {}
    for group, kind, material, tile, p, a, n, w, h, bend, lum in FOLIAGE:
        counters[group] = counters.get(group, 0) + 1
        key = 'foliage.%s.%04d' % (group, counters[group])
        lines[key] = ' '.join([kind, material, tile, vec(p), vec(a), vec(n), fmt(w), fmt(h), fmt(bend), fmt(lum)])
    counters = {}
    for group, tile, p, n, u, w, h, depth, weights, core in DECALS:
        counters[group] = counters.get(group, 0) + 1
        key = 'decal.%s.%04d' % (group, counters[group])
        lines[key] = ' '.join([tile, vec(p), vec(n), vec(u), fmt(w), fmt(h), fmt(depth)] + [fmt(c) for c in weights] + [fmt(c) for c in core])
    header = ('# ZEngine scene dressing. Format: src/ZEngine.Render/Dressing/DressingFile.cs header comment.\n'
              '# Generated by testbed/greybox/dress_a2_shaft.py (SEED %d); entries may be edited by hand or by tools.\n' % SEED)
    body = ''.join('%s = %s\n' % (k, lines[k]) for k in sorted(lines))
    common.write_bytes(OUT, (header + body).encode('utf-8'))
    print('wrote %s: %d foliage, %d decals, %d triangles cast against' % (OUT, len(FOLIAGE), len(DECALS), len(TRIS)))
    if '--budget' in sys.argv:
        budget()


if __name__ == '__main__':
    main()
