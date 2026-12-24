// Real-time probes, step 2 for a whole scene (after voxel_light.wgsl). A surfel's light, halves: x = direct open / closed,
// y = bounced open / closed, z = bounced sky (for a sky of 1) | direct light of the brightest light with a bounce row,
// w = row slot of that light | direct light of lights that follow the sky (for a sky of 1) in the high half.

// Cookies.LouverValue at a louver openness.
fn louver(p: vec3f, openness: f32) -> f32 {
    let period = gi.cookie_period;
    let open = openness * period;
    if (open <= 0.0) {
        return 0.0;
    }
    if (open >= period) {
        return 1.0;
    }
    let y = dot(gi.cookie_y, vec4f(p, 1.0));
    let phase = y - floor(y / period) * period;
    var distance = min(phase, open - phase);
    if (phase >= open) {
        distance = -min(phase - open, period - phase);
    }
    return clamp(0.5 + distance / 2.0, 0.0, 1.0);
}

@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    if (id.x >= job.count) {
        return;
    }
    let index = job.first + id.x;
    let s = surfels[index];
    if ((s.place & EMISSIVE) != 0u) {
        return; // its light is in the surfel
    }
    let p = surfel_position(s);
    let n = surfel_normal(s);
    let start = p + n * SHADOW_OFFSET;
    var direct = vec2f(0.0);
    var direct_sky = 0.0;
    var best = 0.0;
    var best_row = 0.0;
    var best_light = 0u;
    for (var i = 0u; i < gi.light_count; i++) {
        let light = gi.lights[i];
        let a = arrival(light, p, n);
        if (a.irradiance <= 0.0 || is_walled(start, a)) {
            continue;
        }
        var both = vec2f(a.irradiance);
        if (i32(i) == gi.main_light && gi.has_two_states != 0u) {
            both *= vec2f(louver(p, 1.0), louver(p, 0.0));
        }
        if ((light.state & LIGHT_SKY) != 0u) {
            direct_sky += a.irradiance / gi.sky_radiance;
        } else {
            direct += both;
        }
        let strength = max(both.x, both.y);
        if (light.row_slot != NO_ROW && strength > best) {
            best = strength;
            best_row = both.x;
            best_light = light.row_slot;
        }
    }
    let reflect = surfel_reflect(s) / PI;
    let indirect = bounced_in_round(job.mode, p, n) * reflect;
    surfel_light[index] = vec4u(pack2x16float(min(direct * reflect, vec2f(65000.0))), pack2x16float(min(indirect.xy, vec2f(65000.0))), pack2x16float(min(vec2f(indirect.z, best_row * reflect), vec2f(65000.0))), best_light | pack2x16float(vec2f(0.0, min(direct_sky * reflect, 65000.0))));
}
