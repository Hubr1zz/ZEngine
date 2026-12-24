// Real-time probes, step 4: one [1, 2, 1] pass along the axis job.mode over all coefficients (ProbeBaker.SmoothAxis);
// invalid probes and those behind a wall count as missing. In a streamed world a probe inside a moving thing (is_covered)
// counts as missing too. The picture still reads it, so it takes the mean of its neighbours over the three passes: their
// number so far is in y of its sky.

@group(0) @binding(6) var<storage, read> probe_info: array<u32>;
@group(0) @binding(8) var<storage, read> probe_in: array<vec4f>;
@group(0) @binding(9) var<storage, read_write> probe_out: array<vec4f>;

fn is_covered(index: u32) -> bool {
    return gi.is_delta != 0u && probe_in[ALL_SKY * gi.probe_count + index].x > 0.5;
}

@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    if (id.x >= job.count) {
        return;
    }
    let index = job.first + id.x;
    let info = probe_info[index];
    let axis = job.mode;
    let cell = probe_cell(index);
    let coordinate = cell[axis];
    let step = vec3u(vec3u(0u, 1u, 2u) == vec3u(axis));
    let below = probe_place(cell - min(step, cell));
    let above = probe_place(min(cell + step, gi.probe_dims - vec3u(1u)));
    let shift = axis * 10u;
    var has_low = false;
    var has_high = false;
    if ((info >> 31u) != 0u) {
        if (coordinate > 0u) {
            let low = probe_info[below];
            has_low = (low >> 31u) != 0u && ((low >> shift) & 31u) == 31u && ((info >> (shift + 5u)) & 31u) == 31u;
        }
        if (coordinate + 1u < gi.probe_dims[axis]) {
            let high = probe_info[above];
            has_high = (high >> 31u) != 0u && ((info >> shift) & 31u) == 31u && ((high >> (shift + 5u)) & 31u) == 31u;
        }
    }
    let is_filled = is_covered(index);
    let flags = ALL_SKY * gi.probe_count + index;
    let use_low = has_low && !is_covered(below);
    let use_high = has_high && !is_covered(above);
    for (var state = 0u; state < PROBE_STATES; state++) {
        let grid = state * gi.probe_count;
        var own = 2.0;
        // The last grid of a window is the bake's: no moving thing was there (BAKED_BEFORE).
        let is_bake = gi.is_delta != 0u && state == FIRST_SKY;
        let take_low = select(use_low, has_low, is_bake);
        let take_high = select(use_high, has_high, is_bake);
        if (is_filled && !is_bake) {
            own = probe_in[flags].y;
        }
        let weight = own + select(0.0, 1.0, take_low) + select(0.0, 1.0, take_high);
        var sum = own * probe_in[grid + index];
        if (take_low) {
            sum += probe_in[grid + below];
        }
        if (take_high) {
            sum += probe_in[grid + above];
        }
        probe_out[grid + index] = sum / max(weight, 1.0);
    }
    if (gi.is_delta != 0u) {
        let found = select(0.0, 1.0, use_low) + select(0.0, 1.0, use_high);
        probe_out[flags] = select(vec4f(0.0), vec4f(1.0, probe_in[flags].y + found, 0.0, 0.0), is_filled);
    }
}
