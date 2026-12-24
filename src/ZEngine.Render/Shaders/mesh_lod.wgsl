// Levels of detail of mesh instances, prepended to mesh_cull.wgsl (which picks them) and geometry.wgsl (which fades between
// them). CPU mirror: GpuDriven/Meshes/MeshLod.cs. An instance with several levels has one slot per level: the same transform,
// the same bounding sphere (around all levels) and its level and last level in slot_flags. How large that sphere is on the
// main camera's screen decides which slots are drawn, in the shadow views too.

struct MeshLod {
    camera: vec3f,         // main camera
    scale: f32,            // 1 / tan(vertical field of view / 2)
    switches: vec4f,       // xyz: below switches[k] of the screen height level k + 1 takes over (descending)
    fade: f32,             // both levels are drawn this far (relative) on both sides of a switch; 0 = none
    cull: f32,             // smaller ones are not drawn in the main view
    shadow_cull: f32,      // smaller ones cast no shadow
    shadow_bias: u32,      // levels the cascades after the first are coarser than the picture
    cascades: u32,         // cull views 1..cascades are the cascades of the main light
    forced: u32,           // LOD_FREE, or the level every instance is drawn with
    _pad0: u32,
    _pad1: u32,
}

@group(0) @binding(12) var<uniform> lod: MeshLod;

const LOD_FREE: u32 = 0xFFFFFFFFu;

fn slot_level(flags: u32) -> u32 {
    return (flags >> 2u) & 3u;
}

fn slot_last_level(flags: u32) -> u32 {
    return (flags >> 4u) & 3u;
}

// About the share of the screen height the sphere covers.
fn lod_size(sphere: vec4f) -> f32 {
    return sphere.w * lod.scale / max(distance(sphere.xyz, lod.camera), 1e-4);
}

fn lod_level(size: f32, last: u32) -> u32 {
    return min(u32(size < lod.switches.x) + u32(size < lod.switches.y) + u32(size < lod.switches.z), last);
}

// Whether the slot's level is the one (or, around a switch in the main view, one of the two) this view draws.
fn lod_selected(view: u32, flags: u32, sphere: vec4f) -> bool {
    let last = slot_last_level(flags);
    if (last == 0u) {
        return true;
    }
    let level = slot_level(flags);
    if (lod.forced != LOD_FREE) {
        return level == min(lod.forced, last);
    }
    let size = lod_size(sphere);
    if (view == 0u) {
        return size >= lod.cull && level >= lod_level(size * (1.0 + lod.fade), last) && level <= lod_level(size * (1.0 - lod.fade), last);
    }
    var wanted = lod_level(size, last);
    if (view > 1u && view <= lod.cascades) {
        wanted = min(wanted + lod.shadow_bias, last);
    }
    return size >= lod.shadow_cull && level == wanted;
}

// The noise values (from x up to y) at which a pixel belongs to this level: 0..1 away from the switches, and the two levels
// around a switch share the pixels.
fn lod_pixels(flags: u32, sphere: vec4f) -> vec2f {
    let last = slot_last_level(flags);
    if (last == 0u || lod.forced != LOD_FREE) {
        return vec2f(0.0, 1.0);
    }
    let level = slot_level(flags);
    var coarser = saturate((lod.switches.xyz / max(lod_size(sphere), 1e-6) - (1.0 - lod.fade)) / max(2.0 * lod.fade, 1e-6));
    var pixels = vec2f(0.0, 1.0);
    if (level < last) {
        pixels.x = coarser[level];
    }
    if (level > 0u) {
        pixels.y = coarser[level - 1u];
    }
    return pixels;
}
