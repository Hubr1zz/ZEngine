"""What the asset generator scripts share: where files go, PNG and .glb writing, a unit vector.

Used by testbed/dressing/gen_*.py, testbed/greybox/gen_meadow.py and dress_a2_shaft.py.
Standard library only, so the scripts without numpy (gen_meadow.py) can use it; the functions that take
arrays only call methods of the arrays they are given.

Importing it: `python -I` and Blender's `-P` both leave the script's folder out of sys.path, so every script starts with
    sys.path.insert(0, str(Path(__file__).resolve().parents[<n>] / 'dressing'))
    import gen_common as common

Run the generators through tools/regen-assets.ps1 (one entry; it finds Blender and its Python). By default that writes to a
temporary folder and compares with the files in the repository: every generator is deterministic, byte for byte.

Not shared on purpose: the value noise, fbm and hash functions. gen_atlas.py, gen_base.py, gen_meadow.py, dress_a2_shaft.py and
build_city.py each have their own lattice and constants, and the checked-in assets depend on every bit of them."""
import json
import math
import os
import struct
import zlib
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]


def out_path(relative):
    """Where a generated file goes: below the repository, or below $ZENGINE_ASSET_OUT when that is set (same relative path).
    Inputs are always read from the repository (REPO)."""
    return Path(os.environ.get('ZENGINE_ASSET_OUT') or REPO) / relative


def write_bytes(path, data):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)


def unit(v):
    """v with length 1 (a numpy vector)."""
    return v / max(math.sqrt(v @ v), 1e-9)


# ---- PNG: 8 bit RGB or RGBA --------------------------------------------------------------------------------------------

def _chunk(tag, body):
    return struct.pack('>I', len(body)) + tag + body + struct.pack('>I', zlib.crc32(tag + body))


def _png(width, height, channels, scanlines, level):
    head = struct.pack('>IIBBBBB', width, height, 8, {3: 2, 4: 6}[channels], 0, 0, 0)
    return b'\x89PNG\r\n\x1a\n' + _chunk(b'IHDR', head) + _chunk(b'IDAT', zlib.compress(scanlines, level)) + _chunk(b'IEND', b'')


def png(width, height, channels, samples, level):
    """samples: bytes or bytearray, top row first. level: zlib level; the files in the repository were written with 6 or 9."""
    stride = width * channels
    assert len(samples) == stride * height
    return _png(width, height, channels, b''.join(b'\0' + samples[y * stride:(y + 1) * stride] for y in range(height)), level)


def png_of(pixels, level, up=False):
    """pixels: numpy uint8 (height, width, 3 or 4). up: row filter "up", much smaller than none for smooth pictures."""
    height, width, channels = pixels.shape
    if not up:
        return png(width, height, channels, pixels.tobytes(), level)
    rows = pixels.copy()
    rows[1:] -= pixels[:-1]
    return _png(width, height, channels, b''.join(b'\2' + row.tobytes() for row in rows), level)


# ---- .glb --------------------------------------------------------------------------------------------------------------

def glb(head, blob, separators=None):
    """The file: head is the glTF JSON as a dict (its buffers[0].byteLength already set), blob the binary part, padded to 4."""
    text = json.dumps(head, separators=separators).encode()
    text += b' ' * (-len(text) % 4)
    return struct.pack('<4sII', b'glTF', 2, 28 + len(text) + len(blob)) + struct.pack('<I4s', len(text), b'JSON') + text + struct.pack('<I4s', len(blob), b'BIN\0') + blob


def read_glb(path):
    """The header (dict) and the binary part (bytearray) of a .glb."""
    data = Path(path).read_bytes()
    size = struct.unpack_from('<I', data, 12)[0]
    return json.loads(data[20:20 + size]), bytearray(data[28 + size:])


class Buffer:
    """The binary part of a .glb while it is put together, with its buffer views and accessors.
    Give it the lists of an existing header to add to that file."""

    def __init__(self, blob=None, views=None, accessors=None):
        self.blob = bytearray() if blob is None else blob
        self.views = [] if views is None else views
        self.accessors = [] if accessors is None else accessors

    def pad(self):
        self.blob.extend(b'\0' * (-len(self.blob) % 4))

    def view(self, data, **more):
        self.pad()
        self.views.append({'buffer': 0, 'byteOffset': len(self.blob), 'byteLength': len(data), **more})
        self.blob.extend(data)
        return len(self.views) - 1

    def accessor(self, array, target, kind, component, **more):
        """array: numpy, one row per element. target 34962 vertices, 34963 indices; component 5126 float, 5125 uint."""
        self.accessors.append({'bufferView': self.view(array.tobytes(), target=target), 'componentType': component, 'count': len(array), 'type': kind, **more})
        return len(self.accessors) - 1
