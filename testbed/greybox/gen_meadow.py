"""Maps of the S5 field test scenes, pure Python, byte-identical on every run: the meadow
(testbed/assets/meadow/meadow.scene) and the pond (testbed/assets/pond/pond.scene, see pond_main below).

  testbed/assets/meadow/height.png   129 x 129 RGBA8, corner-aligned height samples over the 192 m field:
                                     height = min + (R * 256 + G) / 65535 * (max - min), min/max in meadow.scene
  testbed/assets/meadow/density.png  256 x 256 RGBA8: R grass density 0..1 (blade keep probability),
                                     G dryness 0..1 (secondary palette row weight), B = 0, A = 255

Gentle hills from a few sines plus value noise; density = noise patches, a worn path winding through the middle and a
bare clearing around the origin's north; dryness rises on the hill tops.

Pond: 48 m field, 97 x 97 height samples (height.png, min -1 / max 2), a smooth bowl 7 m in radius and 0.9 m deep at the
origin for the shallow-water patch; density.png keeps grass out of the water and thickens it along the shore.

Run:  python -I testbed/greybox/gen_meadow.py
"""
import math
import os
import struct
import zlib

FIELD_SIZE = 192.0
HEIGHT_MIN = -1.0
HEIGHT_MAX = 5.0
HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.join(HERE, "..", "assets", "meadow")
POND_OUT = os.path.join(HERE, "..", "assets", "pond")
POND_SIZE = 48.0
POND_MIN = -1.0
POND_MAX = 2.0
POND_LEVEL = 0.25


def hash2(i, j, seed):
    h = (i * 374761393 + j * 668265263 + seed * 2246822519) & 0xFFFFFFFF
    h = ((h ^ (h >> 13)) * 1274126177) & 0xFFFFFFFF
    return ((h ^ (h >> 16)) & 0xFFFFFF) / float(0x1000000)


def value_noise(x, z, seed):
    i, j = math.floor(x), math.floor(z)
    fx, fz = x - i, z - j
    ux, uz = fx * fx * (3 - 2 * fx), fz * fz * (3 - 2 * fz)
    a, b = hash2(i, j, seed), hash2(i + 1, j, seed)
    c, d = hash2(i, j + 1, seed), hash2(i + 1, j + 1, seed)
    return a + (b - a) * ux + (c - a) * uz + (a - b - c + d) * ux * uz


def fbm(x, z, seed, octaves=4):
    total, amplitude, norm = 0.0, 1.0, 0.0
    for o in range(octaves):
        total += value_noise(x, z, seed + o * 17) * amplitude
        norm += amplitude
        x, z, amplitude = x * 2.03, z * 2.03, amplitude * 0.5
    return total / norm


def height(x, z):
    h = 1.2 * math.sin(x * 0.045 + 0.7) * math.cos(z * 0.038 - 0.4) + 0.6 * math.sin((x + z) * 0.071)
    h += 1.6 * (fbm(x / 40.0, z / 40.0, 3) - 0.5)
    return h + 1.0


def path_distance(x, z):
    # Worn path: z = 6 sin(x / 18) + x / 6, distance measured vertically (good enough for a gentle curve).
    return abs(z - (6.0 * math.sin(x / 18.0) + x / 6.0)) / math.sqrt(1.0 + (math.cos(x / 18.0) / 3.0 + 1.0 / 6.0) ** 2)


def density(x, z):
    d = 0.35 + 0.75 * fbm(x / 22.0, z / 22.0, 11)
    d *= 0.75 + 0.35 * fbm(x / 5.0, z / 5.0, 29)
    p = path_distance(x, z)
    if p < 2.5:
        d *= 0.08 + 0.92 * (p / 2.5) ** 2
    clearing = math.hypot(x + 14.0, z + 22.0)
    if clearing < 9.0:
        d *= max(0.0, (clearing - 5.0) / 4.0)
    return max(0.0, min(1.0, d))


def dryness(x, z):
    t = (height(x, z) - 1.6) / 2.0 + 0.5 * (fbm(x / 9.0, z / 9.0, 41) - 0.5)
    return max(0.0, min(1.0, t))


def write_png(path, width, height_px, rgba):
    raw = b"".join(b"\x00" + bytes(rgba[y * width * 4:(y + 1) * width * 4]) for y in range(height_px))

    def chunk(kind, data):
        body = kind + data
        return struct.pack(">I", len(data)) + body + struct.pack(">I", zlib.crc32(body) & 0xFFFFFFFF)

    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height_px, 8, 6, 0, 0, 0))
    png += chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b"")
    with open(path, "wb") as f:
        f.write(png)


def main():
    os.makedirs(OUT, exist_ok=True)
    n = 129
    rgba = bytearray(n * n * 4)
    for j in range(n):
        for i in range(n):
            x = -FIELD_SIZE / 2 + i * FIELD_SIZE / (n - 1)
            z = -FIELD_SIZE / 2 + j * FIELD_SIZE / (n - 1)
            q = round((min(max(height(x, z), HEIGHT_MIN), HEIGHT_MAX) - HEIGHT_MIN) / (HEIGHT_MAX - HEIGHT_MIN) * 65535)
            k = (j * n + i) * 4
            rgba[k:k + 4] = bytes((q >> 8, q & 0xFF, 0, 255))
    write_png(os.path.join(OUT, "height.png"), n, n, rgba)
    m = 256
    rgba = bytearray(m * m * 4)
    for j in range(m):
        for i in range(m):
            x = -FIELD_SIZE / 2 + i * FIELD_SIZE / (m - 1)
            z = -FIELD_SIZE / 2 + j * FIELD_SIZE / (m - 1)
            k = (j * m + i) * 4
            rgba[k:k + 4] = bytes((round(density(x, z) * 255), round(dryness(x, z) * 255), 0, 255))
    write_png(os.path.join(OUT, "density.png"), m, m, rgba)
    print("wrote", os.path.normpath(OUT))


def pond_height(x, z):
    h = 0.4 + 0.3 * (fbm(x / 12.0, z / 12.0, 53) - 0.5)
    r = math.hypot(x, z) / 7.0
    if r < 1.0:
        h -= 0.9 * (1.0 - r * r) ** 2
    return h


def pond_density(x, z):
    bed = pond_height(x, z)
    if bed < POND_LEVEL + 0.04:
        return 0.0
    shore = max(0.0, 1.0 - (bed - POND_LEVEL) / 0.25)
    d = 0.45 + 0.4 * fbm(x / 6.0, z / 6.0, 61) + 0.35 * shore
    return max(0.0, min(1.0, d))


def pond_main():
    os.makedirs(POND_OUT, exist_ok=True)
    n = 97
    rgba = bytearray(n * n * 4)
    for j in range(n):
        for i in range(n):
            x = -POND_SIZE / 2 + i * POND_SIZE / (n - 1)
            z = -POND_SIZE / 2 + j * POND_SIZE / (n - 1)
            q = round((min(max(pond_height(x, z), POND_MIN), POND_MAX) - POND_MIN) / (POND_MAX - POND_MIN) * 65535)
            k = (j * n + i) * 4
            rgba[k:k + 4] = bytes((q >> 8, q & 0xFF, 0, 255))
    write_png(os.path.join(POND_OUT, "height.png"), n, n, rgba)
    m = 192
    rgba = bytearray(m * m * 4)
    for j in range(m):
        for i in range(m):
            x = -POND_SIZE / 2 + i * POND_SIZE / (m - 1)
            z = -POND_SIZE / 2 + j * POND_SIZE / (m - 1)
            k = (j * m + i) * 4
            rgba[k:k + 4] = bytes((round(pond_density(x, z) * 255), round(0.3 * fbm(x / 8.0, z / 8.0, 71) * 255), 0, 255))
    write_png(os.path.join(POND_OUT, "density.png"), m, m, rgba)
    print("wrote", os.path.normpath(POND_OUT))


if __name__ == "__main__":
    main()
    pond_main()
