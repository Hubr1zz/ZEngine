# TAA off / on zoom sheet: for each region, the crop from <off.png> (left) and <on.png> (right) scaled up with nearest
# sampling, rows stacked with an 8 px dark gap. Also prints the mean absolute difference per channel (0..255) of the two
# full images and of each region.
# Usage:  python -I tools/taa-crops.py <off.png> <on.png> <out.png> <scale> x,y,w,h [x,y,w,h ...]
# Pure Python: reuses the PNG decoder / encoder of tools/concept-compare.py.
import os, sys

source = open(os.path.join(os.path.dirname(os.path.abspath(__file__)), 'concept-compare.py'), encoding='utf-8').read()
helpers = {}
exec(source.rsplit('main()', 1)[0], helpers)
load_png, save_png = helpers['load_png'], helpers['save_png']


def crop(rows, x, y, w, h, scale):
    out = []
    for row in rows[y:y + h]:
        line = b''.join(row[(x + i) * 3:(x + i) * 3 + 3] * scale for i in range(w))
        out.extend([line] * scale)
    return out


def mean_difference(a, b):
    total = sum(abs(p - q) for ra, rb in zip(a, b) for p, q in zip(ra, rb))
    return total / (len(a) * len(a[0]))


def main():
    off_path, on_path, out_path, scale = sys.argv[1], sys.argv[2], sys.argv[3], int(sys.argv[4])
    regions = [tuple(int(v) for v in arg.split(',')) for arg in sys.argv[5:]]
    width, height, off = load_png(off_path)
    width_on, height_on, on = load_png(on_path)
    if (width, height) != (width_on, height_on):
        raise SystemExit('size mismatch')
    print(f'full image: mean |off - on| {mean_difference(off, on):.3f}/255')
    gap = 8
    sheet_width = max(w for _, _, w, _ in regions) * scale * 2 + gap
    dark = bytes([16, 16, 16])
    rows = []
    for x, y, w, h in regions:
        left, right = crop(off, x, y, w, h, scale), crop(on, x, y, w, h, scale)
        pad = dark * (sheet_width - (w * scale * 2 + gap))
        rows.extend(l + dark * gap + r + pad for l, r in zip(left, right))
        rows.extend([dark * sheet_width] * gap)
        region_off = [row[x * 3:(x + w) * 3] for row in off[y:y + h]]
        region_on = [row[x * 3:(x + w) * 3] for row in on[y:y + h]]
        print(f'region {x},{y},{w},{h}: mean |off - on| {mean_difference(region_off, region_on):.3f}/255')
    save_png(out_path, sheet_width, len(rows), rows)
    print(f'taa-crops: {out_path} ({sheet_width}x{len(rows)}, left = off, right = on, x{scale})')


main()
