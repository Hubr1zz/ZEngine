"""Writes testbed/assets/grass_sheet/sphere.glb: the 1 m sphere that stands in the grass of grass_sheet.scene.

Run from the repository root: python testbed/greybox/gen_grass_sheet.py   (standard library only)
"""
import json
import math
import struct
from pathlib import Path

OUTPUT = Path(__file__).resolve().parents[1] / "assets" / "grass_sheet" / "sphere.glb"
RINGS, SEGMENTS, RADIUS = 32, 64, 0.5

vertices = b""
for ring in range(RINGS + 1):
    polar = math.pi * ring / RINGS
    for segment in range(SEGMENTS + 1):
        around = 2 * math.pi * segment / SEGMENTS
        n = (math.sin(polar) * math.cos(around), math.cos(polar), math.sin(polar) * math.sin(around))
        vertices += struct.pack("<8f", *(RADIUS * c for c in n), *n, segment / SEGMENTS, ring / RINGS)
indices = b""
for ring in range(RINGS):
    for segment in range(SEGMENTS):
        a = ring * (SEGMENTS + 1) + segment
        b = a + SEGMENTS + 1
        indices += struct.pack("<6H", a, a + 1, b, a + 1, b + 1, b)

vertex_count, index_count = len(vertices) // 32, len(indices) // 2
gltf = {
    "asset": {"version": "2.0", "generator": "gen_grass_sheet.py"},
    "scene": 0,
    "scenes": [{"nodes": [0]}],
    "nodes": [{"mesh": 0, "name": "sphere"}],
    "materials": [{"name": "sheet_obstacle", "pbrMetallicRoughness": {"baseColorFactor": [0.693, 0.693, 0.693, 1], "metallicFactor": 0, "roughnessFactor": 0.5}}],
    "meshes": [{"primitives": [{"attributes": {"POSITION": 0, "NORMAL": 1, "TEXCOORD_0": 2}, "indices": 3, "material": 0}]}],
    "buffers": [{"byteLength": len(vertices) + len(indices)}],
    "bufferViews": [{"buffer": 0, "byteOffset": 0, "byteLength": len(vertices), "byteStride": 32, "target": 34962}, {"buffer": 0, "byteOffset": len(vertices), "byteLength": len(indices), "target": 34963}],
    "accessors": [
        {"bufferView": 0, "byteOffset": 0, "componentType": 5126, "count": vertex_count, "type": "VEC3", "min": [-RADIUS] * 3, "max": [RADIUS] * 3},
        {"bufferView": 0, "byteOffset": 12, "componentType": 5126, "count": vertex_count, "type": "VEC3"},
        {"bufferView": 0, "byteOffset": 24, "componentType": 5126, "count": vertex_count, "type": "VEC2"},
        {"bufferView": 1, "componentType": 5123, "count": index_count, "type": "SCALAR"},
    ],
}
text = json.dumps(gltf, separators=(",", ":")).encode()
text += b" " * (-len(text) % 4)
binary = vertices + indices
binary += b"\0" * (-len(binary) % 4)
total = 12 + 8 + len(text) + 8 + len(binary)
OUTPUT.write_bytes(struct.pack("<4sII", b"glTF", 2, total) + struct.pack("<I4s", len(text), b"JSON") + text + struct.pack("<I4s", len(binary), b"BIN\0") + binary)
print(f"{OUTPUT}: {vertex_count} vertices, {index_count // 3} triangles")
