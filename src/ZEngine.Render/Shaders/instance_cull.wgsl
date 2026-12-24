// GPU-driven instance cull (S5), after gpu_instances.wgsl and hiz_common.wgsl (hiz_occluded). Three dispatches,
// deterministic output order (CPU mirror: GpuDriven/InstanceCullMath.cs):
//   cull_mark    one workgroup per 256 instances (one cell, one segment): cell test, then per instance the output bits
//                (1 main, 2 alt = grass dither fade, 4 shadow) and the workgroup's counts packed 10 bits each.
//   cull_offsets one workgroup: per segment and output an exclusive scan of the workgroup counts -> each workgroup's
//                offset in its draw's visible region; writes the indirect draw arguments.
//   cull_place   one workgroup per 256 instances: scan of the bits inside the workgroup, writes the instance indices.
// Each entry point has its own bind group layout (at most 7 storage buffers, under the default limit of 8).

struct Cull {
    planes: array<vec4f, 6>,
    camera: vec3f,
    sway_margin: f32,
    prev_view_proj: mat4x4f,
    hiz_size: vec2f,
    hiz_levels: u32,
    hiz_valid: u32,
    shadow_distance: f32,
    thin_start: f32,
    fade_width: f32,
    segment_count: u32,
}

struct Cell {
    min: vec3f,
    first: u32,
    max: vec3f,
    count: u32,
}

struct Segment {
    first_group: u32,
    group_count: u32,
    kind: u32,
    max_distance: f32,
    draws: vec4u,     // main, alt, shadow, unused (NO_DRAW = none)
}

struct DrawInfo {
    index_count: u32,   // indices of one batch (BATCH strips)
    first_index: u32,
    visible_base: u32,
    capacity: u32,
}

const NO_DRAW: u32 = 0xFFFFFFFFu;
const GROUP: u32 = 256u;

@group(0) @binding(0) var<uniform> cull: Cull;
@group(0) @binding(1) var<storage, read> instances: array<DrawInstance>;
@group(0) @binding(2) var<storage, read> cells: array<Cell>;
@group(0) @binding(3) var<storage, read> groups: array<vec2u>;
@group(0) @binding(4) var<storage, read> segments: array<Segment>;
@group(0) @binding(5) var<storage, read_write> flags: array<u32>;
@group(0) @binding(6) var<storage, read_write> group_counts: array<u32>;
@group(0) @binding(7) var<storage, read_write> group_offsets: array<u32>;   // 4 per workgroup: main, alt, shadow, unused
@group(0) @binding(8) var<storage, read> draw_infos: array<DrawInfo>;
@group(0) @binding(9) var<storage, read_write> args: array<u32>;             // 5 per draw (DrawIndexedIndirect, one instance = BATCH cards)
@group(0) @binding(10) var<storage, read_write> visible: array<u32>;
@group(0) @binding(11) var hiz: texture_2d<f32>;
@group(0) @binding(12) var<storage, read_write> counts: array<u32>;           // exact visible count per draw (stats, tests)

fn cell_visible(cell: Cell, seg: Segment) -> bool {
    if (cell.count == 0u) {
        return false;
    }
    let lo = cell.min - vec3f(cull.sway_margin);
    let hi = cell.max + vec3f(cull.sway_margin);
    var reach = seg.max_distance;
    if (seg.draws.z != NO_DRAW) {
        reach = max(reach, cull.shadow_distance);
    }
    let nearest = clamp(cull.camera, lo, hi);
    if (distance(nearest, cull.camera) >= reach) {
        return false;
    }
    if (seg.draws.z != NO_DRAW) {
        return true;   // the shadow output ignores the frustum
    }
    for (var p = 0u; p < 6u; p++) {
        let plane = cull.planes[p];
        let positive = select(lo, hi, plane.xyz >= vec3f(0.0));
        if (dot(plane.xyz, positive) + plane.w < 0.0) {
            return false;
        }
    }
    return true;
}

fn instance_flags(inst: DrawInstance, seg: Segment) -> u32 {
    if (inst.width <= 0.0 || inst.height <= 0.0) {
        return 0u;
    }
    let sphere = instance_sphere(inst);
    let r = sphere.w + cull.sway_margin;
    let d = distance(sphere.xyz, cull.camera);
    var f = 0u;
    if (seg.draws.z != NO_DRAW && d - r < cull.shadow_distance) {
        f = f | 4u;
    }
    if (d - r >= seg.max_distance) {
        return f;
    }
    for (var p = 0u; p < 6u; p++) {
        let plane = cull.planes[p];
        if (dot(plane.xyz, sphere.xyz) + plane.w + r < 0.0) {
            return f;
        }
    }
    if (cull.hiz_valid != 0u && hiz_occluded(sphere.xyz, r, cull.prev_view_proj, cull.hiz_size, cull.hiz_levels)) {
        return f;
    }
    if (seg.kind == KIND_BLADE) {
        let keep = grass_keep(distance(inst.pos, cull.camera), cull.thin_start, seg.max_distance);
        let h = seed_unit(inst.seed);
        if (h >= keep) {
            return f;
        }
        if (keep - h < cull.fade_width) {
            return f | 2u;
        }
    }
    return f | 1u;
}

// Bits 1, 2, 4 -> counts packed 10 bits each (main | alt << 10 | shadow << 20).
fn pack_bits(f: u32) -> u32 {
    return (f & 1u) | (((f >> 1u) & 1u) << 10u) | (((f >> 2u) & 1u) << 20u);
}

var<workgroup> wg_flag: u32;
var<workgroup> wg_counts: array<atomic<u32>, 3>;
var<workgroup> wg_scan: array<u32, 256>;

@compute @workgroup_size(256)
fn cull_mark(@builtin(workgroup_id) wid: vec3u, @builtin(local_invocation_index) li: u32) {
    let g = wid.x;
    let info = groups[g];
    let seg = segments[info.y];
    if (li == 0u) {
        wg_flag = select(0u, 1u, cell_visible(cells[info.x], seg));
        atomicStore(&wg_counts[0], 0u);
        atomicStore(&wg_counts[1], 0u);
        atomicStore(&wg_counts[2], 0u);
    }
    if (workgroupUniformLoad(&wg_flag) == 0u) {
        if (li == 0u) {
            group_counts[g] = 0u;
        }
        return;
    }
    let i = g * GROUP + li;
    let f = instance_flags(instances[i], seg);
    flags[i] = f;
    if ((f & 1u) != 0u) {
        atomicAdd(&wg_counts[0], 1u);
    }
    if ((f & 2u) != 0u) {
        atomicAdd(&wg_counts[1], 1u);
    }
    if ((f & 4u) != 0u) {
        atomicAdd(&wg_counts[2], 1u);
    }
    workgroupBarrier();
    if (li == 0u) {
        group_counts[g] = atomicLoad(&wg_counts[0]) | (atomicLoad(&wg_counts[1]) << 10u) | (atomicLoad(&wg_counts[2]) << 20u);
    }
}

// Inclusive Hillis-Steele scan of wg_scan (uniform control flow required).
fn scan_workgroup(li: u32) {
    for (var step = 1u; step < GROUP; step = step << 1u) {
        var v = wg_scan[li];
        if (li >= step) {
            v = v + wg_scan[li - step];
        }
        workgroupBarrier();
        wg_scan[li] = v;
        workgroupBarrier();
    }
}

@compute @workgroup_size(256)
fn cull_offsets(@builtin(local_invocation_index) li: u32) {
    for (var s = 0u; s < cull.segment_count; s++) {
        let seg = segments[s];
        for (var o = 0u; o < 3u; o++) {
            let draw = seg.draws[o];
            if (draw == NO_DRAW) {
                continue;
            }
            let per = (seg.group_count + GROUP - 1u) / GROUP;
            let end_all = seg.first_group + seg.group_count;
            let begin = min(seg.first_group + li * per, end_all);
            let end = min(begin + per, end_all);
            let shift = 10u * o;
            var sum = 0u;
            for (var g = begin; g < end; g++) {
                sum = sum + ((group_counts[g] >> shift) & 0x3FFu);
            }
            wg_scan[li] = sum;
            workgroupBarrier();
            scan_workgroup(li);
            var running = wg_scan[li] - sum;
            for (var g = begin; g < end; g++) {
                group_offsets[g * 4u + o] = running;
                running = running + ((group_counts[g] >> shift) & 0x3FFu);
            }
            let info = draw_infos[draw];
            let total = min(wg_scan[GROUP - 1u], info.capacity);
            let batches = (total + BATCH - 1u) / BATCH;
            // Pad the last batch with NO_INSTANCE (the vertex shader collapses those slots); capacity is a multiple of 256.
            if (li < batches * BATCH - total) {
                visible[info.visible_base + total + li] = NO_INSTANCE;
            }
            if (li == GROUP - 1u) {
                args[draw * 5u] = info.index_count;
                args[draw * 5u + 1u] = batches;
                args[draw * 5u + 2u] = info.first_index;
                args[draw * 5u + 3u] = 0u;
                args[draw * 5u + 4u] = 0u;
                counts[draw] = total;
            }
            workgroupBarrier();
        }
    }
}

@compute @workgroup_size(256)
fn cull_place(@builtin(workgroup_id) wid: vec3u, @builtin(local_invocation_index) li: u32) {
    let g = wid.x;
    if (li == 0u) {
        wg_flag = group_counts[g];
    }
    if (workgroupUniformLoad(&wg_flag) == 0u) {
        return;
    }
    let i = g * GROUP + li;
    let f = flags[i];
    let packed = pack_bits(f);
    wg_scan[li] = packed;
    workgroupBarrier();
    scan_workgroup(li);
    let exclusive = wg_scan[li] - packed;
    let seg = segments[groups[g].y];
    for (var o = 0u; o < 3u; o++) {
        if ((f & (1u << o)) == 0u) {
            continue;
        }
        let draw = seg.draws[o];
        let slot = group_offsets[g * 4u + o] + ((exclusive >> (10u * o)) & 0x3FFu);
        visible[draw_infos[draw].visible_base + slot] = i;
    }
}
