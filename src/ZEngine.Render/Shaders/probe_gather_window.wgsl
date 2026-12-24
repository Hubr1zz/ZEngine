// Real-time probes, step 3 for the window of a streamed world (after voxel_objects.wgsl): as probe_gather.wgsl, but only
// what differs from the bake, light that comes ("open") and light that goes ("closed"), see voxel_light_window.wgsl. A ray
// that meets a moving thing before what it hit when traced brings the light of the thing and loses the baked light behind it.
// The beams of lamps are not in the bake, so all of their light comes.

@group(0) @binding(5) var<storage, read> surfel_light: array<vec4u>;
@group(0) @binding(7) var<storage, read> probe_list: array<u32>;
@group(0) @binding(9) var<storage, read_write> probe_out: array<vec4f>;
@group(0) @binding(11) var<storage, read> hits: array<u32>;
@group(0) @binding(17) var<storage, read> met: array<u32>;
@group(0) @binding(19) var<storage, read> beams_seen: array<vec4f>; // probe_beams.wgsl

// ProbeBaker.BackFaceLimit: with more of its rays on back faces a probe is inside a thing.
const BACK_LIMIT = 0.05;

fn slot_row(slot: u32) -> f32 {
    return f32(gi.slot_rows[slot >> 2u][slot & 3u]);
}

// Round of the bake: all that its probes saw, into BAKED_BEFORE.
fn gather_baked(entry: u32, index: u32, rotation: vec4f, seen: vec4f) {
    var sum = vec4f(0.0);
    for (var r = 0u; r < gi.rays; r++) {
        let hit = hits[entry * gi.rays + r];
        if (hit == HIT_BACK) {
            continue;
        }
        let basis = vec4f(SH_Y0, SH_Y1 * rotate(rotation, fibonacci(r)));
        if (hit == HIT_NOTHING) {
            sum += basis * max(dot(seen, basis), 0.0);
        } else {
            sum += basis * unpack_baked(surfel_light[hit].w).radiance;
        }
    }
    probe_out[BAKED_BEFORE * gi.probe_count + index] = sum * (4.0 * PI / f32(gi.rays));
    probe_out[ALL_SKY * gi.probe_count + index] = vec4f(0.0);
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
    let origin = gi.probe_origin + vec3f(probe_cell(index)) * gi.probe_spacing;
    var baked = vec4f(0.0);
    if (gi.object_count > 0u) {
        baked = baked_sh(index);
    }
    if (job.mode != 0u) {
        gather_baked(entry, index, rotation, baked);
        return;
    }

    var sums: array<vec4f, PROBE_STATES>;
    var rows: array<vec2f, ROW_SLOTS>; // open, closed
    var covered = 0.0;
    for (var r = 0u; r < gi.rays; r++) {
        let hit = hits[entry * gi.rays + r];
        if (hit == HIT_BACK) {
            continue;
        }
        let basis = vec4f(SH_Y0, SH_Y1 * rotate(rotation, fibonacci(r)));
        var keep = 1.0;
        var thing = MET_NOTHING;
        if (gi.object_count > 0u) {
            thing = met[entry * gi.rays + r];
        }
        if (thing != MET_NOTHING) {
            let strength = gi.objects[(thing >> MET_OBJECT) & 7u].strength;
            keep = 1.0 - strength;
            if (hit == HIT_NOTHING) {
                // Out of the window: what the baked probe sees there.
                sums[FIRST_CLOSED] += basis * (strength * max(dot(baked, basis), 0.0));
            } else {
                let behind = unpack_baked(surfel_light[hit].w);
                sums[FIRST_CLOSED] += basis * (strength * behind.radiance * behind.direct_share);
                sums[ALL_CLOSED] += basis * (strength * behind.radiance * (1.0 - behind.direct_share));
                rows[behind.row_slot].y += strength * behind.radiance * behind.row_share;
            }
            if ((thing & MET_FRONT) != 0u) {
                let light = surfel_light[thing & MET_SURFEL];
                let indirect = unpack2x16float(light.y) * strength;
                sums[FIRST_OPEN] += basis * (unpack2x16float(light.x).x * strength);
                sums[ALL_OPEN] += basis * indirect.x;
                sums[ALL_CLOSED] += basis * indirect.y;
                rows[light.w & 7u].x += unpack2x16float(light.z).x * strength;
            } else {
                covered += strength;
            }
        }
        // What glows is as it was baked.
        if (hit == HIT_NOTHING || keep <= 0.0 || (surfels[hit].place & EMISSIVE) != 0u) {
            continue;
        }
        let light = surfel_light[hit];
        let direct = unpack2x16float(light.x) * keep;
        let indirect = unpack2x16float(light.y) * keep;
        sums[FIRST_OPEN] += basis * direct.x;
        sums[FIRST_CLOSED] += basis * direct.y;
        sums[ALL_OPEN] += basis * indirect.x;
        sums[ALL_CLOSED] += basis * indirect.y;
        rows[light.w & 7u] += unpack2x16float(light.z) * keep;
    }
    if (gi.beam_count > 0u) {
        sums[FIRST_OPEN] += beams_seen[index];
    }
    sums[ALL_OPEN] += sums[FIRST_OPEN];
    sums[ALL_CLOSED] += sums[FIRST_CLOSED];
    let weight = 4.0 * PI / f32(gi.rays);
    for (var state = 0u; state < BAKED_BEFORE; state++) {
        probe_out[state * gi.probe_count + index] = sums[state] * weight;
    }
    // Counts as missing like a probe the bake finds in a wall (probe_smooth.wgsl).
    if (covered > BACK_LIMIT * f32(gi.rays)) {
        probe_out[ALL_SKY * gi.probe_count + index] = vec4f(1.0, 0.0, 0.0, 0.0);
    }
    // The row with the most of the light that comes and its share, and the same of the light that goes.
    var now = 0u;
    var before = 0u;
    for (var slot = 1u; slot < ROW_SLOTS; slot++) {
        now = select(now, slot, rows[slot].x > rows[now].x);
        before = select(before, slot, rows[slot].y > rows[before].y);
    }
    let whole = vec2f(sums[ALL_OPEN].x, sums[ALL_CLOSED].x) / SH_Y0;
    let shares = clamp(vec2f(rows[now].x, rows[before].y) / max(whole, vec2f(1e-9)), vec2f(0.0), vec2f(1.0));
    probe_out[PROBE_STATES * gi.probe_count + index] = vec4f(slot_row(now), shares.x, slot_row(before), shares.y);
}
