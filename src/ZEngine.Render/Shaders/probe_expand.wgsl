// Real-time probes: fills the probes of a graded grid that are not traced, trilinear between the valid corners of their
// cell (ProbeBricks.Expand; the rows as in ExpandAux). Runs in place: it reads only traced probes and writes only the others.

@group(0) @binding(6) var<storage, read> probe_info: array<u32>;
// From word job.mode on, one word per interpolated valid probe: index | level << 30 (NO_PROBE = none here).
@group(0) @binding(7) var<storage, read> probe_list: array<u32>;
@group(0) @binding(9) var<storage, read_write> probe_out: array<vec4f>;

@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    if (id.x >= job.count) {
        return;
    }
    let entry = probe_list[job.mode + job.first + id.x];
    if (entry == NO_PROBE) {
        return;
    }
    let index = entry & 0x3FFFFFFFu;
    let step = 1u << (entry >> 30u);
    let probe = probe_cell(index);
    let inside = probe % vec3u(step);
    let f = vec3f(inside) / f32(step);
    var corners: array<u32, 8>;
    var weights: array<f32, 8>;
    var total = 0.0;
    for (var c = 0u; c < 8u; c++) {
        let offset = vec3u(c & 1u, (c >> 1u) & 1u, c >> 2u);
        let tri = mix(vec3f(1.0) - f, f, vec3f(offset));
        weights[c] = tri.x * tri.y * tri.z;
        if (weights[c] <= 0.0) {
            continue; // the corner may lie outside the grid
        }
        let corner = probe - inside + offset * step;
        if (any(corner >= gi.probe_dims)) {
            weights[c] = 0.0; // at the edge of a window
            continue;
        }
        corners[c] = probe_place(corner);
        let is_covered = gi.is_delta != 0u && probe_out[ALL_SKY * gi.probe_count + corners[c]].x > 0.5;
        if ((probe_info[corners[c]] >> 31u) == 0u || is_covered) {
            weights[c] = 0.0;
        }
        total += weights[c];
    }
    for (var state = 0u; state < PROBE_STATES; state++) {
        var sum = vec4f(0.0);
        for (var c = 0u; c < 8u; c++) {
            if (weights[c] > 0.0) {
                sum += probe_out[state * gi.probe_count + corners[c]] * weights[c];
            }
        }
        probe_out[state * gi.probe_count + index] = sum / max(total, 1e-6);
    }
    let rows = PROBE_STATES * gi.probe_count;
    // Two pairs of row and share: those of a delta are now and as baked (probe_gather.wgsl), else the second is empty.
    var best = vec4f(0.0);
    for (var c = 0u; c < 8u; c++) {
        if (weights[c] > 0.0) {
            let corner = probe_out[rows + corners[c]] * vec2f(1.0, weights[c]).xyxy;
            best = select(best, corner, (corner.yyww > best.yyww));
        }
    }
    var share = vec2f(0.0);
    for (var c = 0u; c < 8u; c++) {
        if (weights[c] > 0.0) {
            let corner = probe_out[rows + corners[c]];
            share += select(vec2f(0.0), corner.yw * weights[c], corner.xz == best.xz);
        }
    }
    share /= max(total, 1e-6);
    probe_out[rows + index] = vec4f(best.x, share.x, best.z, share.y);
}
