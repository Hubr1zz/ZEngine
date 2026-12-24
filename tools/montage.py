# Grid of PNG images: every input resized (nearest) to one cell, laid out row by row, separated by an 8 px dark gap.
# Labels live in the file names / reports, not in the image.
# Usage:  py -I tools/montage.py <out.png> <columns> <cell_width>x<cell_height> <a.png> <b.png> ...
# Pure Python (no PIL): PNG reading / writing and resizing come from tools/concept-compare.py.
import sys
from pathlib import Path

_source = (Path(__file__).resolve().parent / 'concept-compare.py').read_text(encoding='utf-8').rsplit('main()', 1)[0]
_compare = {}
exec(_source, _compare)
load_png, resize, save_png = _compare['load_png'], _compare['resize'], _compare['save_png']

GAP = 8
GAP_COLOR = bytes([16, 16, 16])


def main():
    if len(sys.argv) < 5:
        raise SystemExit('usage: montage.py <out.png> <columns> <width>x<height> <image.png>...')
    out_path, columns = sys.argv[1], int(sys.argv[2])
    cell_width, cell_height = (int(v) for v in sys.argv[3].split('x'))
    cells = [resize(load_png(path), cell_width, cell_height) for path in sys.argv[4:]]
    rows_count = (len(cells) + columns - 1) // columns
    width = columns * cell_width + (columns - 1) * GAP
    height = rows_count * cell_height + (rows_count - 1) * GAP
    blank = GAP_COLOR * cell_width
    gap = GAP_COLOR * GAP
    lines = []
    for r in range(rows_count):
        if r > 0:
            lines.extend([GAP_COLOR * width] * GAP)
        row_cells = cells[r * columns:(r + 1) * columns]
        for y in range(cell_height):
            lines.append(gap.join(cell[y] if i < len(row_cells) else blank for i, cell in enumerate(row_cells + [None] * (columns - len(row_cells)))))
    save_png(out_path, width, height, lines)
    print(f'montage: {out_path} ({width}x{height}, {len(cells)} images in {columns} columns)')


main()
