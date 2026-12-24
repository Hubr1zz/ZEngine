"""Stylized base textures (wall, floor, moss, trim) for the palette-shaded greybox.

Look: aged cast concrete / slate with painterly dirt, calm at a distance: big quiet areas, detail
concentrated at edges and joints.

Outputs (directory testbed/greybox/textures/, or --out <dir>), for each set S in {wall, floor, moss, trim}:
  S_color.png      RGB8, grayscale (R=G=B), sRGB-encoded from the linear brightness values below.
  S_normal.png     RGB8 tangent-space normal map, glTF convention: +X = red = right,
                   +Y = green = toward the TOP of the image, +Z = blue = out of the surface.
  S_occlusion.png  RGB8 grayscale (R=G=B), linear ambient-occlusion value * 255.
  preview.png      contact sheet for humans (wall, floor, moss at 512 px, trim at 1024 px):
                   color_linear * ao * (clamp(dot(n, normalize(0.4, 0.5, 0.75)), 0, 1) * 0.8 + 0.2).

Colour maps carry BRIGHTNESS ONLY (D21: the palette provides the colour, the engine takes
the palette colour and only multiplies by this brightness), hence they are grayscale.

Tone values (linear): HI = 0.92, MID = 0.74, LO = 0.52 are the reference tones; DARK = 0.28 is a
sparse detail tone (joint centres, cracks, vents, tie holes); pixels below 0.40 cover under 1 %
of any texture or strip. Shapes are drawn on a 2x supersampled canvas (box downsample, one [1 2 1]
pass); everything else is layered on the finished tone and height arrays with tileable noise.

Layers
  wall   cast panels 0.78 (+-0.035 per panel), chips, 2 tie holes, joints; large mottling, fine
         grain, water runs hanging from the horizontal joints (some pale lime), dirt along the
         joints (more above than below), 5 spalls, 3 forked hairline cracks, 350 pits.
  floor  2 x 2 slabs 0.74 (+-0.045), mottling, grain, wobbling deep joints with rounded slab edges
         and dirt, 4 forked cracks, one broken-off corner, polished wear in the slab centres, 500
         speckles of varying tone.
  moss  small round tufts pushed over each other: light tips, dark gaps, mean 0.66.
  trim   all strips: mottling + grain. pilaster: runs along x, cracks across y, large edge chips,
         dirt at both long edges. slab edge: drips under the lip, uneven bottom band. door frame:
         paint chips on both edges, dirt at the lower edge. rail, nosing, bevel, panel: 8 small edge
         chips. plain: stronger mottling and streaks along x.
Finally every set (every trim strip) gets one global offset to its target mean (TARGET,
TRIM_TARGET) and all tones are clamped to 0.20 .. 0.97.

Sizes / world scale
  wall, floor, moss : 1024 x 1024, 2 m x 2 m (512 px per metre), tile seamlessly in x and y.
  trim               : 2048 x 2048, tiles in x only. 8 horizontal strips, 256 px tall each.
                       u (x) runs along the part (1024 px = 1 m, wraps); v (y) runs across the
                       part's face from its top edge (strip row 0) to its bottom edge (row 255).
                       Every strip is processed independently (edge-clamped in y, never blurred
                       across strips). The first 3 and last 3 rows of each strip are
                       edge-replicated copies of the adjacent row (mip safety).

Trim strip table (v0/v1 = first/last pixel row of the strip in the 2048 px image, inclusive):
  index  name             v0     v1
    0    pilaster face      0    255
    1    slab edge        256    511
    2    rail             512    767
    3    door frame       768   1023
    4    stair nosing    1024   1279
    5    bevel frame     1280   1535
    6    panel           1536   1791
    7    plain           1792   2047
  (the same table is printed at the end of every run as `strip <index> <name> v0=<px> v1=<px>`)

Normals: height map H (0 = base surface, negative = recessed, positive = raised, unit = 8 px of
depth), central differences dx = H[:, x+1] - H[:, x-1], dy = H[y+1, :] - H[y-1, :] (row index
grows downward), n = normalize(-dx * S, +dy * S, 1), encoded as (n * 0.5 + 0.5) * 255.
Strength S: wall 6, floor 6, moss 7, trim 8 (the trim rail strip uses 4x, because its cylinder
slope is tiny). Flat areas encode exactly (128, 128, 255).
AO: cavity = clamp(box_blur(H, radius 12) - H, 0, inf); ao = clamp(1 - cavity, 0.55, 1).

Run (from the repository root):
  python -I testbed/dressing/gen_base.py [--out <dir>]
Deterministic: one fixed np.random.default_rng(seed) per texture set, output is byte-identical.
"""
import argparse
import os
import struct
import time
import zlib

import numpy as np

HI, MID, LO, DARK = 0.92, 0.74, 0.52, 0.28
TWO_PI = 2.0 * np.pi
OUT_DIR = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "greybox", "textures"))
LIGHT = np.array([0.4, 0.5, 0.75]) / np.linalg.norm([0.4, 0.5, 0.75])

STRIPS = ["pilaster face", "slab edge", "rail", "door frame", "stair nosing", "bevel frame", "panel", "plain"]
STRIP_H = 256
TRIM_W = 2048
S_TRIM_MULT = {2: 4.0}

SEEDS = {"wall": 33, "floor": 44, "moss": 55, "trim": 44}
STRENGTH = {"wall": 6.0, "floor": 6.0, "moss": 7.0, "trim": 8.0}
TARGET = {"wall": 0.74, "floor": 0.70, "moss": 0.66}
TRIM_TARGET = (0.82, 0.721, 0.918, 0.797, 0.762, 0.698, 0.918, 0.813)
TONE_MIN, TONE_MAX = 0.20, 0.97


def step_down(t):
    if t > 0.83:
        return MID
    if t > 0.63:
        return LO
    return DARK


# ----------------------------------------------------------------------------- filters
def shift(a, d, axis, wrap):
    """result[i] = a[i - d] (wrap) or edge-replicated (clamp)."""
    n = a.shape[axis]
    idx = np.arange(n) - d
    idx = idx % n if wrap else np.clip(idx, 0, n - 1)
    return np.take(a, idx, axis)


def soften(a, wrapx, wrapy):
    a = (shift(a, 1, 1, wrapx) + 2.0 * a + shift(a, -1, 1, wrapx)) / 4.0
    return (shift(a, 1, 0, wrapy) + 2.0 * a + shift(a, -1, 0, wrapy)) / 4.0


def box(a, r, axis, wrap):
    n = a.shape[axis]
    pad = [(0, 0), (0, 0)]
    pad[axis] = (r, r)
    p = np.pad(a.astype(np.float64), pad, mode="wrap" if wrap else "edge")
    c = np.cumsum(p, axis=axis)
    c = np.concatenate([np.zeros_like(np.take(c, [0], axis=axis)), c], axis=axis)
    hi = np.take(c, np.arange(2 * r + 1, 2 * r + 1 + n), axis)
    lo = np.take(c, np.arange(0, n), axis)
    return (hi - lo) / (2 * r + 1)


def normals(z, s, wrapy):
    dx = shift(z, -1, 1, True) - shift(z, 1, 1, True)
    dy = shift(z, -1, 0, wrapy) - shift(z, 1, 0, wrapy)
    nx = -dx * s
    ny = dy * s
    inv = 1.0 / np.sqrt(nx * nx + ny * ny + 1.0)
    return np.stack([nx * inv, ny * inv, inv], axis=-1)


def ao_map(z, wrapy, r=12, k=1.0):
    b = box(box(z, r, 1, True), r, 0, wrapy)
    return np.clip(1.0 - k * np.maximum(b - z, 0.0), 0.55, 1.0)


def self_test_normals():
    """A surface whose height grows with the row index (downward) tilts toward the image TOP:
    this is the upper slope of a ridge, its green must be > 128. Height growing to the right
    tilts the normal to the left (red < 128)."""
    ramp = np.tile(np.arange(16, dtype=np.float64)[:, None] * 0.1, (1, 16))
    n = normals(ramp, 6.0, False)
    assert n[8, 8, 1] > 0.1, "green must point up for height rising downward"
    n = normals(ramp.T.copy(), 6.0, False)
    assert n[8, 8, 0] < -0.1, "red must point left for height rising to the right"
    flat = normals(np.zeros((8, 8)), 6.0, True)
    assert np.all(np.round((flat * 0.5 + 0.5) * 255) == np.array([128, 128, 255]))


def to_srgb(x):
    x = np.clip(x, 0.0, 1.0)
    return np.where(x <= 0.0031308, 12.92 * x, 1.055 * np.power(x, 1 / 2.4) - 0.055)


def u8(x):
    return np.round(np.clip(x, 0.0, 1.0) * 255.0).astype(np.uint8)


def lowfreq_fn(rng, w, h, kxmax, kymax, n=5):
    """Analytic periodic low frequency field f(px, py), |f| <= 1."""
    terms = []
    for _ in range(n):
        kx = int(rng.integers(0, kxmax + 1))
        ky = int(rng.integers(0, kymax + 1))
        if kx == 0 and ky == 0:
            kx = 1
        terms.append((kx, ky, rng.uniform(0.0, TWO_PI), rng.uniform(0.5, 1.0)))
    total = sum(t[3] for t in terms)

    def f(px, py):
        out = 0.0
        for kx, ky, ph, amp in terms:
            out = out + amp * np.cos(TWO_PI * (kx * px / w + ky * py / h) + ph)
        return out / total

    return f


def grid(w, h):
    return (np.arange(w) + 0.5)[None, :], (np.arange(h) + 0.5)[:, None]


# ----------------------------------------------------------------------------- noise
def smoothstep(a, b, x):
    """0 at a, 1 at b (a > b gives a falling edge)."""
    t = np.clip((x - a) / (b - a), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def fade(t):
    return t * t * t * (t * (t * 6.0 - 15.0) + 10.0)


def wrapd(d, period):
    """Signed shortest distance on a circle of the given period."""
    return (d + period / 2.0) % period - period / 2.0


def noise1(rng, n, cells):
    """Periodic 1D value noise over n pixels, -1 .. 1."""
    lat = rng.uniform(-1.0, 1.0, cells)
    x = (np.arange(n) + 0.5) * cells / n
    i = x.astype(int)
    u = fade(x - i)
    return lat[i % cells] * (1.0 - u) + lat[(i + 1) % cells] * u


def perlin(rng, w, h, cx, cy):
    """Gradient noise on a periodic lattice of cx x cy cells, tileable in x and y."""
    ang = rng.uniform(0.0, TWO_PI, (cy, cx))
    gx, gy = np.cos(ang), np.sin(ang)
    x = (np.arange(w) + 0.5) * cx / w + rng.uniform()
    y = (np.arange(h) + 0.5) * cy / h + rng.uniform()
    ix, iy = x.astype(int), y.astype(int)
    fx, fy = x - ix, (y - iy)[:, None]

    def corner(ox, oy):
        idx = np.ix_((iy + oy) % cy, (ix + ox) % cx)
        return gx[idx] * (fx - ox) + gy[idx] * (fy - oy)

    u, v = fade(fx), fade(fy)
    top = corner(0, 0)
    top += (corner(1, 0) - top) * u
    bottom = corner(0, 1)
    bottom += (corner(1, 1) - bottom) * u
    return top + (bottom - top) * v


def fbm(rng, w, h, base_cells, octaves, gain=0.5):
    """Tileable fractal noise, normalised to about -1 .. 1 (99th percentile of |f| = 1).
    base_cells: cells across the width (square cells) or a (cells_x, cells_y) pair."""
    cx, cy = base_cells if isinstance(base_cells, tuple) else (base_cells, max(1, round(base_cells * h / w)))
    out = sum(gain ** k * perlin(rng, w, h, cx << k, cy << k) for k in range(octaves))
    return out / np.percentile(np.abs(out), 99.0)


def patchy(rng, w, h, cells, base=0.55, amp=0.7):
    """0 .. 1 modulation that makes dirt uneven."""
    return np.clip(base + amp * fbm(rng, w, h, cells, 4), 0.0, 1.0)


def finalize(t, target):
    """One global offset to the target mean, then the tone clamp (repeated: clamping moves the mean)."""
    for _ in range(3):
        t = np.clip(t + (target - t.mean()), TONE_MIN, TONE_MAX)
    return t


# ----------------------------------------------------------------------------- canvas
class Canvas:
    """Supersampled (2x) tone + height canvas. Shapes are given in 1x pixel coordinates and are
    wrapped around the borders on the axes that tile."""

    def __init__(self, w, h, wrapx=True, wrapy=True, ss=2):
        self.w, self.h, self.ss = w, h, ss
        self.wrapx, self.wrapy = wrapx, wrapy
        self.T = np.full((h * ss, w * ss), MID, np.float32)
        self.Z = np.zeros((h * ss, w * ss), np.float32)

    def fill(self, bbox, inside, tone=None, height=None, hmode="set"):
        ss = self.ss
        x0, y0, x1, y1 = bbox
        for sy in ((-1, 0, 1) if self.wrapy else (0,)):
            for sx in ((-1, 0, 1) if self.wrapx else (0,)):
                ox, oy = sx * self.w, sy * self.h
                ix0 = max(int(np.floor((x0 + ox) * ss)), 0)
                ix1 = min(int(np.ceil((x1 + ox) * ss)), self.w * ss)
                iy0 = max(int(np.floor((y0 + oy) * ss)), 0)
                iy1 = min(int(np.ceil((y1 + oy) * ss)), self.h * ss)
                if ix1 <= ix0 or iy1 <= iy0:
                    continue
                px = ((np.arange(ix0, ix1) + 0.5) / ss - ox)[None, :]
                py = ((np.arange(iy0, iy1) + 0.5) / ss - oy)[:, None]
                m = np.broadcast_to(inside(px, py), (iy1 - iy0, ix1 - ix0))
                if not m.any():
                    continue
                if tone is not None:
                    v = tone(px, py) if callable(tone) else tone
                    self.T[iy0:iy1, ix0:ix1][m] = np.broadcast_to(v, m.shape)[m]
                if height is None:
                    continue
                z = self.Z[iy0:iy1, ix0:ix1]
                v = np.broadcast_to(height(px, py) if callable(height) else height, m.shape)[m]
                if hmode == "set":
                    z[m] = v
                elif hmode == "add":
                    z[m] = z[m] + v
                else:
                    z[m] = np.minimum(z[m], v)

    def rect(self, x0, y0, x1, y1, **kw):
        self.fill((x0, y0, x1, y1), lambda px, py: (px >= x0) & (px < x1) & (py >= y0) & (py < y1), **kw)

    def poly(self, pts, **kw):
        p = np.asarray(pts, float)
        q = np.roll(p, -1, 0)

        def inside(px, py):
            res = np.zeros(np.broadcast(px, py).shape, bool)
            for (ax, ay), (bx, by) in zip(p, q):
                if ay == by:
                    continue
                cond = (ay <= py) != (by <= py)
                xint = ax + (py - ay) * (bx - ax) / (by - ay)
                res ^= cond & (px < xint)
            return res

        self.fill((p[:, 0].min(), p[:, 1].min(), p[:, 0].max(), p[:, 1].max()), inside, **kw)

    def disk(self, cx, cy, r, **kw):
        self.fill((cx - r, cy - r, cx + r, cy + r), lambda px, py: (px - cx) ** 2 + (py - cy) ** 2 <= r * r, **kw)

    def capsule(self, a, b, width, **kw):
        ax, ay = a
        bx, by = b
        dx, dy = bx - ax, by - ay
        l2 = max(dx * dx + dy * dy, 1e-9)
        r = width / 2.0

        def inside(px, py):
            t = np.clip(((px - ax) * dx + (py - ay) * dy) / l2, 0.0, 1.0)
            return (px - (ax + t * dx)) ** 2 + (py - (ay + t * dy)) ** 2 <= r * r

        self.fill((min(ax, bx) - r, min(ay, by) - r, max(ax, bx) + r, max(ay, by) + r), inside, **kw)

    def stroke(self, pts, width, **kw):
        for a, b in zip(pts[:-1], pts[1:]):
            self.capsule(a, b, width, **kw)

    def finish(self):
        ss = self.ss
        t = self.T.reshape(self.h, ss, self.w, ss).mean((1, 3), dtype=np.float64)
        z = self.Z.reshape(self.h, ss, self.w, ss).mean((1, 3), dtype=np.float64)
        return soften(t, self.wrapx, self.wrapy), soften(z, self.wrapx, self.wrapy)


# ----------------------------------------------------------------------------- shared shape helpers
def corner_chip(cv, rng, cx, cy, sx, sy, tone, dmin=20.0, dmax=45.0):
    """Irregular polygon bite out of a corner at (cx, cy); (sx, sy) point into the region."""
    d1, d2 = rng.uniform(dmin, dmax, 2)
    a = np.array([cx + sx * d1, cy])
    b = np.array([cx, cy + sy * d2])
    ab = b - a
    perp = np.array([-ab[1], ab[0]]) / np.linalg.norm(ab)
    ln = np.linalg.norm(ab)
    m1 = a + ab * rng.uniform(0.25, 0.4) + perp * rng.uniform(-0.2, 0.2) * ln
    m2 = a + ab * rng.uniform(0.6, 0.78) + perp * rng.uniform(-0.2, 0.2) * ln
    cv.poly([(cx, cy), tuple(a), tuple(m1), tuple(m2), tuple(b)], tone=tone, height=-0.4)


def panel_chips(cv, rng, x0, y0, x1, y1, inset, tone, dmin=20.0, dmax=45.0):
    corners = [(x0 + inset, y0 + inset, 1, 1), (x1 - inset, y0 + inset, -1, 1),
               (x0 + inset, y1 - inset, 1, -1), (x1 - inset, y1 - inset, -1, -1)]
    count = int(rng.integers(0, 3))
    for i in rng.choice(4, count, replace=False):
        cx, cy, sx, sy = corners[int(i)]
        corner_chip(cv, rng, cx, cy, sx, sy, step_down(tone), dmin, dmax)


def edge_chip(cv, rng, x0, length, depth, y_base, d, tone, core_tone, height, hmode="min"):
    """Irregular bite starting at the line y = y_base and growing in direction d (+1 down, -1 up)."""
    n = 7
    t = np.concatenate([[0.0], np.sort(rng.uniform(0.0, 1.0, n - 2)), [1.0]])
    prof = np.sin(np.pi * t) ** 0.6 * rng.uniform(0.7, 1.2, n)
    prof = depth * prof / prof.max()
    xs = x0 + t * length
    ys = y_base + d * prof
    outer = np.stack([xs, ys], 1)
    ext = [(xs[-1], y_base - d * 2.0), (xs[0], y_base - d * 2.0)]
    cv.poly(list(map(tuple, outer)) + ext, tone=tone, height=height, hmode=hmode)
    c = outer.mean(0)
    core = c + 0.5 * (outer - c)
    cv.poly(list(map(tuple, core)), tone=core_tone, height=height, hmode=hmode)


def edge_chips(cv, rng, n, side, depth_rng, len_rng, tone, core_tone, height=-0.5, y_base=None, d=None, hmode="min"):
    for _ in range(n):
        length = rng.uniform(*len_rng)
        depth = rng.uniform(*depth_rng)
        x0 = rng.uniform(0, cv.w)
        if side == "top":
            edge_chip(cv, rng, x0, length, depth, 0.0, 1, tone, core_tone, height, hmode)
        elif side == "bottom":
            edge_chip(cv, rng, x0, length, depth, float(cv.h), -1, tone, core_tone, height, hmode)
        else:
            edge_chip(cv, rng, x0, length, depth, y_base, d, tone, core_tone, height, hmode)


def joint(cv, x, width=4.0):
    cv.rect(x - width / 2, -1, x + width / 2, cv.h + 1, tone=MID, height=-0.8)
    cv.rect(x - 1, -1, x + 1, cv.h + 1, tone=DARK)


def mask_canvas(w, h, wrapy=True):
    """Canvas for a coverage (tone=1) or tone-delta layer that is composited after finish()."""
    cv = Canvas(w, h, True, wrapy)
    cv.T[:] = 0.0
    return cv


def crack(cv, rng, start, heading, length, width=1.5, height=-0.5, forks=1):
    """Random-walk hairline that keeps to its heading, thinner at the tip, with side forks."""
    pos, dev = np.array(start, float), 0.0
    pts = [tuple(pos)]
    for _ in range(max(int(length // 5), 4)):
        dev = 0.45 * dev + rng.normal(0.0, 0.46)
        pos = pos + 5.0 * np.array([np.cos(heading + dev), np.sin(heading + dev)])
        pts.append(tuple(pos))
    tip = int(len(pts) * 0.7)
    cv.stroke(pts[:tip + 1], width, tone=DARK, height=height)
    cv.stroke(pts[tip:], width * 0.7, tone=DARK, height=height)
    for _ in range(forks):
        k = int(rng.integers(len(pts) // 4, 3 * len(pts) // 4))
        side = 1.0 if rng.random() < 0.5 else -1.0
        crack(cv, rng, pts[k], heading + side * rng.uniform(0.6, 1.1), length * rng.uniform(0.2, 0.35), width * 0.75, height, 0)


# ----------------------------------------------------------------------------- tiling sets
def water_runs(rng, w, h, period):
    """Signed tone layer: streaks hanging from the horizontal joints at y = 0, period, ..."""
    out = np.zeros((h, w))
    xs = np.arange(w) + 0.5
    for top in range(0, h, period):
        field = noise1(rng, w, 40) + 0.6 * noise1(rng, w, 110)
        on = field > np.percentile(field, 74)
        start = int(np.argmin(on))
        on = np.roll(on, -start)
        edges = np.flatnonzero(np.diff(np.concatenate([[0], on.astype(int), [0]])))
        runs = edges.reshape(-1, 2) + start
        pale = set(int(i) for i in rng.choice(len(runs), max(1, round(0.1 * len(runs))), replace=False))
        rows = (top + np.arange(period)) % h
        d = np.arange(period)[:, None] + 0.5
        wobble = 4.0 * noise1(rng, period, 11)[:, None]
        ragged = 22.0 * noise1(rng, w, 170) + 8.0 * noise1(rng, w, 330)
        inner = 0.8 + 0.2 * noise1(rng, w, 150)
        layer = np.zeros((period, w))
        for k, (a, b) in enumerate(runs):
            length = rng.uniform(0.25, 0.95) * period
            amp = 0.10 if k in pale else -rng.uniform(0.11, 0.20)
            soft = rng.uniform(3.0, 6.0)
            half = (b - a) / 2.0 * (1.0 - 0.35 * np.clip(d / length, 0.0, 1.0))
            dx = np.abs(wrapd(xs + wobble - (a + b) / 2.0, w))
            along = smoothstep(length + ragged, 0.3 * length, d)
            v = amp * smoothstep(half + soft, half - soft * 0.6, dx) * along * inner
            layer = np.where(np.abs(v) > np.abs(layer), v, layer)
        out[rows] += layer * (0.8 + 0.2 * np.clip(fbm(rng, w, period, (64, 8), 3), -1.0, 1.0))
    return out


def spalls(rng, w, h, p, count=5):
    """Coverage of flakes of lost surface skin; the first three break off along a horizontal joint."""
    px, py = grid(w, h)
    warp = fbm(rng, w, h, 24, 3)
    total = np.zeros((h, w))
    placed = []
    while len(placed) < count:
        r = rng.uniform(16.0, 42.0)
        cx, cy = rng.uniform(0, w), rng.uniform(0, h)
        side = None
        if len(placed) < 3:
            side = 1.0 if rng.random() < 0.5 else -1.0
            cy = (round(cy / p) * p + side * r * 0.3) % h
            if abs(wrapd(cx, p)) < r * 1.8:
                continue
        elif min(abs(wrapd(cx, p)), abs(wrapd(cy, p))) < r + 24:
            continue
        if any(np.hypot(wrapd(cx - ox, w), wrapd(cy - oy, h)) < 1.5 * (r + other) + 30 for ox, oy, other in placed):
            continue
        placed.append((cx, cy, r))
        dy = wrapd(py - cy, h)
        dist = np.hypot(wrapd(px - cx, w) / 1.25, dy * 1.15) * (1.0 + 0.4 * warp)
        m = smoothstep(r + 0.8, r - 0.8, dist)
        if side is not None:
            m = m * (wrapd(py - round(cy / p) * p, h) * side > 3.0)
        total = np.maximum(total, m)
    return total


def make_wall():
    rng = np.random.default_rng(SEEDS["wall"])
    p = 512
    cv = Canvas(1024, 1024)
    tones = {}
    for j in range(2):
        for i in range(2):
            tones[(i, j)] = 0.78 + rng.uniform(-0.035, 0.035)
            cv.rect(i * p, j * p, (i + 1) * p, (j + 1) * p, tone=tones[(i, j)])
    for j in range(2):
        for i in range(2):
            panel_chips(cv, rng, i * p, j * p, (i + 1) * p, (j + 1) * p, 3, tones[(i, j)])
    for k in rng.choice(4, 2, replace=False):
        i, j = int(k) % 2, int(k) // 2
        s = float(rng.integers(22, 29))
        vx = rng.uniform(i * p + 52, (i + 1) * p - 52 - s)
        vy = rng.uniform(j * p + 52, (j + 1) * p - 52 - s)
        cv.rect(vx, vy, vx + s, vy + s, tone=DARK, height=-1.2)
    for c in (0, p):
        cv.rect(c - 3, -1, c + 3, 1025, tone=MID, height=-1.0)
        cv.rect(-1, c - 3, 1025, c + 3, tone=MID, height=-1.0)
        cv.rect(c - 1, -1, c + 1, 1025, tone=DARK)
        cv.rect(-1, c - 1, 1025, c + 1, tone=DARK)
    # hairline cracks: one from a panel corner, two from a joint
    panels = [(int(k) % 2, int(k) // 2) for k in rng.choice(4, 3, replace=False)]
    for n, (i, j) in enumerate(panels):
        if n == 0:
            crack(cv, rng, (i * p + 4, j * p + 4), rng.uniform(0.5, 1.1), rng.uniform(260, 420), forks=2)
        elif n == 1:
            crack(cv, rng, (i * p + rng.uniform(120, 390), j * p + 3), rng.uniform(1.0, 2.1), rng.uniform(200, 380), forks=1)
        else:
            crack(cv, rng, (i * p + 3, j * p + rng.uniform(120, 390)), rng.uniform(-0.5, 0.5), rng.uniform(200, 340), forks=1)
    t, z = cv.finish()

    w = h = 1024
    px, py = grid(w, h)
    grain = fbm(rng, w, h, 128, 2)
    t += 0.075 * fbm(rng, w, h, 3, 4) + 0.03 * fbm(rng, w, h, 16, 3) + 0.022 * grain
    t += water_runs(rng, w, h, p)

    dy = wrapd(py, p)
    near_h = np.clip(1.0 - np.abs(dy) / np.where(dy < 0, 48.0, 32.0), 0.0, 1.0) * np.where(dy < 0, 1.0, 0.55)
    near_v = np.clip(1.0 - np.abs(wrapd(px, p)) / 36.0, 0.0, 1.0) * 0.7
    t -= 0.14 * np.maximum(near_h, near_v) ** 1.3 * patchy(rng, w, h, 12, 0.7, 0.8)

    m = spalls(rng, w, h, p)
    rim = m * (1.0 - shift(m, 2, 0, True))
    t += m * (-0.10 + 0.03 * grain) + 0.20 * rim
    z -= 0.35 * soften(m, True, True)

    pits = mask_canvas(w, h)
    for _ in range(350):
        cx, cy = rng.uniform(0, w), rng.uniform(0, h)
        pits.disk(cx, cy, rng.uniform(0.8, 2.2), tone=1.0)
    m = pits.finish()[0]
    t -= 0.12 * m
    z -= 0.2 * m

    z += 0.06 * lowfreq_fn(rng, w, h, 2, 2)(px, py) + 0.05 * fbm(rng, w, h, 6, 4) + 0.02 * fbm(rng, w, h, 90, 2)
    return finalize(t, TARGET["wall"]), z


def make_floor():
    rng = np.random.default_rng(SEEDS["floor"])
    p = 512
    w = h = 1024
    cv = Canvas(w, h)
    while True:
        offs = rng.uniform(-0.045, 0.045, (2, 2))
        sg = np.sign(offs)
        if not (sg[0, 0] == sg[1, 1] != sg[0, 1] == sg[1, 0]):
            break
    for j in range(2):
        for i in range(2):
            cv.rect(i * p, j * p, (i + 1) * p, (j + 1) * p, tone=0.74 + offs[j, i])
    for j in range(2):
        for i in range(2):
            panel_chips(cv, rng, i * p, j * p, (i + 1) * p, (j + 1) * p, 2.5, 0.74 + offs[j, i])

    # one broken-off slab corner: jagged crack line, the triangle below it sits lower
    broken = mask_canvas(w, h)
    i, j = int(rng.integers(0, 2)), int(rng.integers(0, 2))
    sx = 1 if rng.random() < 0.5 else -1
    sy = 1 if rng.random() < 0.5 else -1
    cx, cy = i * p + (0 if sx == 1 else p), j * p + (0 if sy == 1 else p)
    a = np.array([cx + sx * rng.uniform(90, 140), cy])
    b = np.array([cx, cy + sy * rng.uniform(90, 140)])
    perp = np.array([a[1] - b[1], b[0] - a[0]]) / np.linalg.norm(b - a)
    line = [a + (b - a) * k / 12 + perp * (rng.normal(0.0, 4.0) if 0 < k < 12 else 0.0) for k in range(13)]
    broken.poly([(cx, cy)] + [tuple(q) for q in line], tone=1.0)
    cv.stroke([tuple(q) for q in line], 2.0, tone=DARK, height=-0.6)

    for i, j in ((0, 0), (1, 0), (0, 1), (1, 1)):
        edge = rng.uniform(100, 412)
        if rng.random() < 0.5:
            start, heading = (i * p + edge, j * p + 3), rng.uniform(0.9, 2.2)
        else:
            start, heading = (i * p + 3, j * p + edge), rng.uniform(-0.65, 0.65)
        crack(cv, rng, start, heading, rng.uniform(130, 380), width=1.8, height=-0.6, forks=1)
    t, z = cv.finish()

    speck = mask_canvas(w, h)
    placed = 0
    while placed < 500:
        cx, cy = rng.uniform(0, w, 2)
        if min(abs(wrapd(cx, p)), abs(wrapd(cy, p))) < 9:
            continue
        light = rng.random() < 0.2
        delta = rng.uniform(0.05, 0.10) if light else -rng.uniform(0.07, 0.24)
        speck.disk(cx, cy, rng.uniform(1.0, 2.4), tone=delta, height=-0.15)
        placed += 1
    dt, dz = speck.finish()
    t += dt
    z += dz

    px, py = grid(w, h)
    grain = fbm(rng, w, h, 128, 2)
    t += 0.09 * fbm(rng, w, h, 3, 4) + 0.035 * fbm(rng, w, h, 16, 3) + 0.03 * grain

    # polished wear in the slab centres
    wear = fbm(rng, w, h, 9, 3)
    dist = np.hypot(wrapd(px - p / 2, p), wrapd(py - p / 2, p))
    t += 0.05 * smoothstep(210.0, 40.0, dist * (1.0 + 0.4 * wear))

    m = broken.finish()[0]
    t -= 0.08 * m
    z -= 0.4 * m

    # joints: wobbling lines, rounded slab edges, uneven dirt
    d = np.full((h, w), 1e9)
    for c in (0, p):
        d = np.minimum(d, np.abs(wrapd(px - c - 1.5 * noise1(rng, h, 48)[:, None], w)))
        d = np.minimum(d, np.abs(wrapd(py - c - 1.5 * noise1(rng, w, 48)[None, :], h)))
    t -= 0.22 * np.clip(1.0 - d / 26.0, 0.0, 1.0) ** 1.2 * patchy(rng, w, h, 10, 0.65, 0.65)
    z -= 0.35 * (1.0 - smoothstep(2.5, 12.5, d)) ** 2
    gap = smoothstep(3.3, 1.7, d)
    core = smoothstep(1.8, 0.4, d)
    t = t * (1.0 - gap) + (MID - 0.16 + 0.04 * grain) * gap
    t = t * (1.0 - core) + DARK * core
    z = z * (1.0 - gap) - 1.1 * gap
    z = soften(z, True, True)
    return finalize(t, TARGET["floor"]), z


def make_moss():
    """Moss cushion seen from close by: small round tufts pushed over each other, light tips and dark gaps."""
    rng = np.random.default_rng(SEEDS["moss"])
    w = h = 1024
    z = np.zeros((h, w))
    tone = np.zeros((h, w))
    for _ in range(36000):
        r = rng.uniform(3.0, 8.0)
        cx, cy = rng.uniform(0, w), rng.uniform(0, h)
        reach = int(r) + 1
        ys, xs = np.arange(int(cy) - reach, int(cy) + reach + 1), np.arange(int(cx) - reach, int(cx) + reach + 1)
        d2 = ((xs[None, :] + 0.5 - cx) ** 2 + (ys[:, None] + 0.5 - cy) ** 2) / (r * r)
        dome = np.where(d2 < 1.0, rng.uniform(0.0, 0.5) + np.sqrt(np.clip(1.0 - d2, 0.0, 1.0)) * r / 8.0, 0.0)
        at = np.ix_(ys % h, xs % w)
        top = dome > z[at]
        z[at] = np.where(top, dome, z[at])
        tone[at] = np.where(top, rng.uniform(-0.07, 0.07), tone[at])
    t = 0.38 + 0.36 * z + tone + 0.10 * fbm(rng, w, h, 4, 4) + 0.05 * fbm(rng, w, h, 160, 2)
    z = 0.9 * z + 0.25 * fbm(rng, w, h, 10, 3) + 0.05 * fbm(rng, w, h, 200, 1)
    return finalize(t, TARGET["moss"]), z


# ----------------------------------------------------------------------------- trim strips
# Each strip function draws on the canvas and returns the layers to composite after finish():
# post(t, z) -> (t, z).
def edge_noise(rng, w, h, depth, cells=(48, 6)):
    """Uneven dirt weight falling off from both long edges of a strip."""
    py = np.arange(h)[:, None] + 0.5
    return np.clip(1.0 - np.minimum(py, h - py) / depth, 0.0, 1.0) * patchy(rng, w, h, cells, 0.65, 0.65)


def small_chips(cv, rng, top, bottom, height=-0.35, hmode="min", count=4, length=(8, 34), depth=(4, 12)):
    """count chips per long edge; top/bottom = (tone, core_tone)."""
    edge_chips(cv, rng, count, "top", depth, length, *top, height=height, hmode=hmode)
    edge_chips(cv, rng, count, "bottom", depth, length, *bottom, height=height, hmode=hmode)


def strip_pilaster(cv, rng):
    w, h = cv.w, cv.h
    cv.rect(0, 0, w, h, tone=0.86, height=lambda px, py: -0.6 * np.clip(1 - np.minimum(py, h - py) / 14.0, 0, 1))
    cv.rect(0, 0, w, 14, tone=MID)
    cv.rect(0, h - 14, w, h, tone=MID)
    edge_chips(cv, rng, 9, "top", (6, 30), (10, 60), MID, LO)
    edge_chips(cv, rng, 9, "bottom", (6, 30), (10, 60), MID, LO)
    joint(cv, 0)
    joint(cv, 1024)
    # 3 cracks across the face, from alternating long edges, away from the joints
    for n, x in enumerate((330.0, 820.0, 1570.0)):
        start = (x + rng.uniform(-90, 90), 6.0 if n % 2 == 0 else h - 6.0)
        heading = (1.0 if n % 2 == 0 else -1.0) * np.pi / 2 + rng.uniform(-0.3, 0.3)
        crack(cv, rng, start, heading, rng.uniform(140, 250), forks=1 + n % 2)

    big = mask_canvas(w, h, False)
    for n in range(6):
        length, depth = rng.uniform(40, 160), rng.uniform(25, 70)
        x0 = n * w / 6 + rng.uniform(20, w / 6 - 180)
        y0, d = (0.0, 1.0) if n % 2 == 0 else (float(h), -1.0)
        u = np.concatenate([[0.0], np.sort(rng.uniform(0.0, 1.0, 11)), [1.0]])
        prof = np.sin(np.pi * u) ** 0.5 * rng.uniform(0.55, 1.0, u.size)
        prof = depth * prof / prof.max()
        big.poly([(x0, y0 - d * 2)] + list(zip(x0 + u * length, y0 + d * prof)) + [(x0 + length, y0 - d * 2)], tone=1.0)

    def post(t, z):
        px, py = grid(w, h)
        streak = np.zeros((h, w))
        for n in range(20):
            if n < 15:
                off = rng.uniform(10, 70)
                cy = off if n % 2 == 0 else h - off
            else:
                cy = rng.uniform(80, h - 80)
            half, length = rng.uniform(3, 15), rng.uniform(200, 900)
            cx, amp = rng.uniform(0, w), rng.uniform(0.07, 0.16)
            wobble = 3.0 * noise1(rng, w, 24)[None, :]
            across = smoothstep(half + 4.0, half * 0.2, np.abs(py - cy - wobble))
            along = smoothstep(length / 2, length * 0.15, np.abs(wrapd(px - cx, w)))
            streak = np.maximum(streak, amp * across * along)
        t -= streak * (0.85 + 0.15 * fbm(rng, w, h, (96, 24), 2))
        t -= 0.12 * edge_noise(rng, w, h, 30.0)
        m = big.finish()[0]
        rough = fbm(rng, w, h, (96, 12), 3)
        t = t * (1.0 - m) + (LO + (MID - LO) * np.clip(0.6 + 0.6 * rough, 0.0, 1.0)) * m
        z = z * (1.0 - m) + (-0.5 + 0.12 * rough) * m
        return t, z

    return post


def strip_slab_edge(cv, rng):
    w, h = cv.w, cv.h
    cv.rect(0, 0, w, 30, tone=HI)
    xs = [0.0]
    while xs[-1] < w:
        xs.append(xs[-1] + rng.uniform(12, 40))
    xs[-1] = float(w)
    ys = rng.uniform(208, 224, len(xs))
    ys[-1] = ys[0]
    pts = [(0, h + 2)] + list(zip(xs, ys)) + [(w, h + 2)]
    cv.poly(pts, tone=LO)
    band = mask_canvas(w, h, False)
    band.poly(pts, tone=1.0)
    edge_chips(cv, rng, 9, "top", (6, 22), (10, 60), MID, LO)
    joint(cv, 0)
    joint(cv, 1024)

    def post(t, z):
        px, py = grid(w, h)
        drip = np.zeros((h, w))
        for n in range(26):
            x = (n + rng.uniform(-0.4, 1.4)) * w / 26
            half, length = rng.uniform(1.5, 7.0), rng.uniform(30, 190)
            amp = rng.uniform(0.08, 0.22)
            d = py - 30.0
            width = half * (1.0 - 0.45 * np.clip(d / length, 0.0, 1.0))
            dx = np.abs(wrapd(px - x - 1.5 * noise1(rng, h, 7)[:, None], w))
            along = smoothstep(-3.0, 3.0, d) * smoothstep(length, length * 0.4, d)
            drip = np.maximum(drip, amp * smoothstep(width + 2.0, width - 1.5, dx) * along)
        t -= drip * (0.85 + 0.15 * fbm(rng, w, h, (128, 16), 2))
        t += band.finish()[0] * (0.08 * fbm(rng, w, h, (40, 5), 4) + 0.04 * fbm(rng, w, h, (160, 20), 2))
        return t, z

    return post


def strip_rail(cv, rng):
    w, h = cv.w, cv.h
    cv.rect(0, 0, w, h, tone=HI, height=lambda px, py: 0.9 * np.sin(np.pi * py / h))
    for _ in range(12):
        cx, cy = rng.uniform(0, w), rng.uniform(20, h - 20)
        r = rng.uniform(5, 15)
        ang = np.sort(rng.uniform(0, TWO_PI, 9))
        rad = r * rng.uniform(0.7, 1.15, 9)
        pts = [(cx + rr * np.cos(a), cy + rr * np.sin(a)) for rr, a in zip(rad, ang)]
        cv.poly(pts, tone=LO, height=-0.2, hmode="add")
        cv.disk(cx, cy, 1.0, tone=DARK)
    small_chips(cv, rng, (MID, LO), (MID, LO), height=-0.2, hmode="add")


def strip_door_frame(cv, rng):
    w, h = cv.w, cv.h

    def prof(px, py):
        return np.where(py < 70, 0.6, np.where(py < 95, 0.6 * (95 - py) / 25.0, 0.0))

    cv.rect(0, 0, w, h, tone=MID, height=prof)
    cv.rect(0, 0, w, 82.5, tone=HI)
    edge_chips(cv, rng, 8, "free", (5, 14), (10, 60), MID, LO, height=-0.4, y_base=82.5, d=-1, hmode="add")
    small_chips(cv, rng, (MID, LO), (LO, MID), height=-0.3, hmode="add", count=9, length=(6, 40), depth=(4, 18))

    def post(t, z):
        py = np.arange(h)[:, None] + 0.5
        t -= 0.15 * smoothstep(h - 70.0, h, py) * patchy(rng, w, h, (32, 4), 0.65, 0.65)
        return t, z

    return post


def strip_nosing(cv, rng):
    w, h = cv.w, cv.h
    cv.rect(0, 0, w, h, tone=MID,
            height=lambda px, py: -0.8 * (1 - np.sqrt(np.clip(1 - ((40 - np.minimum(py, 40)) / 40.0) ** 2, 0, 1))))
    cv.rect(0, 0, w, 40, tone=HI)
    edge_chips(cv, rng, 10, "top", (5, 18), (10, 60), MID, LO)
    cv.rect(0, 50.5, w, 53.5, tone=DARK, height=-0.6)
    small_chips(cv, rng, (MID, LO), (LO, MID))


def strip_bevel_frame(cv, rng):
    w, h = cv.w, cv.h
    cv.rect(0, 0, w, h, tone=MID, height=lambda px, py: -0.7 * np.clip(1 - np.minimum(py, h - py) / 24.0, 0, 1))
    cv.rect(0, 0, w, 24, tone=LO)
    cv.rect(0, h - 24, w, h, tone=LO)
    edge_chips(cv, rng, 4, "top", (8, 32), (10, 60), LO, DARK)
    edge_chips(cv, rng, 4, "bottom", (8, 32), (10, 60), LO, DARK)
    small_chips(cv, rng, (MID, LO), (MID, LO))


def strip_panel(cv, rng):
    w, h = cv.w, cv.h

    def lip(px, py):
        d = np.minimum(py, h - py)
        return np.where(d < 11, 0.4, np.where(d < 16, 0.4 * (16 - d) / 5.0, 0.0))

    cv.rect(0, 0, w, h, tone=HI, height=lip)
    for x in (0, 512, 1024, 1536):
        cv.rect(x - 1.5, -1, x + 1.5, h + 1, tone=MID, height=-0.4)
    for k in range(8):
        x = 128 + 256 * k
        for y in (5.5, h - 5.5):
            cv.disk(x, y, 5.0, tone=MID,
                    height=lambda px, py, x=x, y=y: 0.5 * np.sqrt(np.clip(1 - ((px - x) ** 2 + (py - y) ** 2) / 25.0, 0, 1)),
                    hmode="add")
    small_chips(cv, rng, (MID, LO), (MID, LO), hmode="add")


def strip_plain(cv, rng):
    w, h = cv.w, cv.h
    cv.rect(0, 0, w, h, tone=0.813)

    def post(t, z):
        t += 0.035 * fbm(rng, w, h, (5, 12), 3)
        t -= 0.09 * smoothstep(0.15, 0.95, fbm(rng, w, h, (4, 18), 3))
        return t, z

    return post


STRIP_FUNCS = [strip_pilaster, strip_slab_edge, strip_rail, strip_door_frame, strip_nosing, strip_bevel_frame, strip_panel, strip_plain]
MOTTLE = (0.05, 0.05, 0.05, 0.05, 0.05, 0.05, 0.05, 0.10)


def pad_rows(a):
    a[:3] = a[3]
    a[-3:] = a[-4]


def make_trim():
    rng = np.random.default_rng(SEEDS["trim"])
    ts, zs = [], []
    for fn, mottle, target in zip(STRIP_FUNCS, MOTTLE, TRIM_TARGET):
        cv = Canvas(TRIM_W, STRIP_H, wrapx=True, wrapy=False)
        post = fn(cv, rng)
        t, z = cv.finish()
        t += mottle * fbm(rng, TRIM_W, STRIP_H, (12, 2), 4) + 0.018 * fbm(rng, TRIM_W, STRIP_H, 256, 2)
        if post is not None:
            t, z = post(t, z)
        t = finalize(t, target)
        pad_rows(t)
        pad_rows(z)
        ts.append(t)
        zs.append(z)
    return ts, zs


# ----------------------------------------------------------------------------- output
def write_png(path, rgb):
    h, w, _ = rgb.shape
    raw = np.zeros((h, 1 + w * 3), np.uint8)
    raw[:, 1:] = rgb.reshape(h, w * 3)

    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0))
    png += chunk(b"IDAT", zlib.compress(raw.tobytes(), 6)) + chunk(b"IEND", b"")
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as f:
        f.write(png)


def png_size(path):
    with open(path, "rb") as f:
        head = f.read(26)
    assert head[:8] == b"\x89PNG\r\n\x1a\n" and head[12:16] == b"IHDR", path
    w, h, depth, ctype = struct.unpack(">IIBB", head[16:26])
    assert depth == 8 and ctype == 2, path
    return w, h


def build_maps(t, z, s, wrapy, mult=1.0):
    n = normals(z, s * mult, wrapy)
    ao = ao_map(z, wrapy)
    return n, ao


def gray(x):
    g = u8(to_srgb(x))
    return np.stack([g, g, g], -1)


def shade(t, n, ao):
    ndl = np.clip(n @ LIGHT, 0, 1)
    return t * ao * (ndl * 0.8 + 0.2)


def downsample2(a):
    h, w = a.shape
    return a.reshape(h // 2, 2, w // 2, 2).mean((1, 3))


def main():
    parser = argparse.ArgumentParser(description="Generate the stylized base textures.")
    parser.add_argument("--out", default=OUT_DIR, help="output directory (default: testbed/greybox/textures)")
    out_dir = os.path.abspath(parser.parse_args().out)
    t0 = time.time()
    self_test_normals()
    sets = {}
    for name, fn in (("wall", make_wall), ("floor", make_floor), ("moss", make_moss)):
        t, z = fn()
        n, ao = build_maps(t, z, STRENGTH[name], True)
        sets[name] = dict(t=t, z=z, n=n, ao=ao, wrapy=True)
    ts, zs = make_trim()
    ns, aos = [], []
    for i, (t, z) in enumerate(zip(ts, zs)):
        n, ao = build_maps(t, z, STRENGTH["trim"], False, S_TRIM_MULT.get(i, 1.0))
        pad_rows(n)
        pad_rows(ao)
        ns.append(n)
        aos.append(ao)
    sets["trim"] = dict(t=np.concatenate(ts), z=np.concatenate(zs), n=np.concatenate(ns), ao=np.concatenate(aos), wrapy=False)

    expect = {"wall": 1024, "floor": 1024, "moss": 1024, "trim": 2048}
    for name, d in sets.items():
        write_png(os.path.join(out_dir, name + "_color.png"), gray(d["t"]))
        write_png(os.path.join(out_dir, name + "_normal.png"), u8(d["n"] * 0.5 + 0.5))
        g = u8(d["ao"])
        write_png(os.path.join(out_dir, name + "_occlusion.png"), np.stack([g, g, g], -1))

    # preview contact sheet
    tiles = []
    for name in ("wall", "floor", "moss", "trim"):
        d = sets[name]
        nn = u8(d["n"] * 0.5 + 0.5).astype(np.float64) / 255.0 * 2.0 - 1.0
        nn /= np.linalg.norm(nn, axis=-1, keepdims=True)
        tiles.append(downsample2(shade(d["t"], nn, d["ao"])))
    gap = 8
    sheet = np.full((1024 + 2 * gap, sum(t.shape[1] for t in tiles) + gap * (len(tiles) + 1)), 0.02)
    x = gap
    for tl in tiles:
        sheet[gap:gap + tl.shape[0], x:x + tl.shape[1]] = tl
        x += tl.shape[1] + gap
    write_png(os.path.join(out_dir, "preview.png"), gray(sheet))

    # verification
    files = [f"{n}_{k}.png" for n in expect for k in ("color", "normal", "occlusion")]
    for f in files:
        name = f.split("_")[0]
        assert png_size(os.path.join(out_dir, f)) == (expect[name], expect[name]), f
    pw, ph = png_size(os.path.join(out_dir, "preview.png"))
    print(f"all 13 PNGs written to {out_dir} (sizes verified, preview {pw}x{ph})")
    for name, d in sets.items():
        n8 = u8(d["n"] * 0.5 + 0.5).astype(int)
        flat = np.all(np.abs(n8 - np.array([128, 128, 255])) <= 1, axis=-1).mean()
        print(f"{name:6s} mean_lin={d['t'].mean():.4f} dark={np.mean(d['t'] < 0.40):.4f} "
              f"ao_min={d['ao'].min():.3f} ao_max={d['ao'].max():.3f} flat_normal={flat:.4f}")
    for name in ("wall", "floor", "moss"):
        z = sets[name]["z"]
        seam_x = np.abs(z[:, 0] - z[:, -1]).max()
        inner_x = np.abs(np.diff(z, axis=1)).max()
        seam_y = np.abs(z[0] - z[-1]).max()
        inner_y = np.abs(np.diff(z, axis=0)).max()
        print(f"{name:6s} tiling: x seam={seam_x:.4f} interior max={inner_x:.4f} | y seam={seam_y:.4f} interior max={inner_y:.4f}")
        assert seam_x <= inner_x + 1e-9 and seam_y <= inner_y + 1e-9
    for i, t in enumerate(ts):
        print(f"trim strip {i} mean_lin={t.mean():.4f} dark={np.mean(t < 0.40):.4f}")
    print(f"time {time.time() - t0:.1f} s")
    for i, nm in enumerate(STRIPS):
        print(f"strip {i} {nm} v0={i * STRIP_H} v1={i * STRIP_H + STRIP_H - 1}")


if __name__ == "__main__":
    main()
