"""Procedural dressing atlases for the ZEngine testbed.

Paints two stylized texture atlases with numpy only (no PIL / scipy):

  testbed/assets/dressing/foliage_atlas.png  2048x2048 RGBA8, linear data
      R = luminance in three flat plateaus (0.30 / 0.55 / 0.85)
      G = secondary mask (1 = stem / root / dry material, engine colours it brown)
      B = 0, A = coverage (RGB/G dilated into the transparent area)
  testbed/assets/dressing/decal_atlas.png    1024x1024 RGBA8, linear data
      R = intensity mask in flat plateaus (0.45 / 0.75 / 1.0), G = core mask, B = 0, A = R
  testbed/assets/dressing/atlas.tiles        key = value tile index (rect, pivot, world size)
  testbed/dressing/atlas_preview.png         contact sheet for humans (tinted, over grey / dark)

Every tile is rendered at 4x supersampling and box-filtered down; each tile seeds its own
numpy Generator from a fixed integer, so the output is byte-identical on every run.

Run:
  python -I testbed/dressing/gen_atlas.py
"""
import os
import struct
import time
import zlib

import numpy as np

# ----------------------------------------------------------------------------- tile table
# name, atlas, rect (x, y, w, h), pivot kind, world size (m), painter, seed, painter kwargs
TILES = [
    ("vine_a",       "foliage", (16, 16, 128, 512),   "hanging",  (0.5, 2.0),  "vine",       101, dict(length=0.95)),
    ("vine_b",       "foliage", (160, 16, 128, 512),  "hanging",  (0.5, 2.0),  "vine",       102, dict(length=0.86)),
    ("vine_c",       "foliage", (304, 16, 128, 512),  "hanging",  (0.5, 2.0),  "vine",       103, dict(length=0.70)),
    ("roots_a",      "foliage", (448, 16, 128, 512),  "hanging",  (0.4, 1.6),  "roots",      111, {}),
    ("roots_b",      "foliage", (592, 16, 128, 512),  "hanging",  (0.4, 1.6),  "roots",      112, {}),
    ("moss_hang_a",  "foliage", (736, 16, 128, 384),  "hanging",  (0.4, 1.2),  "moss_hang",  121, {}),
    ("moss_hang_b",  "foliage", (880, 16, 128, 384),  "hanging",  (0.4, 1.2),  "moss_hang",  122, {}),
    ("rag_a",        "foliage", (1024, 16, 128, 256), "hanging",  (0.3, 0.6),  "rag",        131, {}),
    ("shards_a",     "foliage", (1168, 16, 128, 128), "flat",     (0.35, 0.35), "shards",    141, {}),
    ("fern_a",       "foliage", (16, 560, 256, 256),  "standing", (0.9, 0.9),  "fern",       151, dict(fronds=7)),
    ("fern_b",       "foliage", (288, 560, 256, 256), "standing", (0.9, 0.9),  "fern",       152, dict(fronds=9)),
    ("weed_a",       "foliage", (560, 560, 256, 256), "standing", (0.6, 0.6),  "weed",       161, {}),
    ("bush_a",       "foliage", (832, 560, 256, 256), "standing", (0.8, 0.8),  "bush",       171, {}),
    ("bush_b",       "foliage", (1104, 560, 256, 256), "standing", (0.8, 0.8), "bush",       172, {}),
    ("ivy_wall_a",   "foliage", (1376, 560, 256, 256), "flat",    (1.0, 1.0),  "ivy_wall",   181, {}),
    ("ivy_wall_b",   "foliage", (1648, 560, 256, 256), "flat",    (1.0, 1.0),  "ivy_wall",   182, {}),
    ("litter_a",     "foliage", (16, 832, 256, 256),  "flat",     (0.8, 0.8),  "litter",     191, {}),
    ("fringe_a",     "foliage", (288, 832, 512, 128), "hanging",  (1.6, 0.4),  "fringe",     201, {}),
    ("fringe_b",     "foliage", (816, 832, 512, 128), "hanging",  (1.6, 0.4),  "fringe",     202, {}),

    ("stain_a",      "decal",   (8, 8, 128, 512),     "flat",     (0.6, 2.4),  "stain",      301, {}),
    ("stain_b",      "decal",   (152, 8, 128, 512),   "flat",     (0.6, 2.4),  "stain",      302, {}),
    ("moss_patch_a", "decal",   (296, 8, 256, 256),   "flat",     (1.2, 1.2),  "moss_patch", 311, {}),
    ("moss_patch_b", "decal",   (568, 8, 256, 256),   "flat",     (1.2, 1.2),  "moss_patch", 312, {}),
    ("drip_a",       "decal",   (840, 8, 64, 256),    "flat",     (0.25, 1.0), "drip",       321, dict(length=1.0, streaks=2)),
    ("drip_b",       "decal",   (920, 8, 64, 256),    "flat",     (0.25, 1.0), "drip",       322, dict(length=0.8, streaks=3)),
    ("drip_c",       "decal",   (840, 280, 64, 256),  "flat",     (0.25, 1.0), "drip",       323, dict(length=0.6, streaks=1)),
    ("drip_d",       "decal",   (920, 280, 64, 256),  "flat",     (0.25, 1.0), "drip",       324, dict(length=0.45, streaks=2)),
    ("moss_drip_a",  "decal",   (296, 280, 256, 256), "flat",     (1.2, 1.2),  "moss_drip",  331, {}),
    ("peel_a",       "decal",   (568, 280, 256, 256), "flat",     (0.8, 0.8),  "peel",       341, {}),
    ("peel_b",       "decal",   (296, 552, 256, 256), "flat",     (0.8, 0.8),  "peel",       342, {}),
    ("soot_a",       "decal",   (568, 552, 256, 256), "flat",     (1.0, 1.0),  "soot",       351, {}),
    ("puddle_a",     "decal",   (8, 536, 256, 256),   "flat",     (1.2, 1.2),  "puddle",     361, {}),
    ("edge_band_a",  "decal",   (8, 824, 512, 128),   "flat",     (1.6, 0.4),  "edge_band",  371, {}),
]
ATLAS_SIZE = {"foliage": 2048, "decal": 1024}
PIVOTS = {"hanging": (0.5, 0.0), "standing": (0.5, 1.0), "flat": (0.5, 0.5)}
# decal edge raggedness: domain warp octaves (cell px, amplitude px) per painter
WARP = {"drip": ((14, 0.9), (5, 0.35)), "stain": ((10, 1.8), (4, 0.6)), "puddle": ((36, 4.0),),
        "peel": ((9, 1.5), (3.5, 0.5)), "moss_patch": ((14, 5.0), (5, 1.6))}
WARP_DEFAULT = ((9, 2.4), (3.5, 0.8))

SS = 4                                  # supersampling factor per axis
DARK, MID, LIGHT = 0.30, 0.55, 0.85     # foliage luminance plateaus
LIGHT_DIR = np.array([-0.45, -0.89])    # towards the light (upper left, image coords y down)
TAU = 2.0 * np.pi

HERE = os.path.dirname(os.path.abspath(__file__))
TESTBED = os.path.dirname(HERE)
OUT_DIR = os.path.join(TESTBED, "assets", "dressing")


# ----------------------------------------------------------------------------- geometry helpers
def catmull(pts, n=6):
    """Open Catmull-Rom curve through pts, n samples per span."""
    p = np.asarray(pts, float)
    p = np.vstack([2 * p[0] - p[1], p, 2 * p[-1] - p[-2]])
    t = np.linspace(0, 1, n, endpoint=False)[:, None]
    out = []
    for i in range(1, len(p) - 2):
        p0, p1, p2, p3 = p[i - 1], p[i], p[i + 1], p[i + 2]
        out.append(0.5 * (2 * p1 + (p2 - p0) * t + (2 * p0 - 5 * p1 + 4 * p2 - p3) * t ** 2 + (3 * p1 - p0 - 3 * p2 + p3) * t ** 3))
    out.append(p[-2][None])
    return np.vstack(out)


def bulge(pts, amount=0.05):
    """Straight polygon edges pushed slightly outward (keeps sharp lobe tips)."""
    p = np.asarray(pts, float)
    out = [p[0]]
    for a, b in zip(p[:-1], p[1:]):
        d = b - a
        n = np.array([-d[1], d[0]])
        if n[1] < 0:
            n = -n
        for f in (1 / 3, 2 / 3):
            out.append(a + d * f + n * amount * np.sin(np.pi * f))
        out.append(b)
    return np.array(out)


def rotate(v, a):
    c, s = np.cos(a), np.sin(a)
    return np.array([c * v[0] - s * v[1], s * v[0] + c * v[1]])


def unit(a):
    return np.array([np.cos(a), np.sin(a)])


def blob_poly(c, r, rng, amp=0.16, sx=1.0, sy=1.0):
    """Irregular closed blob outline (low harmonic radius jitter)."""
    n = max(18, int(r * 1.8))
    th = np.linspace(0, TAU, n, endpoint=False)
    rr = np.ones(n)
    for k in (2, 3, 4, 5):
        rr += amp * rng.uniform(0.3, 1.0) / (k - 1) * np.sin(k * th + rng.uniform(0, TAU))
    return np.stack([c[0] + r * rr * np.cos(th) * sx, c[1] + r * rr * np.sin(th) * sy], 1)


def walk(start, heading, length, rng, step=2.0, turn_sd=0.08, centre=None, radius=1e9, pull=0.2):
    """Smooth random walk polyline; steers back towards centre when it leaves radius."""
    p = np.array(start, float)
    pts = [p.copy()]
    th = heading
    for _ in range(int(length / step)):
        th += rng.normal(0, turn_sd)
        if centre is not None and np.hypot(*(p - centre)) > radius:
            to_c = np.arctan2(centre[1] - p[1], centre[0] - p[0])
            th += pull * np.arctan2(np.sin(to_c - th), np.cos(to_c - th))
        p = p + step * unit(th)
        pts.append(p.copy())
    return np.array(pts)


def tangents(pts):
    d = np.gradient(pts, axis=0)
    return d / np.maximum(np.hypot(d[:, 0], d[:, 1]), 1e-9)[:, None]


def ribbon(center, half):
    """Closed polygon around a centre line with per-point half widths; returns (left, right)."""
    t = tangents(center)
    n = np.stack([-t[:, 1], t[:, 0]], 1)
    return center + n * half[:, None], center - n * half[:, None]


# ----------------------------------------------------------------------------- leaves
# half outlines in (u along midrib 0..1, v across), from attach point to tip; smooth = spline
LEAF_SHAPES = {
    "ovate": (((0, 0), (0.03, 0.20), (0.20, 0.40), (0.48, 0.42), (0.76, 0.26), (1, 0)), True),
    "heart": (((0, 0), (-0.10, 0.13), (-0.07, 0.35), (0.12, 0.48), (0.42, 0.45), (0.73, 0.27), (1, 0)), True),
    "pinna": (((0, 0), (0.10, 0.24), (0.42, 0.34), (0.78, 0.20), (1, 0)), True),
    "lance": (((0, 0), (0.08, 0.14), (0.35, 0.22), (0.70, 0.16), (1, 0)), True),
    "ivy5": (((0, 0), (-0.09, 0.11), (-0.03, 0.44), (0.15, 0.31), (0.31, 0.56), (0.47, 0.25), (1, 0)), False),
    "ivy3": (((0, 0), (-0.09, 0.13), (0.06, 0.40), (0.30, 0.52), (0.46, 0.22), (1, 0)), False),
}


def leaf(base, angle, length, rng, shape="ovate", aspect=1.0, bend=0.0, jitter=0.03, curl=(1.0, 1.0)):
    """Leaf as two half polygons split along a (bent) midrib: [(poly, outward normal), ...]."""
    ctrl0, smooth = LEAF_SHAPES[shape]
    ctrl0 = np.array(ctrl0, float)
    d = unit(angle)
    n = np.array([-d[1], d[0]])
    base = np.asarray(base, float)

    def to_world(uv):
        u, v = uv[:, 0], uv[:, 1] * aspect
        m = u[:, None] * d + (bend * u * u)[:, None] * n
        t = d[None, :] + (2 * bend * u)[:, None] * n
        t /= np.hypot(t[:, 0], t[:, 1])[:, None]
        nn = np.stack([-t[:, 1], t[:, 0]], 1)
        return base + length * (m + v[:, None] * nn)

    rib = np.stack([np.linspace(1, 0, 10), np.zeros(10)], 1)
    halves = []
    for k, side in enumerate((1.0, -1.0)):
        c = ctrl0.copy()
        c[1:-1] += rng.uniform(-jitter, jitter, (len(c) - 2, 2))
        c[:, 1] *= curl[k]
        outline = catmull(c) if smooth else bulge(c)
        outline[:, 1] *= side
        halves.append((to_world(np.vstack([outline, rib[1:]])), side * n))
    return halves


def leaf_bbox(halves):
    p = np.vstack([h[0] for h in halves])
    return p.min(0), p.max(0)


def fits(halves, w, h, margin=2.0):
    lo, hi = leaf_bbox(halves)
    return lo[0] >= margin and lo[1] >= margin and hi[0] <= w - margin and hi[1] <= h - margin


def fitted_leaf(cv, base, angle, length, rng, margin=3.0, **kw):
    """Shrink a leaf until it stays inside the tile; None when it cannot fit."""
    for _ in range(8):
        hv = leaf(base, angle, length, rng, **kw)
        if fits(hv, cv.w, cv.h, margin):
            return hv
        length *= 0.85
    return None


# ----------------------------------------------------------------------------- foliage canvas
class Canvas:
    """Supersampled painter's canvas: coverage + R + G, shapes overwrite what is below."""

    def __init__(self, w, h):
        self.w, self.h = w, h
        self.W, self.H = w * SS, h * SS
        self.cov = np.zeros((self.H, self.W), bool)
        self.r = np.zeros((self.H, self.W), np.float32)
        self.g = np.zeros((self.H, self.W), np.float32)

    def window(self, xmin, ymin, xmax, ymax):
        x0, x1 = max(int(np.floor(xmin * SS)), 0), min(int(np.ceil(xmax * SS)) + 1, self.W)
        y0, y1 = max(int(np.floor(ymin * SS)), 0), min(int(np.ceil(ymax * SS)) + 1, self.H)
        if x1 <= x0 or y1 <= y0:
            return None
        return x0, y0, (np.arange(x0, x1) + 0.5) / SS, (np.arange(y0, y1) + 0.5) / SS

    def paint(self, m, r, g=0.0):
        if m is None:
            return
        y0, x0, a = m
        sl = (slice(y0, y0 + a.shape[0]), slice(x0, x0 + a.shape[1]))
        self.cov[sl] |= a
        self.r[sl][a] = r
        self.g[sl][a] = g

    def paint_leaf(self, halves, hi, lo, rng, g=0.0, light=LIGHT_DIR, var=0.03):
        """Better lit half gets hi, the other lo; small per-leaf variation."""
        if halves is None:
            return
        dv = rng.uniform(-var, var)
        lit = [float(np.dot(n, light)) for _, n in halves]
        order = (hi, lo) if lit[0] >= lit[1] else (lo, hi)
        for (poly, _), tone in zip(halves, order):
            self.paint(m_poly(self, poly), tone + dv, g)

    def resolve(self):
        """Box-downsample to (A, R, G) with R/G un-premultiplied, then dilate into A = 0."""
        h, w = self.h, self.w
        cov = self.cov.reshape(h, SS, w, SS).astype(np.float32)
        a = cov.mean((1, 3))
        rs = (self.r * self.cov).reshape(h, SS, w, SS).sum((1, 3))
        gs = (self.g * self.cov).reshape(h, SS, w, SS).sum((1, 3))
        n = cov.sum((1, 3))
        safe = np.maximum(n, 1)
        r, g = rs / safe, gs / safe
        r, g = dilate(r, g, n > 0, 8)
        return a, r, g


def dilate(r, g, known, steps):
    """Grow known values outward by averaging known 8-neighbours; remaining holes get the mean."""
    r, g, known = r.copy(), g.copy(), known.copy()
    if not known.any():
        return r, g
    for _ in range(steps):
        rp, gp, kp = (np.pad(x, 1, mode="edge") for x in (r * known, g * known, known.astype(np.float32)))
        h, w = r.shape
        sr = np.zeros_like(r)
        sg = np.zeros_like(g)
        sk = np.zeros_like(r)
        for dy in (0, 1, 2):
            for dx in (0, 1, 2):
                if dy == 1 and dx == 1:
                    continue
                sr += rp[dy:dy + h, dx:dx + w]
                sg += gp[dy:dy + h, dx:dx + w]
                sk += kp[dy:dy + h, dx:dx + w]
        grow = (~known) & (sk > 0)
        r[grow] = sr[grow] / sk[grow]
        g[grow] = sg[grow] / sk[grow]
        known |= grow
    r[~known] = r[known].mean()
    g[~known] = 0.0
    return r, g


# ----------------------------------------------------------------------------- masks
def m_poly(cv, pts):
    """Even-odd filled polygon -> (y0, x0, bool array) restricted to its bbox."""
    pts = np.asarray(pts, float)
    win = cv.window(pts[:, 0].min(), pts[:, 1].min(), pts[:, 0].max(), pts[:, 1].max())
    if win is None:
        return None
    x0, y0, xs, ys = win
    inside = np.zeros((len(ys), len(xs)), bool)
    xa, ya = pts[:, 0], pts[:, 1]
    xb, yb = np.roll(xa, -1), np.roll(ya, -1)
    for i in range(len(pts)):
        if ya[i] == yb[i]:
            continue
        rows = (ya[i] > ys) != (yb[i] > ys)
        if not rows.any():
            continue
        xint = xa[i] + (ys[rows] - ya[i]) * (xb[i] - xa[i]) / (yb[i] - ya[i])
        inside[rows] ^= xs[None, :] < xint[:, None]
    return y0, x0, inside


def m_stroke(cv, pts, radii):
    """Union of capsules along a polyline with linearly varying radius."""
    pts = np.asarray(pts, float)
    radii = np.broadcast_to(np.asarray(radii, float), (len(pts),))
    rm = radii.max()
    win = cv.window(pts[:, 0].min() - rm, pts[:, 1].min() - rm, pts[:, 0].max() + rm, pts[:, 1].max() + rm)
    if win is None:
        return None
    x0, y0, xs, ys = win
    out = np.zeros((len(ys), len(xs)), bool)
    for i in range(len(pts) - 1):
        p, q = pts[i], pts[i + 1]
        ra, rb = radii[i], radii[i + 1]
        r = max(ra, rb)
        bx0 = max(int(np.floor((min(p[0], q[0]) - r) * SS)) - x0, 0)
        bx1 = min(int(np.ceil((max(p[0], q[0]) + r) * SS)) + 1 - x0, len(xs))
        by0 = max(int(np.floor((min(p[1], q[1]) - r) * SS)) - y0, 0)
        by1 = min(int(np.ceil((max(p[1], q[1]) + r) * SS)) + 1 - y0, len(ys))
        if bx1 <= bx0 or by1 <= by0:
            continue
        sx, sy = xs[bx0:bx1][None, :], ys[by0:by1][:, None]
        d = q - p
        l2 = max(float(d @ d), 1e-9)
        t = np.clip(((sx - p[0]) * d[0] + (sy - p[1]) * d[1]) / l2, 0, 1)
        dist2 = (sx - p[0] - t * d[0]) ** 2 + (sy - p[1] - t * d[1]) ** 2
        rr = ra + t * (rb - ra)
        out[by0:by1, bx0:bx1] |= dist2 < rr * rr
    return y0, x0, out


def m_disk(cv, c, r):
    win = cv.window(c[0] - r, c[1] - r, c[0] + r, c[1] + r)
    if win is None:
        return None
    x0, y0, xs, ys = win
    return y0, x0, (xs[None, :] - c[0]) ** 2 + (ys[:, None] - c[1]) ** 2 < r * r


def m_and(a, b):
    if a is None or b is None:
        return None
    ay, ax, aa = a
    by, bx, ba = b
    y0, x0 = max(ay, by), max(ax, bx)
    y1, x1 = min(ay + aa.shape[0], by + ba.shape[0]), min(ax + aa.shape[1], bx + ba.shape[1])
    if y1 <= y0 or x1 <= x0:
        return None
    return y0, x0, aa[y0 - ay:y1 - ay, x0 - ax:x1 - ax] & ba[y0 - by:y1 - by, x0 - bx:x1 - bx]


# ----------------------------------------------------------------------------- foliage painters
def tone_pair(cls):
    return {"front": (LIGHT, MID), "mid": (MID, DARK), "back": (DARK, DARK)}[cls]


def paint_vine(cv, rng, length=0.9):
    w, h = cv.w, cv.h
    end = length * h - 4
    step = 2.0
    cx = w / 2
    ph = rng.uniform(0, TAU, 3)
    lam = rng.uniform(120, 170), rng.uniform(45, 70)
    curl_dir = rng.choice([-1.0, 1.0])
    p = np.array([cx, 0.0])
    pts = [p.copy()]
    s = 0.0
    while s < end:
        t = s / end
        th = np.pi / 2 + (0.18 + 0.25 * t) * np.sin(TAU * s / lam[0] + ph[0]) + 0.12 * np.sin(TAU * s / lam[1] + ph[1])
        th += 0.012 * (p[0] - cx)
        th += curl_dir * 1.4 * max(0.0, (t - 0.86) / 0.14) ** 2
        p = p + step * unit(th)
        s += step
        pts.append(p.copy())
    stem = np.array(pts)
    tt = np.linspace(0, 1, len(stem))
    radii = 2.0 - 0.8 * tt

    # leaf nodes: dense and big at the top, sparse and small below, bare tip
    nodes = []
    s, side = rng.uniform(4, 10), rng.choice([-1.0, 1.0])
    while s < end * 0.97:
        t = s / end
        if t < 0.84 or (t < 0.93 and rng.uniform() < 0.5):
            nodes.append((s, t, side))
            side = -side
        s += 15 + 34 * t + rng.uniform(-4, 6)

    leaves = {"back": [], "mid": [], "front": []}
    for s, t, side in nodes:
        k = min(int(s / step), len(stem) - 1)
        at = stem[k]
        if t < 0.3:
            count = rng.integers(3, 5)
        elif t < 0.65:
            count = rng.integers(2, 4)
        else:
            count = rng.integers(1, 3)
        if t > 0.84:
            count = 1
        for j in range(count):
            sd = side if j % 2 == 0 else -side
            if j >= 2:
                sd = rng.choice([-1.0, 1.0])
            size = (30 - 16 * t) * rng.uniform(0.82, 1.08) * (0.78 if j >= 2 else 1.0)
            if t > 0.84:
                size = rng.uniform(10, 13)
            ang = np.pi / 2 - sd * rng.uniform(0.55, 1.4)
            pet_dir = ang - sd * 0.35
            pet = rng.uniform(4, 8)
            base = at + pet * unit(pet_dir)
            hv = fitted_leaf(cv, base, ang, size, rng, shape="heart", aspect=rng.uniform(0.9, 1.1), bend=rng.uniform(-0.12, 0.12))
            if hv is None:
                continue
            roll = rng.uniform()
            cls = "front" if roll < 0.55 - 0.15 * t else ("mid" if roll < 0.85 else "back")
            if j >= 2:
                cls = "back"
            leaves[cls].append((at, base, hv))

    def draw(cls):
        for at, base, hv in leaves[cls]:
            cv.paint(m_stroke(cv, [at, base], [1.1, 0.9]), DARK, 1.0)
            hi, lo = tone_pair(cls)
            cv.paint_leaf(hv, hi, lo, rng)

    draw("back")
    cv.paint(m_stroke(cv, stem, radii), MID, 1.0)
    draw("mid")
    draw("front")


def paint_roots(cv, rng):
    w, h = cv.w, cv.h
    n = int(rng.integers(3, 7))
    lam = rng.uniform(80, 120)
    ph0 = rng.uniform(0, TAU)
    ys = np.arange(0.0, h - 6, 2.0)
    centre = w / 2 + 9 * np.sin(TAU * ys / rng.uniform(260, 380) + ph0) * np.minimum(1, ys / 60)
    chunks = []
    for i in range(n):
        phase = TAU * i / n + rng.uniform(-0.4, 0.4)
        amp = rng.uniform(6, 13)
        length = rng.uniform(0.45, 0.97) * (h - 10)
        if i == 0:
            length = rng.uniform(0.88, 0.97) * (h - 10)
        k = int(np.searchsorted(ys, length))
        y = ys[:k]
        ang = TAU * y / lam + phase
        spread = 1 + 0.6 * y / h
        root_x = rng.uniform(-14, 14) * np.maximum(0, 1 - y / 90) ** 2
        x = centre[:k] + amp * spread * np.sin(ang) * np.minimum(1, 0.3 + y / 50) + root_x
        pts = np.stack([x, y], 1)
        r = 1.55 - 0.7 * np.linspace(0, 1, k)
        z = np.cos(ang)
        seg = 6
        for a in range(0, k - 1, seg):
            b = min(a + seg + 1, k)
            chunks.append((float(z[a:b].mean()), pts[a:b], r[a:b]))
        for _ in range(rng.integers(1, 4)):
            j = int(rng.integers(k // 5, max(k // 5 + 1, k - 4)))
            sd = rng.choice([-1.0, 1.0])
            hl = rng.uniform(7, 16)
            hair = walk(pts[j], np.pi / 2 - sd * rng.uniform(0.5, 1.0), hl, rng, step=2.0, turn_sd=0.15)
            chunks.append((float(z[j]) - 0.01, hair, np.linspace(0.85, 0.65, len(hair))))
    for zval, pts, r in sorted(chunks, key=lambda c: c[0]):
        cv.paint(m_stroke(cv, pts, r), MID if zval > 0 else DARK, 1.0)


def lump(cv, c, r, rng, light=True, shadow=True):
    """Cel-shaded lump: dark drop shadow, mid body, light cap toward the light."""
    body = blob_poly(c, r, rng, amp=0.2)
    if shadow:
        cv.paint(m_poly(cv, body + [1.5, 0.35 * r]), DARK)
    cv.paint(m_poly(cv, body), MID)
    if light:
        cap = blob_poly(np.asarray(c) + [-0.28 * r, -0.45 * r], 0.66 * r, rng, amp=0.2)
        cv.paint(m_and(m_poly(cv, body), m_poly(cv, cap)), LIGHT)


def strand(start, length, r0, rng, heading=np.pi / 2, turn_sd=0.05, tip=0.8, damp=0.12):
    """Hanging strand: heading sways around its rest direction instead of drifting away."""
    p = np.array(start, float)
    pts = [p.copy()]
    th = heading
    for _ in range(max(2, int(length / 2.0))):
        th += rng.normal(0, turn_sd) + damp * (heading - th)
        p = p + 2.0 * unit(th)
        pts.append(p.copy())
    pts = np.array(pts)
    t = np.linspace(0, 1, len(pts))
    return pts, tip + (r0 - tip) * (1 - t) ** 1.3


def paint_moss_hang(cv, rng):
    w, h = cv.w, cv.h
    cx = w / 2 + rng.uniform(-6, 6)
    strands = []
    for _ in range(rng.integers(22, 30)):
        off = rng.uniform(-1, 1)
        x0 = cx + off * 38
        y0 = rng.uniform(24, 56) + 10 * abs(off)
        length = (h - 10 - y0) * rng.uniform(0.2, 1.0) ** 1.1 * (1 - 0.45 * abs(off))
        head = np.pi / 2 - 0.04 * off + rng.uniform(-0.05, 0.05)
        pts, r = strand((x0, y0), length, rng.uniform(2.0, 4.2), rng, heading=head, turn_sd=0.06, damp=0.15)
        cls = "back" if rng.uniform() < 0.45 else "mid"
        strands.append((cls, pts, r))
        if rng.uniform() < 0.4 and len(pts) > 24:      # forked tip
            j = int(len(pts) * rng.uniform(0.35, 0.65))
            sub, rs = strand(pts[j], (len(pts) - j) * rng.uniform(1.0, 1.6), r[j] * 0.8, rng, heading=np.pi / 2 + rng.uniform(-0.3, 0.3), damp=0.15)
            strands.append((cls, sub, rs))
    for _, pts, _ in strands:
        pts[:, 0] = np.clip(pts[:, 0], 8, w - 8)
    lumps = []
    for _ in range(rng.integers(14, 19)):
        t = rng.uniform() ** 0.9
        lumps.append(((np.clip(cx + rng.uniform(-1, 1) * (50 - 22 * t), 15, w - 15), 4 + 54 * t), rng.uniform(10, 17) * (1 - 0.3 * t)))
    lumps.sort(key=lambda l: -l[0][1])
    for cls, pts, r in strands:
        if cls == "back":
            cv.paint(m_stroke(cv, pts, r), DARK)
    for c, r in lumps:
        cv.paint(m_poly(cv, blob_poly(c, r, rng) + [1, 0.35 * r]), DARK)
    for cls, pts, r in strands:
        if cls == "mid":
            cv.paint(m_stroke(cv, pts, r), MID)
    for c, r in lumps:
        lump(cv, c, r, rng, light=c[1] < 36, shadow=False)


def paint_fringe(cv, rng):
    w, h = cv.w, cv.h
    strands = []
    x = rng.uniform(8, 20)
    while x < w - 14:
        width = rng.uniform(14, 44)
        n = int(rng.integers(2, 7))
        longest = rng.uniform(25, 110)
        for _ in range(n):
            sx = np.clip(x + rng.uniform(0, width), 10, w - 10)
            length = min(longest * rng.uniform(0.12, 1.0), h - 18)
            rootlike = rng.uniform() < 0.15
            r0 = rng.uniform(1.2, 1.6) if rootlike else rng.uniform(2.8, 5.5)
            pts, r = strand((sx, 9), length + 4, r0, rng, heading=np.pi / 2 + rng.uniform(-0.12, 0.12), turn_sd=0.07 if rootlike else 0.05, tip=0.75, damp=0.1 if rootlike else 0.18)
            cls = "back" if rng.uniform() < 0.45 else "mid"
            strands.append((cls, rootlike, pts, r))
        x += width + rng.uniform(10, 46)
    band = []
    x = 14 + rng.uniform(0, 4)
    while x < w - 14:
        r = min(rng.uniform(6, 10), x - 6, w - 6 - x)
        band.append(((x, rng.uniform(3, 8)), r))
        x += r * rng.uniform(1.0, 1.6)
    for cls, rootlike, pts, r in strands:
        if cls == "back":
            cv.paint(m_stroke(cv, pts, r), DARK, 1.0 if rootlike else 0.0)
    for c, r in band:
        cv.paint(m_poly(cv, blob_poly(c, r, rng) + [1, 0.4 * r]), DARK)
    for cls, rootlike, pts, r in strands:
        if cls == "mid":
            cv.paint(m_stroke(cv, pts, r), MID, 1.0 if rootlike else 0.0)
    top = np.array([[4, 0], [w - 4, 0], [w - 4, 4], [4, 4]], float)
    cv.paint(m_poly(cv, top), MID)
    for c, r in band:
        lump(cv, c, r, rng, light=rng.uniform() < 0.8, shadow=False)


def paint_fern(cv, rng, fronds=7):
    w, h = cv.w, cv.h
    base = np.array([w / 2 + rng.uniform(-4, 4), h - 10.0])
    spread = np.radians(rng.uniform(68, 78))
    angles = np.linspace(-spread, spread, fronds) + rng.uniform(-0.12, 0.12, fronds)
    order = np.argsort(rng.uniform(size=fronds))
    items = []
    for i in range(fronds):
        th0 = angles[i]
        outer = abs(th0) / spread
        length = rng.uniform(175, 215) * (1 - 0.3 * outer)
        turn = np.sign(th0 + 1e-6) * (0.25 + 1.5 * outer ** 1.5) * rng.uniform(0.8, 1.15)
        for _ in range(8):
            s = np.arange(0, length, 2.0)
            th = th0 + turn * (s / length) ** 1.6
            dirs = np.stack([np.sin(th), -np.cos(th)], 1)
            mid = base + np.vstack([[0, 0], np.cumsum(dirs[:-1] * 2.0, 0)])
            if mid[:, 0].min() > 20 and mid[:, 0].max() < w - 20 and mid[:, 1].min() > 20 and mid[len(mid) // 3:, 1].max() < h - 10 - 0.1 * length:
                break
            length *= 0.9
        depth = 0.7 * (1 - outer) + 0.3 * rng.uniform()
        cls = "front" if depth > 0.5 else ("mid" if depth > 0.25 else "back")
        items.append((depth, cls, mid, length))
    items.sort(key=lambda it: it[0])
    for depth, cls, mid, length in items:
        hi, lo = tone_pair(cls)
        if cls == "back":
            hi = MID
        tan = tangents(mid)
        nrm = np.stack([-tan[:, 1], tan[:, 0]], 1)
        pmax = 0.2 * length
        s, side = 0.1 * length, rng.choice([-1.0, 1.0])
        pinnae = []
        while s < 0.96 * length:
            t = s / length
            lp = pmax * (1 - t) ** 0.75 * np.clip((t - 0.04) / 0.22, 0.35, 1) + 2.5
            k = min(int(s / 2.0), len(mid) - 1)
            lean = rng.uniform(0.45, 0.75)
            d = np.cos(lean) * nrm[k] * side + np.sin(lean) * tan[k]
            hv = leaf(mid[k], np.arctan2(d[1], d[0]), lp, rng, shape="pinna", aspect=0.72, bend=0.12 * side, jitter=0.025)
            pinnae.append((side, hv))
            s += max(2.5, 0.34 * lp)
            side = -side
        rib_r = np.linspace(1.7, 0.7, len(mid))
        for side, hv in pinnae:
            up = np.dot(nrm[0] * side, LIGHT_DIR) > 0
            cv.paint_leaf(hv, hi if up else lo, hi if up else lo, rng, var=0.0)
        cv.paint(m_stroke(cv, mid, rib_r), lo)
        k = int(len(mid) * 0.3)
        cv.paint(m_stroke(cv, mid[:k], rib_r[:k]), DARK, 1.0)


def blade(base, th0, length, w0, turn, rng, kink=None):
    """Tapering curved blade: centre line + half widths."""
    s = np.arange(0, length, 2.0)
    th = th0 + turn * (s / length) ** 2
    if kink is not None:
        ks, ka = kink
        th = th + ka / (1 + np.exp(-(s - ks) / 3.0))
    dirs = np.stack([np.sin(th), -np.cos(th)], 1)
    c = np.asarray(base, float) + np.vstack([[0, 0], np.cumsum(dirs[:-1] * 2.0, 0)])
    half = w0 * (1 - s / length) ** 0.9 + 0.05
    return c, half


def paint_blade(cv, c, half, hi, lo, rng, g=0.0):
    left, right = ribbon(c, half)
    if half.max() < 2.6 or hi == lo:
        cv.paint(m_poly(cv, np.vstack([left, right[::-1]])), hi, g)
        return
    tl = np.dot(rotate(tangents(c)[len(c) // 2], np.pi / 2), LIGHT_DIR) < 0
    a, b = (lo, hi) if tl else (hi, lo)
    cv.paint(m_poly(cv, np.vstack([left, c[::-1]])), a, g)
    cv.paint(m_poly(cv, np.vstack([c, right[::-1]])), b, g)


def paint_weed(cv, rng):
    w, h = cv.w, cv.h
    bx = w / 2 + rng.uniform(-6, 6)
    items = []
    for _ in range(rng.integers(13, 19)):
        base = (bx + rng.uniform(-18, 18), h - 6.0)
        th0 = rng.uniform(-0.75, 0.75)
        length = rng.uniform(70, 200) * (1 - 0.35 * abs(th0))
        turn = np.sign(th0) * rng.uniform(0.1, 0.9) + rng.uniform(-0.2, 0.2)
        kink = None
        if rng.uniform() < 0.22:
            kink = (length * rng.uniform(0.4, 0.7), np.sign(turn) * rng.uniform(1.2, 1.9))
        w0 = rng.uniform(3.2, 6.0)
        for _ in range(8):
            c, half = blade(base, th0, length, w0, turn, rng, kink)
            if c[:, 0].min() > 8 and c[:, 0].max() < w - 8 and c[:, 1].min() > 6 and c[:, 1].max() < h - 4:
                break
            length *= 0.88
        roll = rng.uniform()
        cls = "front" if roll < 0.4 else ("mid" if roll < 0.75 else "back")
        items.append((rng.uniform(), "blade", cls, (c, half)))
    for i in range(int(rng.integers(2, 4))):     # broad weed leaves near the base
        sd = 1.0 if i % 2 == 0 else -1.0
        ang = -np.pi / 2 + sd * rng.uniform(0.25, 0.6)
        hv = fitted_leaf(cv, (bx + sd * rng.uniform(2, 8), h - 9.0), ang, rng.uniform(70, 92), rng, shape="lance", aspect=rng.uniform(0.95, 1.15), bend=sd * rng.uniform(0.1, 0.25))
        items.append((rng.uniform(0.3, 0.9), "leaf", "front" if i < 2 else "mid", hv))
    for i in range(int(rng.integers(2, 4))):    # dry seed heads
        th0 = rng.uniform(-0.45, 0.45)
        c, _ = blade((bx + rng.uniform(-10, 10), h - 6.0), th0, rng.uniform(140, 200), 1.0, rng.uniform(-0.3, 0.3), rng)
        c = c[c[:, 1] > 26]
        items.append((rng.uniform(0.2, 0.8), "seed", "front", c))
    items.sort(key=lambda it: it[0])
    for _, kind, cls, data in items:
        hi, lo = tone_pair(cls)
        if kind == "blade":
            paint_blade(cv, data[0], data[1], hi, lo, rng)
        elif kind == "leaf":
            cv.paint_leaf(data, hi, lo, rng)
        else:
            c = data
            cv.paint(m_stroke(cv, c, np.linspace(1.4, 1.0, len(c))), MID, 1.0)
            d = c[-1] - c[-6]
            hv = leaf(c[-1] - d / np.hypot(*d) * 6, np.arctan2(d[1], d[0]), rng.uniform(22, 30), rng, shape="lance", aspect=1.4)
            cv.paint_leaf(hv, LIGHT, MID, rng, g=1.0)


def paint_bush(cv, rng):
    w, h = cv.w, cv.h
    ground = h - 5.0
    clumps = [(np.array([w / 2 + rng.uniform(-6, 6), 150.0]), rng.uniform(54, 62))]
    for _ in range(int(rng.integers(2, 5))):
        a = -np.pi / 2 + rng.uniform(-1.4, 1.4)
        c = clumps[0][0] + rng.uniform(40, 58) * unit(a) * [1.2, 0.85]
        clumps.append((c, rng.uniform(28, 38)))
    for c, r in clumps:     # stems from the ground into the clumps
        top = c + [rng.uniform(-8, 8), r * 0.35]
        foot = (w / 2 + rng.uniform(-10, 10), ground)
        pts = catmull([foot, (0.5 * (foot[0] + top[0]) + rng.uniform(-6, 6), 0.5 * (ground + top[1])), top], 8)
        cv.paint(m_stroke(cv, pts, np.linspace(2.4, 1.4, len(pts))), DARK, 1.0)
    leaves = []
    for c, r in clumps:
        cv.paint(m_poly(cv, blob_poly(c + [0, 0.05 * r], 0.72 * r, rng, amp=0.25)), DARK)
        notch = rng.uniform(0, TAU, 2)
        for _ in range(int(r * 1.9)):
            a = rng.uniform(0, TAU)
            rad = r * np.sqrt(rng.uniform(0.1, 1.0))
            if min(abs(np.angle(np.exp(1j * (a - nn)))) for nn in notch) < 0.3 and rad > 0.5 * r:
                continue
            p = c + rad * unit(a) * [1.0, 0.85]
            if p[1] > ground - 26:
                continue
            ang = a + rng.uniform(-0.4, 0.4)
            size = rng.uniform(18, 28)
            hv = fitted_leaf(cv, p - 0.3 * size * unit(ang), ang, size, rng, shape="ovate", aspect=rng.uniform(0.72, 0.88), bend=rng.uniform(-0.12, 0.12))
            if hv is None:
                continue
            up = -(p[1] - clumps[0][0][1]) / 70
            light = 0.5 * up + 0.5 * rad / r + rng.uniform(-0.2, 0.2)
            leaves.append((light, hv))
    leaves.sort(key=lambda l: l[0])
    for light, hv in leaves:
        cls = "front" if light > 0.55 else ("mid" if light > 0.1 else "back")
        hi, lo = tone_pair(cls)
        cv.paint_leaf(hv, hi, lo, rng)


def paint_ivy_wall(cv, rng):
    w, h = cv.w, cv.h
    ctr = np.array([w / 2, h / 2])
    stems = []
    for i in range(int(rng.integers(2, 4))):
        a = rng.uniform(0, TAU)
        start = ctr + rng.uniform(55, 85) * unit(a)
        main = walk(start, a + np.pi + rng.uniform(-0.7, 0.7), rng.uniform(150, 230), rng, step=3.0, turn_sd=0.12, centre=ctr, radius=88, pull=0.3)
        stems.append((main, 1.8))
        for _ in range(rng.integers(1, 3)):
            j = int(rng.integers(len(main) // 4, len(main) - 5))
            t = tangents(main)[j]
            br = walk(main[j], np.arctan2(t[1], t[0]) + rng.choice([-1, 1]) * rng.uniform(0.6, 1.2), rng.uniform(40, 90), rng, step=3.0, turn_sd=0.14, centre=ctr, radius=88, pull=0.3)
            stems.append((br, 1.3))
    leaves = []
    for pts, r0 in stems:
        cv.paint(m_stroke(cv, pts, np.linspace(r0, 0.9, len(pts))), MID, 1.0)
        tan = tangents(pts)
        s, side = rng.uniform(2, 8), rng.choice([-1.0, 1.0])
        while s < len(pts) * 3.0 - 4:
            k = int(s / 3.0)
            t = k / len(pts)
            pet_ang = np.arctan2(tan[k][1], tan[k][0]) + side * rng.uniform(0.9, 1.5)
            pet = rng.uniform(5, 9)
            b = pts[k] + pet * unit(pet_ang)
            size = rng.uniform(19, 30) * (1 - 0.35 * t) * (0.85 if r0 < 1.5 else 1.0)
            shape = "ivy5" if rng.uniform() < 0.6 else "ivy3"
            hv = fitted_leaf(cv, b, pet_ang + rng.uniform(-0.4, 0.4), size, rng, margin=4, shape=shape, aspect=rng.uniform(0.85, 1.0), jitter=0.025)
            if hv is not None:
                roll = rng.uniform()
                cls = "front" if roll < 0.55 else ("mid" if roll < 0.88 else "back")
                leaves.append((cls, pts[k], b, hv))
            s += rng.uniform(13, 21)
            side = -side
    for cls in ("back", "mid", "front"):
        for c, at, b, hv in leaves:
            if c != cls:
                continue
            cv.paint(m_stroke(cv, [at, b], [1.0, 0.8]), DARK, 1.0)
            hi, lo = tone_pair(cls)
            cv.paint_leaf(hv, hi, lo, rng)


def paint_litter(cv, rng):
    w, h = cv.w, cv.h
    ctr = np.array([w / 2, h / 2])
    placed = []
    items = []
    n_leaves = int(rng.integers(9, 14))
    n_paper = int(rng.integers(2, 4))
    for i in range(n_leaves + n_paper):
        paper = i >= n_leaves
        size = rng.uniform(26, 36) if paper else rng.uniform(24, 44)
        for _ in range(60):
            p = ctr + rng.uniform(0, 92) * unit(rng.uniform(0, TAU))
            if all(np.hypot(*(p - q)) > 0.62 * (size + s2) for q, s2 in placed):
                break
        placed.append((p, size))
        items.append((rng.uniform(), paper, p, size))
    items.sort(key=lambda it: it[0])
    for _, paper, p, size in items:
        if paper:
            a0 = rng.uniform(0, TAU)
            corners = [p + 0.5 * size * rng.uniform(0.75, 1.0) * unit(a0 + k * TAU / 4 + rng.uniform(-0.25, 0.25)) for k in range(4)]
            torn = [corners[0]]
            for f in (0.25, 0.5, 0.75):
                torn.append(corners[0] + f * (corners[1] - corners[0]) + rng.uniform(-2.5, 2.5, 2))
            poly = np.array(torn + corners[1:])
            cv.paint(m_poly(cv, poly + [1.0, 1.5]), DARK)
            cv.paint(m_poly(cv, poly), LIGHT)
            fold = np.array([corners[2], corners[2] + 0.35 * (corners[1] - corners[2]), corners[2] + 0.35 * (corners[3] - corners[2])])
            cv.paint(m_poly(cv, fold), MID)
            continue
        ang = rng.uniform(0, TAU)
        curl = (1.0, rng.uniform(0.45, 0.8)) if rng.uniform() < 0.6 else (1.0, 1.0)
        hv = fitted_leaf(cv, p - 0.5 * size * unit(ang), ang, size, rng, margin=6, shape="ovate", aspect=rng.uniform(0.6, 0.9), bend=rng.uniform(-0.25, 0.25), curl=curl)
        if hv is None:
            continue
        cls = "front" if rng.uniform() < 0.5 else "mid"
        hi, lo = tone_pair(cls)
        cv.paint_leaf(hv, hi, lo, rng, g=1.0)
        rib = hv[0][0][-10:]
        stem_end = rib[-1] - 5 * unit(ang)
        cv.paint(m_stroke(cv, np.vstack([rib[1:-1], stem_end]), 0.8), DARK, 1.0)


def paint_shards(cv, rng):
    w, h = cv.w, cv.h
    ctr = np.array([w / 2, h / 2])
    placed = []
    for _ in range(int(rng.integers(5, 9))):
        size = rng.uniform(11, 21)
        for _ in range(80):
            p = ctr + rng.uniform(0, 42) * unit(rng.uniform(0, TAU))
            if all(np.hypot(*(p - q)) > 0.85 * (size + s2) for q, s2 in placed):
                break
        p = np.clip(p, size + 4, w - size - 6)
        placed.append((p, size))
        nv = int(rng.integers(3, 6))
        ang = np.linspace(0, TAU, nv, endpoint=False) + rng.uniform(-0.35, 0.35, nv) + rng.uniform(0, TAU)
        poly = np.stack([p[0] + size * rng.uniform(0.6, 1.0, nv) * np.cos(ang), p[1] + size * rng.uniform(0.6, 1.0, nv) * np.sin(ang)], 1)
        cv.paint(m_poly(cv, poly + [1.0, 2.5]), DARK)
        face = LIGHT if rng.uniform() < 0.6 else MID
        cv.paint(m_poly(cv, poly), face + rng.uniform(-0.03, 0.03))
        if rng.uniform() < 0.5:      # chipped bevel on one edge
            k = int(rng.integers(nv))
            a, b = poly[k], poly[(k + 1) % nv]
            cv.paint(m_poly(cv, np.array([a, b, b + 0.3 * (p - b), a + 0.3 * (p - a)])), MID if face == LIGHT else DARK)


def paint_rag(cv, rng):
    w, h = cv.w, cv.h
    cx = w / 2 + rng.uniform(-4, 4)
    ys = np.arange(0, 1.0, 1 / 60)
    bottom = rng.uniform(175, 200)
    hw = lambda y: 22 + 14 * np.minimum(1, y / 70) + 2.5 * np.sin(y / 23 + 1.3)
    yl = ys * bottom
    left = np.stack([cx - hw(yl) + 3 * np.sin(yl / 31), yl], 1)
    right = np.stack([cx + hw(yl) + 3 * np.sin(yl / 29 + 2), yl], 1)
    xl, xr = left[-1, 0], right[-1, 0]
    tear = []
    xs = np.linspace(xl, xr, 15)
    for i, x in enumerate(xs):
        y = bottom + rng.uniform(-14, 12)
        if i % 2 == 1:
            y += rng.uniform(5, 38) * (rng.uniform() < 0.6)
        tear.append((x, min(y, h - 48)))
    sil = np.vstack([left, np.array(tear), right[::-1]])
    m_sil = m_poly(cv, sil)
    y0, x0, a = m_sil
    X = (np.arange(x0, x0 + a.shape[1]) + 0.5)[None, :] / SS
    Y = (np.arange(y0, y0 + a.shape[0]) + 0.5)[:, None] / SS
    u = (X - cx) / (0.55 + 0.45 * np.minimum(1, Y / 80)) + 4 * np.sin(Y / 27 + rng.uniform(0, TAU))
    bounds = np.cumsum(rng.uniform(7, 14, 20)) - 75
    idx = np.searchsorted(bounds, u)
    seq = np.array([LIGHT, MID, DARK, MID])
    tone = seq[(idx + int(rng.integers(4))) % 4]
    for val in (DARK, MID, LIGHT):
        cv.paint((y0, x0, a & (tone == val)), val)
    cv.paint(m_poly(cv, np.array([[cx - 24, 0], [cx + 24, 0], [cx + 23, 4], [cx - 23, 4]])), DARK)
    for _ in range(int(rng.integers(2, 4))):
        t = tear[1 + 2 * int(rng.integers(0, (len(tear) - 2) // 2))]
        pts, r = strand((t[0], t[1] - 4), min(rng.uniform(18, 42), h - 8 - t[1]), 1.25, rng, turn_sd=0.12, tip=0.8)
        cv.paint(m_stroke(cv, pts, r), DARK)


# ----------------------------------------------------------------------------- decal field
def value_noise(rng, X, Y, cell):
    """Smooth value noise in [-1, 1] sampled at (X, Y) pixel coordinates (X, Y >= 0)."""
    gx, gy = X / cell, Y / cell
    lat = rng.uniform(-1, 1, (int(gy.max()) + 3, int(gx.max()) + 3))
    ix, iy = np.floor(gx).astype(int), np.floor(gy).astype(int)
    fx, fy = gx - ix, gy - iy
    fx, fy = fx * fx * (3 - 2 * fx), fy * fy * (3 - 2 * fy)
    a = lat[iy, ix] + (lat[iy, ix + 1] - lat[iy, ix]) * fx
    b = lat[iy + 1, ix] + (lat[iy + 1, ix + 1] - lat[iy + 1, ix]) * fx
    return a + (b - a) * fy


class Decal:
    """Signed-distance painter on domain-warped supersampled coordinates (ragged edges)."""

    def __init__(self, w, h, rng, warp=((9.0, 2.4), (3.5, 0.8))):
        self.w, self.h, self.rng = w, h, rng
        self.W, self.H = w * SS, h * SS
        xs = (np.arange(self.W) + 0.5) / SS
        ys = (np.arange(self.H) + 0.5) / SS
        self.xs, self.ys = xs, ys
        X0, Y0 = np.meshgrid(xs, ys)
        self.X, self.Y = X0.copy(), Y0.copy()
        for cell, amp in warp:
            self.X += amp * value_noise(rng, X0, Y0, cell)
            self.Y += amp * value_noise(rng, X0, Y0, cell)
        self.r = np.zeros((self.H, self.W), np.float32)
        self.g = np.zeros((self.H, self.W), bool)

    def empty(self):
        return np.full((self.H, self.W), -1e4, np.float32)

    def noise(self, cell, amp):
        return amp * value_noise(self.rng, self.X, self.Y, cell)

    def circle(self, c, r, sx=1.0, sy=1.0):
        return r - np.hypot((self.X - c[0]) / sx, (self.Y - c[1]) / sy)

    def capsule(self, pts, radii, out=None):
        """Signed distance (px, positive inside) to a tapered polyline."""
        out = self.empty() if out is None else out
        pts = np.asarray(pts, float)
        radii = np.broadcast_to(np.asarray(radii, float), (len(pts),))
        pad = 6
        for i in range(len(pts) - 1):
            p, q = pts[i], pts[i + 1]
            ra, rb = radii[i], radii[i + 1]
            r = max(ra, rb) + pad
            x0 = max(int((min(p[0], q[0]) - r) * SS), 0)
            x1 = min(int((max(p[0], q[0]) + r) * SS) + 1, self.W)
            y0 = max(int((min(p[1], q[1]) - r) * SS), 0)
            y1 = min(int((max(p[1], q[1]) + r) * SS) + 1, self.H)
            if x1 <= x0 or y1 <= y0:
                continue
            X, Y = self.X[y0:y1, x0:x1], self.Y[y0:y1, x0:x1]
            d = q - p
            l2 = max(float(d @ d), 1e-9)
            t = np.clip(((X - p[0]) * d[0] + (Y - p[1]) * d[1]) / l2, 0, 1)
            sd = ra + t * (rb - ra) - np.hypot(X - p[0] - t * d[0], Y - p[1] - t * d[1])
            np.maximum(out[y0:y1, x0:x1], sd, out=out[y0:y1, x0:x1])
        return out

    def poly(self, pts):
        """Hard-edged polygon mask on the unwarped grid."""
        pts = np.asarray(pts, float)
        inside = np.zeros((self.H, self.W), bool)
        xa, ya = pts[:, 0], pts[:, 1]
        xb, yb = np.roll(xa, -1), np.roll(ya, -1)
        for i in range(len(pts)):
            if ya[i] == yb[i]:
                continue
            rows = (ya[i] > self.ys) != (yb[i] > self.ys)
            if not rows.any():
                continue
            xint = xa[i] + (self.ys[rows] - ya[i]) * (xb[i] - xa[i]) / (yb[i] - ya[i])
            inside[rows] ^= self.xs[None, :] < xint[:, None]
        return inside

    def level(self, mask, value, core=False):
        self.r[mask] = np.maximum(self.r[mask], value)
        if core:
            self.g |= mask

    def resolve(self, border=4):
        b = border * SS + 2
        for arr in (self.r, self.g):
            arr[:b, :] = 0
            arr[-b:, :] = 0
            arr[:, :b] = 0
            arr[:, -b:] = 0
        h, w = self.h, self.w
        r = self.r.reshape(h, SS, w, SS).mean((1, 3))
        g = (self.g & (self.r > 0)).reshape(h, SS, w, SS).mean((1, 3))
        return r, g


def wobble_line(start, length, rng, step=3.0, amp=2.0, lam=(40, 90), drift=0.0):
    ys = np.arange(0, length, step)
    x = start[0] + amp * np.sin(TAU * ys / rng.uniform(*lam) + rng.uniform(0, TAU)) + 0.5 * amp * np.sin(TAU * ys / rng.uniform(12, 24) + rng.uniform(0, TAU)) + drift * ys
    x -= x[0] - start[0]
    return np.stack([x, start[1] + ys], 1)


# ----------------------------------------------------------------------------- decal painters
def paint_drip(dc, rng, length=1.0, streaks=2):
    w, h = dc.w, dc.h
    cx, cy = w / 2 + rng.uniform(-5, 5), rng.uniform(14, 17)
    br = rng.uniform(7.5, 10)
    blob = np.maximum(dc.circle((cx, cy), br, sy=0.85), dc.circle((cx + rng.uniform(-6, 6), cy + rng.uniform(-2, 3)), br * 0.6))
    outer, mid = blob + 2.0, blob.copy()
    for k in range(streaks):
        x = cx + (0 if k == 0 else rng.uniform(-0.7, 0.7) * br)
        frac = length if k == 0 else length * rng.uniform(0.35, 0.8)
        L = (h - 12 - cy) * frac
        pts = wobble_line((x, cy), L, rng, amp=rng.uniform(0.8, 2.0), lam=(60, 140))
        t = np.linspace(0, 1, len(pts))
        r = rng.uniform(2.0, 3.6) * (1 - 0.35 * t) + 1.5 * np.exp(-(t / 0.08) ** 2)
        for _ in range(rng.integers(1, 3)):
            r += rng.uniform(0.8, 1.6) * np.exp(-((t - rng.uniform(0.25, 0.85)) * L / 5) ** 2)
        sd = dc.capsule(pts, r)
        sd = np.maximum(sd, dc.circle(pts[-1] + [0, 1.5], r[-1] * 1.6 + 1.0, sy=1.25))
        outer = np.maximum(outer, sd)
        cut = max(2, int(len(pts) * rng.uniform(0.35, 0.55)))
        mid = np.maximum(mid, dc.capsule(pts[:cut], r[:cut] - 1.0))
    dc.level(outer > 0, 0.45)
    dc.level(mid > 0, 0.75)
    dc.level(blob - 2.8 > 0, 1.0, core=True)


def paint_stain(dc, rng):
    w, h = dc.w, dc.h
    ph = rng.uniform(0, TAU, 3)
    band_bottom = 36 + 7 * np.sin(dc.X / 14 + ph[0]) + 5 * np.sin(dc.X / 6.5 + ph[1])
    band = np.minimum(np.minimum(band_bottom - dc.Y, dc.Y - 7), np.minimum(dc.X - 7, w - 7 - dc.X))
    outer, inner = band.copy(), np.minimum(band_bottom - 10 - dc.Y, band - 4)
    n = int(rng.integers(6, 10))
    xs = np.sort(rng.uniform(14, w - 14, n))
    mains = rng.choice(n, 2, replace=False)
    for i, x in enumerate(xs):
        main = i in mains
        frac = rng.uniform(0.75, 0.95) if main else rng.uniform(0.12, 0.6)
        y0 = 30.0
        L = (h - 16 - y0) * frac
        pts = wobble_line((x, y0), L, rng, amp=rng.uniform(2, 5), lam=(80, 160), drift=rng.uniform(-0.02, 0.02))
        pts[:, 0] = np.clip(pts[:, 0], 12, w - 12)
        t = np.linspace(0, 1, len(pts))
        r = (rng.uniform(5, 8) if main else rng.uniform(3, 5.5)) * (1 - 0.6 * t ** 0.7) + 0.8
        for _ in range(rng.integers(0, 3)):
            r += rng.uniform(0.8, 1.8) * np.exp(-((t - rng.uniform(0.2, 0.9)) * L / 6) ** 2)
        sd = dc.capsule(pts, r)
        sd = np.maximum(sd, dc.circle(pts[-1] + [0, 2], r[-1] + rng.uniform(1.8, 3.0), sy=1.25))
        outer = np.maximum(outer, sd)
        if main:
            cut = int(len(pts) * rng.uniform(0.6, 0.8))
            inner = np.maximum(inner, dc.capsule(pts[:cut], r[:cut] * 0.5 - 0.4))
    dc.level(outer > 0, 0.45)
    dc.level(inner + dc.noise(7, 1.0) > 0, 0.75)


def paint_moss_patch(dc, rng):
    w, h = dc.w, dc.h
    c0 = np.array([w / 2, h / 2]) + rng.uniform(-6, 6, 2)
    sd = dc.empty()
    lobes = [(0.0, rng.uniform(58, 66))] + [(rng.uniform(30, 55), rng.uniform(26, 40)) for _ in range(rng.integers(4, 7))]
    lobes += [(rng.uniform(60, 85), rng.uniform(12, 22)) for _ in range(rng.integers(6, 10))]
    for off, r in lobes:
        c = c0 + off * unit(rng.uniform(0, TAU)) * [1.0, 0.85]
        r = min(r, min(c[0], w - c[0], c[1], h - c[1]) - 18)
        if r > 4:
            sd = np.maximum(sd, dc.circle(c, r))
    sd = sd + dc.noise(16, 4.0)
    outer = sd.copy()
    # detached satellites just outside the edge
    ring = np.argwhere((sd > -22) & (sd < -9) & (dc.X > 14) & (dc.X < w - 14) & (dc.Y > 14) & (dc.Y < h - 14))
    for k in rng.choice(len(ring), int(rng.integers(5, 10)), replace=False):
        yy, xx = ring[k]
        rr = rng.uniform(2.5, 6.5)
        s = dc.circle((dc.X[yy, xx], dc.Y[yy, xx]), rr)
        outer = np.maximum(outer, s)
        if rr > 5.2:
            dc.level(s - 2.5 > 0, 0.75)
    dc.level(outer > 0, 0.45)
    dc.level(sd + dc.noise(12, 2.5) > 12, 0.75)
    dc.level(sd + dc.noise(12, 1.5) > 30, 1.0, core=True)


def paint_moss_drip(dc, rng, width_pad=8, band_y=(6, 46), tongues=(5, 10), max_len=200, levels=(6.0, 15.0), fat=1.0):
    w, h = dc.w, dc.h
    y_top, y_band = band_y
    side = np.minimum(dc.X - width_pad, w - width_pad - dc.X)
    end_lift = (y_band - y_top) * 0.6 * np.clip(1 - side / 36, 0, 1) ** 2
    band = np.minimum(np.minimum(dc.Y - y_top - 0.3 * end_lift, y_band - end_lift - dc.Y), side)
    x = width_pad + rng.uniform(2, 8)
    while x < w - width_pad - 4:
        r = rng.uniform(6, 12)
        lift = (y_band - y_top) * 0.6 * max(0.0, 1 - min(x - width_pad, w - width_pad - x) / 36) ** 2
        band = np.maximum(band, dc.circle((x, y_band - 2 - lift + rng.uniform(-2, 3)), r * (1 - 0.4 * lift / (y_band - y_top))))
        x += r * rng.uniform(1.1, 1.7)
    band = np.minimum(band, side)
    sd = band.copy()
    n = int(rng.integers(*tongues))
    xs = np.sort(rng.uniform(width_pad + 16, w - width_pad - 16, n))
    for x in xs:
        long = rng.uniform() < 0.35
        L = min(max_len, h - 16 - y_band) * (rng.uniform(0.6, 1.0) if long else rng.uniform(0.15, 0.55))
        pts = wobble_line((x, y_band - 6), L, rng, amp=rng.uniform(1.0, 2.5), lam=(60, 130))
        t = np.linspace(0, 1, len(pts))
        r = rng.uniform(6, 11) * fat * (1 - 0.5 * t) + 1.0
        s = dc.capsule(pts, r)
        s = np.maximum(s, dc.circle(pts[-1], r[-1] + rng.uniform(1.5, 3.0), sy=1.2))
        sd = np.maximum(sd, s)
    sd = sd + dc.noise(10, 1.5)
    dc.level(sd > 0, 0.45)
    dc.level(sd + dc.noise(8, 1.5) > levels[0], 0.75)
    core = np.minimum(dc.Y - y_top - 3, y_band - levels[1] - 4 - dc.Y) + dc.noise(40, 7.0) + dc.noise(14, 3.0) + dc.noise(5, 1.2)
    dc.level(np.minimum(core, sd - levels[0] - 3) > 0, 1.0, core=True)


def paint_edge_band(dc, rng):
    paint_moss_drip(dc, rng, width_pad=8, band_y=(6, 40), tongues=(4, 8), max_len=80, levels=(5.0, 12.0), fat=0.8)


def clip_halfplane(poly, p, n):
    """Sutherland-Hodgman: keep the part of poly where (x - p) . n >= 0."""
    out = []
    for i in range(len(poly)):
        a, b = poly[i], poly[(i + 1) % len(poly)]
        da, db = np.dot(a - p, n), np.dot(b - p, n)
        if da >= 0:
            out.append(a)
        if (da >= 0) != (db >= 0):
            out.append(a + (b - a) * da / (da - db))
    return np.array(out) if len(out) >= 3 else None


def voronoi_cells(hull, seeds):
    cells = []
    for i, s in enumerate(seeds):
        cell = hull
        for j, o in enumerate(seeds):
            if i == j or cell is None:
                continue
            cell = clip_halfplane(cell, 0.5 * (s + o), s - o)
        if cell is not None:
            cells.append(cell)
    return cells


def poly_area(p):
    q = np.roll(p, -1, 0)
    return 0.5 * abs(float((p[:, 0] * q[:, 1] - q[:, 0] * p[:, 1]).sum()))


def paint_peel(dc, rng):
    w, h = dc.w, dc.h
    c0 = np.array([w / 2, h / 2]) + rng.uniform(-10, 10, 2)
    nv = 11
    ang = np.linspace(0, TAU, nv, endpoint=False) + rng.uniform(-0.2, 0.2, nv)
    rad = np.stack([rng.uniform(62, 90, nv), rng.uniform(46, 72, nv)], 1)
    hull = c0 + rad * np.stack([np.cos(ang), np.sin(ang)], 1)
    seeds = []
    while len(seeds) < int(rng.integers(13, 19)):
        a, f = rng.uniform(0, TAU), np.sqrt(rng.uniform(0, 1))
        p = c0 + f * np.array([78, 58]) * unit(a)
        if all(np.hypot(*(p - q)) > 16 for q in seeds):
            seeds.append(p)
    # exposed zone: ragged outline around the hull
    zone = np.maximum(dc.capsule(np.vstack([hull, hull[:1]]), 4.0), 1e4 * (dc.poly(hull) - 0.5))
    zone = np.minimum(zone, 7 + dc.noise(11, 6.0) + dc.noise(4, 2.0))
    dc.level(zone > 0, 0.45)
    for cell in voronoi_cells(hull, np.array(seeds)):
        cen = cell.mean(0)
        size = np.sqrt(poly_area(cell))
        edge = np.hypot(*((cen - c0) / [78, 58]))
        if size < 6 or rng.uniform() < 0.15 + 0.25 * edge:
            continue
        gap = rng.uniform(1.6, 3.0)
        shrunk = cen + (cell - cen) * max(0.2, 1 - 2 * gap / size)
        dc.level(dc.poly(shrunk), 1.0 if rng.uniform() < 0.7 else 0.75, core=True)
    for _ in range(2):
        a = rng.uniform(0, TAU)
        p = c0 + 0.85 * np.array([75, 55]) * unit(a)
        pts = [p]
        for _ in range(int(rng.integers(4, 8))):
            a += rng.uniform(-0.6, 0.6)
            p = np.clip(p + rng.uniform(7, 13) * unit(a), 14, w - 14)
            pts.append(p)
        pts = np.array(pts)
        dc.level(dc.capsule(pts, np.linspace(1.8, 0.9, len(pts))) > 0, 0.75)


def paint_soot(dc, rng):
    w, h = dc.w, dc.h
    base_y, top_y = h - 12.0, 16.0
    ph = rng.uniform(0, TAU, 2)
    up = np.clip(base_y - dc.Y, 0, None)
    centre = w / 2 + 12 * np.sin(up / 55 + ph[0]) - 12 * np.sin(ph[0])
    width = 7 + 0.42 * up
    across = np.abs(dc.X - centre)
    sd = np.minimum(width - across, base_y - dc.Y)
    sd = np.maximum(sd, dc.circle((w / 2, base_y - 4), 9))
    for _ in range(int(rng.integers(7, 11))):
        yy = rng.uniform(top_y + 20, base_y - 60)
        u = base_y - yy
        cx = w / 2 + 12 * np.sin(u / 55 + ph[0]) - 12 * np.sin(ph[0])
        wd = 7 + 0.42 * u
        side = rng.choice([-1, 1])
        rr = rng.uniform(0.28, 0.42) * wd
        c = (np.clip(cx + side * (wd - 0.5 * rr), rr + 10, w - rr - 10), yy)
        sd = np.maximum(sd, dc.circle(c, rr))
    top = dc.Y - top_y - 10 + dc.noise(18, 12) + dc.noise(6, 3)
    sd = np.minimum(sd, top)
    sd = np.minimum(sd, np.minimum(dc.X - 8, w - 8 - dc.X))
    dc.level(sd > 0, 0.45)
    inner = np.minimum(0.52 * width - across, dc.Y - 92 + dc.noise(12, 10))
    dc.level(np.minimum(inner, sd - 3) > 0, 0.75)
    core = np.minimum(0.26 * width - across + 2, dc.Y - 176 + dc.noise(10, 6))
    dc.level(np.minimum(core, sd - 3) > 0, 1.0, core=True)


def paint_puddle(dc, rng):
    w, h = dc.w, dc.h
    c = np.array([w / 2, h / 2]) + rng.uniform(-6, 6, 2)
    dx, dy = (dc.X - c[0]) / 1.0, (dc.Y - c[1]) / 0.78
    th = np.arctan2(dy, dx)
    rr = 1.0
    for k in (1, 2, 3, 5):
        rr = rr + rng.uniform(0.04, 0.12) / k ** 0.5 * np.sin(k * th + rng.uniform(0, TAU))
    sd = 86 * rr - np.hypot(dx, dy)
    for _ in range(2):
        a = rng.uniform(0, TAU)
        cc = c + 70 * unit(a) * [1.0, 0.7]
        sd = np.maximum(sd, dc.circle(cc, rng.uniform(22, 32), sy=0.8))
    for _ in range(int(rng.integers(3, 6))):
        a = rng.uniform(0, TAU)
        cc = c + rng.uniform(100, 112) * unit(a) * [1.0, 0.82]
        cc = np.clip(cc, 14, w - 14)
        sd = np.maximum(sd, dc.circle(cc, rng.uniform(3.5, 7.0)))
    sd = np.minimum(sd, np.minimum(np.minimum(dc.X - 8, w - 8 - dc.X), np.minimum(dc.Y - 8, h - 8 - dc.Y)))
    dc.level(sd > 0, 0.45)
    dc.level(sd + dc.noise(30, 5) > 14, 0.75)


# ----------------------------------------------------------------------------- output
def write_png(path, rgba):
    h, w, _ = rgba.shape
    raw = np.zeros((h, 1 + w * 4), np.uint8)
    raw[:, 1:] = rgba.reshape(h, w * 4)

    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0))
    png += chunk(b"IDAT", zlib.compress(raw.tobytes(), 6)) + chunk(b"IEND", b"")
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as f:
        f.write(png)


def to_u8(x):
    return np.round(np.clip(x, 0, 1) * 255).astype(np.uint8)


def render_tile(row):
    name, atlas, (x, y, w, h), kind, size, painter, seed, kw = row
    rng = np.random.default_rng(seed)
    fn = globals()["paint_" + painter]
    if atlas == "foliage":
        cv = Canvas(w, h)
        fn(cv, rng, **kw)
        a, r, g = cv.resolve()
        return np.stack([r, g, np.zeros_like(r), a], -1)
    dc = Decal(w, h, rng, WARP.get(painter, WARP_DEFAULT))
    fn(dc, rng, **kw)
    r, g = dc.resolve()
    return np.stack([r, g, np.zeros_like(r), r], -1)


def check_layout():
    pad = 8
    for i, a in enumerate(TILES):
        ax, ay, aw, ah = a[2]
        size = ATLAS_SIZE[a[1]]
        assert ax >= 0 and ay >= 0 and ax + aw <= size and ay + ah <= size, a[0]
        for b in TILES[i + 1:]:
            if b[1] != a[1]:
                continue
            bx, by, bw, bh = b[2]
            apart = ax + aw + pad <= bx or bx + bw + pad <= ax or ay + ah + pad <= by or by + bh + pad <= ay
            assert apart, (a[0], b[0])


def write_tiles(path):
    keys = {}
    for name, atlas, rect, kind, size, *_ in TILES:
        keys["tile.%s.atlas" % name] = atlas
        keys["tile.%s.rect" % name] = "%d %d %d %d" % rect
        keys["tile.%s.pivot" % name] = "%g %g" % PIVOTS[kind]
        keys["tile.%s.size" % name] = "%g %g" % size
    lines = ["# ZEngine atlas tiles. Written by testbed/dressing/gen_atlas.py"]
    lines += ["%s = %s" % (k, keys[k]) for k in sorted(keys, key=lambda s: s.encode("utf-8"))]
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines) + "\n")


def hex_rgb(s):
    return np.array([int(s[i:i + 2], 16) / 255 for i in (0, 2, 4)])


def foliage_colour(img):
    r, g = img[..., 0:1], img[..., 1:2]
    ramp = [(DARK, hex_rgb("2F3A1E")), (MID, hex_rgb("5B6B34")), (LIGHT, hex_rgb("93A05A"))]
    col = np.stack([np.interp(r[..., 0], [k for k, _ in ramp], [c[i] for _, c in ramp]) for i in range(3)], -1)
    brown = hex_rgb("5A3E26") * np.clip(r / MID, 0, 2)
    return col * (1 - g) + brown * g


def preview(foliage, decal, used_f, used_d):
    fw, fh = used_f
    dw, dh = used_d
    fol = foliage[:fh, :fw]
    a = fol[..., 3:4]
    col = foliage_colour(fol)
    over_grey = 0.35 * (1 - a) + col * a
    over_dark = 0.08 * (1 - a) + col * a
    dec = decal[:dh, :dw]
    m, g = dec[..., 0:1], dec[..., 1:2]
    wall = hex_rgb("222628")
    rust = hex_rgb("8C4A22") * (1 - g) + hex_rgb("5E2A12") * g
    white = wall * (1 - m) + 1.0 * m
    rusty = wall * (1 - m) + rust * m
    gap = 16
    W = max(fw, 2 * dw + gap) + 2 * gap
    H = 2 * fh + dh + 4 * gap
    out = np.full((H, W, 3), 0.2)
    out[gap:gap + fh, gap:gap + fw] = over_grey
    out[2 * gap + fh:2 * gap + 2 * fh, gap:gap + fw] = over_dark
    y = 3 * gap + 2 * fh
    out[y:y + dh, gap:gap + dw] = white
    out[y:y + dh, 2 * gap + dw:2 * gap + 2 * dw] = rusty
    return np.concatenate([to_u8(out), np.full((H, W, 1), 255, np.uint8)], -1)


def main():
    t0 = time.perf_counter()
    check_layout()
    atlases = {k: np.zeros((s, s, 4), np.float32) for k, s in ATLAS_SIZE.items()}
    used = {k: [0, 0] for k in ATLAS_SIZE}
    for row in TILES:
        name, atlas, (x, y, w, h) = row[:3]
        atlases[atlas][y:y + h, x:x + w] = render_tile(row)
        used[atlas] = [max(used[atlas][0], x + w + 8), max(used[atlas][1], y + h + 8)]
    u8 = {k: to_u8(v) for k, v in atlases.items()}
    write_png(os.path.join(OUT_DIR, "foliage_atlas.png"), u8["foliage"])
    write_png(os.path.join(OUT_DIR, "decal_atlas.png"), u8["decal"])
    write_tiles(os.path.join(OUT_DIR, "atlas.tiles"))
    pv = preview(u8["foliage"].astype(np.float32) / 255, u8["decal"].astype(np.float32) / 255, used["foliage"], used["decal"])
    write_png(os.path.join(HERE, "atlas_preview.png"), pv)
    print("gen_atlas: %d tiles in %.1f s" % (len(TILES), time.perf_counter() - t0))


if __name__ == "__main__":
    main()
