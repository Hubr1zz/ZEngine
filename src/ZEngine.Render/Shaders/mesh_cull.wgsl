// GPU-driven cull of the mesh instance slots (MeshDrawResources), after hiz_common.wgsl and mesh_lod.wgsl. CPU mirror:
// GpuDriven/Meshes/MeshCullMath.cs. View 0 is the main view, views 1..V the shadow views of the frame (a view whose six
// planes are (0, 0, 0, 1) keeps everything: shadow views past the visible-list budget share it), view late_view the
// second occlusion phase. Every view owns `capacity` entries of the visible list and `words` words of the bit sets.
// Output order depends only on the input (bit sets, prefix sums; no atomics decide an order).
//   mesh_mark          one thread per 32 slots and view (dispatch y = view): live, shadow-casting for shadow views, the
//                      slot's level of detail is the one the view draws (mesh_lod.wgsl), the bounding sphere inside the six planes; the main view also tests the previous frame's pyramid and
//                      sets retest for the slots only the pyramid rejected.
//   mesh_offsets       one workgroup per view: exclusive prefix sum of the popcounts -> word_offsets, then per run the
//                      DrawIndexedIndirect arguments (index count, visible count, first index, base vertex, first entry).
//   mesh_place         one thread per word and view: the set slots in bit order into the view's visible region.
//   mesh_late_mark     one thread per word: the retest slots that this frame's pyramid does not hide -> bits[late_view].
//   mesh_offsets_late, mesh_place_late: the same two steps for late_view only.
// Each entry point has its own bind group layout (at most 5 storage buffers).

struct MeshCull {
    prev_view_proj: mat4x4f,   // the pyramid's view-projection for the first phase (previous frame, jittered)
    view_proj: mat4x4f,        // this frame's jittered view-projection (second phase)
    hiz_size: vec2f,
    hiz_levels: u32,
    hiz_valid: u32,            // 1 = the first phase tests occlusion
    words: u32,                // capacity / 32
    capacity: u32,
    run_count: u32,
    enabled: u32,              // cull.enabled; 0 = every live slot (casting slots in shadow views) of the right level is visible
    late_view: u32,
    shadow_runs: u32,
    shadow_args_base: u32,     // first draw of the shadow views (draw index, 5 u32 each)
    late_args_base: u32,       // first draw of the second phase
}

struct Run {
    first_slot: u32,
    count: u32,
    first_index: u32,
    index_count: u32,
    base_vertex: u32,
    args_main: u32,
    args_shadow: u32,
    pad: u32,
}

const NONE: u32 = 0xFFFFFFFFu;
const LIVE: u32 = 1u;
const CASTS: u32 = 2u;
const GROUP: u32 = 256u;

@group(0) @binding(0) var<uniform> cull: MeshCull;
@group(0) @binding(1) var<storage, read> bounds: array<vec4f>;
@group(0) @binding(2) var<storage, read> slot_flags: array<u32>;
@group(0) @binding(3) var<storage, read> planes: array<vec4f>;          // 6 per view
@group(0) @binding(4) var<storage, read_write> bits: array<u32>;        // words per view
@group(0) @binding(5) var<storage, read_write> retest: array<u32>;      // words
@group(0) @binding(6) var<storage, read_write> word_offsets: array<u32>;
@group(0) @binding(7) var<storage, read> runs: array<Run>;
@group(0) @binding(8) var<storage, read_write> args: array<u32>;        // 5 per draw
@group(0) @binding(9) var<storage, read_write> counts: array<u32>;      // visible entries per view (statistics)
@group(0) @binding(10) var hiz: texture_2d<f32>;
@group(0) @binding(11) var<storage, read_write> visible: array<u32>;

fn outside(view: u32, sphere: vec4f) -> bool {
    for (var p = 0u; p < 6u; p++) {
        let plane = planes[view * 6u + p];
        if (dot(plane.xyz, sphere.xyz) + plane.w < -sphere.w * length(plane.xyz)) {
            return true;
        }
    }
    return false;
}

@compute @workgroup_size(64)
fn mesh_mark(@builtin(global_invocation_id) gid: vec3u) {
    let word = gid.x;
    let view = gid.y;
    if (word >= cull.words) {
        return;
    }
    var found = 0u;
    var again = 0u;
    for (var b = 0u; b < 32u; b++) {
        let slot = word * 32u + b;
        let f = slot_flags[slot];
        if ((f & LIVE) == 0u || (view != 0u && (f & CASTS) == 0u)) {
            continue;
        }
        let sphere = bounds[slot];
        if (!lod_selected(view, f, sphere)) {
            continue;
        }
        if (cull.enabled == 0u) {
            found = found | (1u << b);
            continue;
        }
        if (outside(view, sphere)) {
            continue;
        }
        if (view == 0u && cull.hiz_valid != 0u && hiz_occluded(sphere.xyz, sphere.w, cull.prev_view_proj, cull.hiz_size, cull.hiz_levels)) {
            again = again | (1u << b);
            continue;
        }
        found = found | (1u << b);
    }
    bits[view * cull.words + word] = found;
    if (view == 0u) {
        retest[word] = again;
    }
}

@compute @workgroup_size(64)
fn mesh_late_mark(@builtin(global_invocation_id) gid: vec3u) {
    let word = gid.x;
    if (word >= cull.words) {
        return;
    }
    var pending = retest[word];
    var found = 0u;
    while (pending != 0u) {
        let b = firstTrailingBit(pending);
        pending = pending & (pending - 1u);
        let sphere = bounds[word * 32u + b];
        if (!hiz_occluded(sphere.xyz, sphere.w, cull.view_proj, cull.hiz_size, cull.hiz_levels)) {
            found = found | (1u << b);
        }
    }
    bits[cull.late_view * cull.words + word] = found;
}

var<workgroup> wg_scan: array<u32, 256>;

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

// Visible entries of the view before slot s (s may be capacity: everything).
fn prefix(view: u32, s: u32, total: u32) -> u32 {
    let w = s / 32u;
    if (w >= cull.words) {
        return total;
    }
    let index = view * cull.words + w;
    return word_offsets[index] + countOneBits(bits[index] & ((1u << (s % 32u)) - 1u));
}

fn offsets(view: u32, li: u32) {
    let base = view * cull.words;
    let per = (cull.words + GROUP - 1u) / GROUP;
    let begin = min(li * per, cull.words);
    let end = min(begin + per, cull.words);
    var sum = 0u;
    for (var w = begin; w < end; w++) {
        sum = sum + countOneBits(bits[base + w]);
    }
    wg_scan[li] = sum;
    workgroupBarrier();
    scan_workgroup(li);
    var running = wg_scan[li] - sum;
    for (var w = begin; w < end; w++) {
        word_offsets[base + w] = running;
        running = running + countOneBits(bits[base + w]);
    }
    let total = wg_scan[GROUP - 1u];
    storageBarrier();
    workgroupBarrier();
    if (li == 0u) {
        counts[view] = total;
    }
    for (var r = li; r < cull.run_count; r = r + GROUP) {
        let run = runs[r];
        var draw = NONE;
        if (view == 0u) {
            draw = run.args_main;
        } else if (view == cull.late_view) {
            draw = cull.late_args_base + run.args_main;
        } else if (run.args_shadow != NONE) {
            draw = cull.shadow_args_base + (view - 1u) * cull.shadow_runs + run.args_shadow;
        }
        if (run.args_main == NONE || draw == NONE) {
            continue;
        }
        let first = prefix(view, run.first_slot, total);
        let count = prefix(view, run.first_slot + run.count, total) - first;
        args[draw * 5u] = run.index_count;
        args[draw * 5u + 1u] = count;
        args[draw * 5u + 2u] = run.first_index;
        args[draw * 5u + 3u] = run.base_vertex;
        args[draw * 5u + 4u] = view * cull.capacity + first;
    }
}

fn place(view: u32, word: u32) {
    let index = view * cull.words + word;
    var pending = bits[index];
    var slot = view * cull.capacity + word_offsets[index];
    while (pending != 0u) {
        let b = firstTrailingBit(pending);
        pending = pending & (pending - 1u);
        visible[slot] = word * 32u + b;
        slot = slot + 1u;
    }
}

@compute @workgroup_size(256)
fn mesh_offsets(@builtin(workgroup_id) wid: vec3u, @builtin(local_invocation_index) li: u32) {
    offsets(wid.y, li);
}

@compute @workgroup_size(256)
fn mesh_offsets_late(@builtin(local_invocation_index) li: u32) {
    offsets(cull.late_view, li);
}

@compute @workgroup_size(64)
fn mesh_place(@builtin(global_invocation_id) gid: vec3u) {
    if (gid.x >= cull.words) {
        return;
    }
    place(gid.y, gid.x);
}

@compute @workgroup_size(64)
fn mesh_place_late(@builtin(global_invocation_id) gid: vec3u) {
    if (gid.x >= cull.words) {
        return;
    }
    place(cull.late_view, gid.x);
}
