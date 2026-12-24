# Side-by-side comparison image: concept on the left, engine screenshot on the right (resized to the concept's size with
# nearest sampling when they differ), separated by a 8 px dark gap.
# Usage:  python -I tools/concept-compare.py <concept.png> <engine.png> <out.png>
# Pure Python (no PIL): 8-bit RGB / RGBA PNG decoding and RGB encoding with zlib.
import struct, sys, zlib


def load_png(path):
    data = open(path, 'rb').read()
    pos, idat = 8, b''
    while pos < len(data):
        length, kind = struct.unpack('>I4s', data[pos:pos + 8])
        body = data[pos + 8:pos + 8 + length]
        pos += 12 + length
        if kind == b'IHDR':
            width, height, depth, color_type = struct.unpack('>IIBB', body[:10])
            if depth != 8 or color_type not in (2, 6):
                raise SystemExit(f'{path}: only 8-bit RGB/RGBA PNGs are supported')
        elif kind == b'IDAT':
            idat += body
    bpp = 3 if color_type == 2 else 4
    raw = zlib.decompress(idat)
    stride = width * bpp
    rows, prev, i = [], bytearray(stride), 0
    for _ in range(height):
        kind = raw[i]
        line = bytearray(raw[i + 1:i + 1 + stride])
        i += 1 + stride
        if kind == 2:
            line = bytearray((a + b) & 255 for a, b in zip(line, prev))
        elif kind != 0:
            for x in range(stride):
                a = line[x - bpp] if x >= bpp else 0
                b = prev[x]
                c = prev[x - bpp] if x >= bpp else 0
                if kind == 1:
                    line[x] = (line[x] + a) & 255
                elif kind == 3:
                    line[x] = (line[x] + (a + b) // 2) & 255
                else:
                    p = a + b - c
                    pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
                    line[x] = (line[x] + (a if pa <= pb and pa <= pc else b if pb <= pc else c)) & 255
        prev = line
        if bpp == 4:
            line = bytearray(v for j, v in enumerate(line) if j % 4 != 3)
        rows.append(bytes(line))
    return width, height, rows


def resize(image, width, height):
    w, h, rows = image
    if (w, h) == (width, height):
        return rows
    out = []
    for y in range(height):
        source = rows[min(h - 1, y * h // height)]
        out.append(b''.join(source[(x * w // width) * 3:(x * w // width) * 3 + 3] for x in range(width)))
    return out


def save_png(path, width, height, rows):
    def chunk(kind, body):
        return struct.pack('>I', len(body)) + kind + body + struct.pack('>I', zlib.crc32(kind + body) & 0xffffffff)
    raw = b''.join(b'\x00' + row for row in rows)
    header = struct.pack('>IIBBBBB', width, height, 8, 2, 0, 0, 0)
    open(path, 'wb').write(b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', header) + chunk(b'IDAT', zlib.compress(raw, 6)) + chunk(b'IEND', b''))


def main():
    concept_path, engine_path, out_path = sys.argv[1:4]
    width, height, concept = load_png(concept_path)
    engine = resize(load_png(engine_path), width, height)
    gap = bytes([16, 16, 16]) * 8
    save_png(out_path, width * 2 + 8, height, [c + gap + e for c, e in zip(concept, engine)])
    print(f'compare: {out_path} ({width * 2 + 8}x{height})')


main()
