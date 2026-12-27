"""Compares two PNG frames within the tolerance of the picture check (docs/离线测试与检查入口.md 10.2).

    python -I tools/frame-diff.py a.png b.png

Prints "same" or "different", the pixels with a channel more than 2 levels off, all pixels that differ and the largest
difference. Exit 0 = same, 1 = different: over 0.05 % of the pixels are more than 2 levels off. For frames with particles,
whose blending order may change from run to run (docs/粒子系统.md 第 5 节).
"""
import sys
from pathlib import Path

# PNG reading comes from tools/concept-compare.py, as in tools/montage.py.
_source = (Path(__file__).resolve().parent / 'concept-compare.py').read_text(encoding='utf-8').rsplit('main()', 1)[0]
_compare = {}
exec(_source, _compare)
load_png = _compare['load_png']

CHANNEL = 2
PIXELS = 0.0005


def main():
    width_a, height_a, a = load_png(sys.argv[1])
    width_b, height_b, b = load_png(sys.argv[2])
    if (width_a, height_a) != (width_b, height_b):
        print('different: sizes')
        return 1
    off = differing = largest = 0
    for row_a, row_b in zip(a, b):
        if row_a == row_b:
            continue
        for x in range(0, len(row_a), len(row_a) // width_a):
            delta = max(abs(p - q) for p, q in zip(row_a[x:x + 3], row_b[x:x + 3]))
            differing += delta > 0
            off += delta > CHANNEL
            largest = max(largest, delta)
    same = off <= PIXELS * width_a * height_a
    print(f"{'same' if same else 'different'}: {off} pixel(s) more than {CHANNEL} levels off, {differing} differ, max {largest}")
    return 0 if same else 1


if __name__ == '__main__':
    sys.exit(main())
