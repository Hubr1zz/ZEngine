// GPU-driven instances (S5), prepended after common.wgsl by the cull, card, shadow and grass shaders.
// Mirrors GpuDriven/DrawInstance.cs (layout, packing) and GpuDriven/InstanceTemplates.cs (card_vertex, instance_sphere).

struct DrawInstance {
    pos: vec3f,            // anchor: card bottom centre, hang top, flat centre, blade root (world)
    width: f32,            // <= 0 = empty slot
    axis: u32,             // octahedral snorm16 x 2: growth axis (flat: image up on the surface)
    facing: u32,           // facing normal, perpendicular to the axis (flat: surface normal)
    shade: u32,            // shading normal
    height: f32,
    uv0: u32,              // unorm16 x 2: atlas rect origin
    uv1: u32,              // unorm16 x 2: atlas rect size
    bend: f32,             // tip lean along the facing normal, in heights
    look: u32,             // unorm16 x 2: luminance x 0.5, wind phase
    material_kind: u32,    // bits 0..15 material, 16..19 kind
    cell: u32,
    seed: u32,             // grass thinning hash
    extra: u32,
}

// Uniform behind a 256-byte dynamic offset per indirect draw.
struct DrawSlot {
    visible_base: u32,
    kind: u32,
    segments: u32,
    _pad: u32,
}

const KIND_FLAT: u32 = 0u;
const KIND_CARD: u32 = 1u;
const KIND_HANG: u32 = 2u;
const KIND_BLADE: u32 = 3u;

fn instance_kind(inst: DrawInstance) -> u32 {
    return (inst.material_kind >> 16u) & 0xFu;
}

fn instance_material(inst: DrawInstance) -> u32 {
    return inst.material_kind & 0xFFFFu;
}

fn oct_decode(packed: u32) -> vec3f {
    let p = unpack2x16snorm(packed);
    var n = vec3f(p.x, p.y, 1.0 - abs(p.x) - abs(p.y));
    let t = max(-n.z, 0.0);
    n.x = n.x + select(t, -t, n.x >= 0.0);
    n.y = n.y + select(t, -t, n.y >= 0.0);
    return normalize(n);
}

// Conservative bounding sphere (centre, radius) before wind and interaction.
fn instance_sphere(inst: DrawInstance) -> vec4f {
    let h = inst.height;
    let w = inst.width;
    let kind = instance_kind(inst);
    if (kind == KIND_FLAT) {
        return vec4f(inst.pos, 0.5 * sqrt(w * w + h * h) + 0.02);
    }
    let center = inst.pos + oct_decode(inst.axis) * (h * 0.5);
    if (kind == KIND_BLADE) {
        return vec4f(center, h * 1.2 + w * 0.5);
    }
    return vec4f(center, h * (0.5 + abs(inst.bend)) + w * 0.5 + 0.02);
}

struct TemplateVertex {
    world: vec3f,    // before wind
    uv: vec2f,
    sway: f32,       // wind weight, 0 at the anchor
}

// Batched draws: one GPU instance covers BATCH visible cards and its index template repeats the strip BATCH times.
// Returns (slot in the draw's visible region, strip vertex). Mirrors InstanceTemplates.BatchVertex.
const BATCH: u32 = 64u;
const NO_INSTANCE: u32 = 0xFFFFFFFFu;

fn batch_vertex(instance_index: u32, vertex_index: u32, segments: u32) -> vec2u {
    let strip = (segments + 1u) * 2u;
    return vec2u(instance_index * BATCH + vertex_index / strip, vertex_index % strip);
}

// Strip vertex of a flat, card or hang instance: level vertex_index / 2 of `segments`, side vertex_index % 2.
// Same formulas as FoliageMeshBuilder, so the cards match the old baked meshes.
fn card_vertex(inst: DrawInstance, vertex_index: u32, segments: u32) -> TemplateVertex {
    let kind = instance_kind(inst);
    let level = vertex_index / 2u;
    let side = vertex_index % 2u;
    let s = f32(level) / f32(segments);
    let axis = oct_decode(inst.axis);
    let facing = oct_decode(inst.facing);
    let right = normalize(cross(axis, facing));
    let hw = inst.width * 0.5;
    let uv0 = unpack2x16unorm(inst.uv0);
    let uv1 = unpack2x16unorm(inst.uv1);
    var out: TemplateVertex;
    let u = select(uv0.x, uv0.x + uv1.x, side == 1u);
    var center: vec3f;
    var v: f32;
    out.sway = 0.0;
    if (kind == KIND_FLAT) {
        center = inst.pos + facing * 0.01 + axis * (inst.height * 0.5) - axis * (inst.height * s);
        v = uv0.y + uv1.y * s;
    } else {
        let hanging = kind == KIND_HANG;
        center = inst.pos + axis * (inst.height * s) + facing * (inst.bend * inst.height * s * s);
        v = select(uv0.y + uv1.y * (1.0 - s), uv0.y + uv1.y * s, hanging);
        if (s > 0.0) {
            out.sway = pow(s, select(2.0, 1.5, hanging));
        }
    }
    out.world = center + right * select(-hw, hw, side == 1u);
    out.uv = vec2f(u, v);
    return out;
}

// Grass keep fraction at distance d (InstanceCullMath.GrassKeep).
fn grass_keep(d: f32, thin_start: f32, max_distance: f32) -> f32 {
    return clamp((max_distance - d) / max(max_distance - thin_start, 1e-3), 0.0, 1.0);
}

fn seed_unit(seed: u32) -> f32 {
    return f32(seed & 0xFFFFFFu) / 16777216.0;
}
