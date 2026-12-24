// Real-time probes, step 3: every probe of the list sums the light its rays see into L1 coefficients (VoxelGi.cs). One
// set of rays gives both the first bounce, which lights the surfels of the next round, and all bounces.

@group(0) @binding(5) var<storage, read> surfel_light: array<vec4u>;
@group(0) @binding(7) var<storage, read> probe_list: array<u32>;
@group(0) @binding(9) var<storage, read_write> probe_out: array<vec4f>;
@group(0) @binding(10) var<storage, read> far_triangles: array<FarTriangle>;
@group(0) @binding(11) var<storage, read> hits: array<u32>;
@group(0) @binding(19) var<storage, read> beams_seen: array<vec4f>; // probe_beams.wgsl

fn slot_row(slot: u32) -> f32 {
    return f32(gi.slot_rows[slot >> 2u][slot & 3u]);
}

@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    if (id.x >= job.count) {
        return;
    }
    let entry = job.first + id.x;
    let rotation = normalize(vec4f(unpack2x16snorm(probe_list[entry * 3u]), unpack2x16snorm(probe_list[entry * 3u + 1u])));
    let index = probe_list[entry * 3u + 2u];
    if (index == NO_PROBE) {
        return;
    }

    var sums: array<vec4f, PROBE_STATES>;
    var rows: array<f32, ROW_SLOTS>;
    for (var r = 0u; r < gi.rays; r++) {
        let hit = hits[entry * gi.rays + r];
        if (hit == HIT_BACK) {
            continue;
        }
        let basis = vec4f(SH_Y0, SH_Y1 * rotate(rotation, fibonacci(r)));
        if (hit == HIT_NOTHING) {
            sums[FIRST_SKY] += basis * gi.miss_radiance;
            continue;
        }
        var emission = vec2f(0.0);
        var is_emissive = true;
        if (hit >= HIT_FAR) {
            emission = unpack2x16float(far_triangles[hit - HIT_FAR].light);
        } else {
            is_emissive = (surfels[hit].place & EMISSIVE) != 0u;
            emission = unpack2x16float(surfels[hit].light);
        }
        if (is_emissive) {
            sums[FIRST_OPEN] += basis * emission.x;
            sums[FIRST_CLOSED] += basis * emission.x;
            sums[FIRST_SKY] += basis * emission.y;
            continue;
        }
        let light = surfel_light[hit];
        let direct = unpack2x16float(light.x);
        let indirect = unpack2x16float(light.y);
        sums[FIRST_OPEN] += basis * direct.x;
        sums[FIRST_CLOSED] += basis * direct.y;
        sums[ALL_OPEN] += basis * indirect.x;
        sums[ALL_CLOSED] += basis * indirect.y;
        let rest = unpack2x16float(light.z);
        sums[ALL_SKY] += basis * rest.x;
        sums[FIRST_SKY] += basis * unpack2x16float(light.w).y;
        rows[light.w & 7u] += rest.y;
    }
    if (gi.beam_count > 0u) {
        sums[FIRST_OPEN] += beams_seen[index];
        sums[FIRST_CLOSED] += beams_seen[index];
    }
    sums[ALL_OPEN] += sums[FIRST_OPEN];
    sums[ALL_CLOSED] += sums[FIRST_CLOSED];
    sums[ALL_SKY] += sums[FIRST_SKY];
    let weight = 4.0 * PI / f32(gi.rays);
    for (var state = 0u; state < PROBE_STATES; state++) {
        probe_out[state * gi.probe_count + index] = sums[state] * weight;
    }
    let at = PROBE_STATES * gi.probe_count + index;
    var best = 0u;
    for (var slot = 1u; slot < ROW_SLOTS; slot++) {
        if (rows[slot] > rows[best]) {
            best = slot;
        }
    }
    let radiance = (sums[ALL_OPEN].x + sums[ALL_SKY].x * gi.sky_radiance) / SH_Y0;
    var share = 0.0;
    if (radiance > 0.0) {
        share = clamp(rows[best] / radiance, 0.0, 1.0);
    }
    probe_out[at] = vec4f(slot_row(best), share, 0.0, 0.0);
}
