// Real-time probes, step 2 for the window of a streamed world (after voxel_objects.wgsl and voxel_light.wgsl): only what
// differs from the bake. "Open" is light that comes, "closed" light that goes: a changed lamp comes as it is now and goes
// as it was baked, a constant one goes where a moving thing takes it away. The surfels of the things themselves were not
// there before, so all of their light comes.
//
// A surfel's light, halves: x = direct open / closed, y = bounced open / closed, z = open / closed of the brightest light
// with a bounce row, w = row slot of that light | the baked light (Baked).

// job.mode: the round; BAKED_ROUND + round = the light the world's surfels gave off in that round of the bake (1 = any
// later one); from bit 3 on 1 + number of the object whose they are.
const BAKED_ROUND = 4u;

struct Rows {
    best: f32,
    light: vec2f, // open, closed
    slot: u32,
};

fn add_row(rows: ptr<function, Rows>, light: GiLight, both: vec2f) {
    if (light.row_slot == NO_ROW) {
        return;
    }
    // A lamp as it is now comes before the same as it was baked: both belong to its row.
    let strength = max(both.x, both.y);
    let is_same = light.row_slot == (*rows).slot;
    if (is_same || strength > (*rows).best) {
        (*rows).light = select(vec2f(0.0), (*rows).light, is_same) + both;
        (*rows).slot = light.row_slot;
    }
    (*rows).best = max((*rows).best, strength);
}

fn baked_bounce(p: vec3f, n: vec3f) -> f32 {
    return bounced(corners_at(p, n), n, vec3u(BAKED_BEFORE)).x;
}

fn as_baked(s: Surfel, before: Baked, is_first: bool) -> Baked {
    if ((s.place & EMISSIVE) != 0u) {
        let emission = unpack2x16float(s.light);
        return Baked(emission.x + emission.y * gi.baked_sky, 1.0, 0.0, 0u);
    }
    let p = surfel_position(s);
    let n = surfel_normal(s);
    let reflect = surfel_reflect(s) / PI;
    if (!is_first) {
        let direct = before.radiance * before.direct_share;
        let whole = max(direct + baked_bounce(p, n) * reflect, 1e-9);
        return Baked(whole, direct / whole, before.row_share * before.radiance / whole, before.row_slot);
    }
    let start = p + n * SHADOW_OFFSET;
    var total = 0.0;
    var rows = Rows(0.0, vec2f(0.0), 0u);
    for (var i = 0u; i < gi.light_count; i++) {
        let light = gi.lights[i];
        if ((light.state & LIGHT_BAKED) == 0u) {
            continue;
        }
        let a = arrival(light, p, n);
        if (a.irradiance <= 0.0 || is_walled(start, a)) {
            continue;
        }
        total += a.irradiance;
        add_row(&rows, light, vec2f(a.irradiance));
    }
    return Baked(total * reflect, 1.0, rows.light.x / max(total, 1e-9), rows.slot);
}

@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    if (id.x >= job.count) {
        return;
    }
    let index = job.first + id.x;
    let s = surfels[index];
    let round = job.mode & 3u;
    let object = job.mode >> 3u;
    if ((job.mode & BAKED_ROUND) != 0u) {
        surfel_light[index].w = pack_baked(as_baked(s, unpack_baked(surfel_light[index].w), round == 0u));
        return;
    }
    let is_emissive = (s.place & EMISSIVE) != 0u;
    var p = vec3f(0.0);
    var n = surfel_normal(s);
    if (object != 0u) {
        if (is_emissive) {
            let emission = unpack2x16float(s.light);
            surfel_light[index] = vec4u(pack2x16float(vec2f(emission.x + emission.y * gi.baked_sky, 0.0)), 0u, 0u, 0u);
            return;
        }
        let o = gi.objects[object - 1u];
        p = o.position + rotate(o.rotation, o.origin + surfel_in_top(s) * o.voxel_size);
        n = rotate(o.rotation, n);
    } else {
        if (is_emissive) {
            return; // the same as baked
        }
        p = surfel_position(s);
    }
    let reflect = surfel_reflect(s) / PI;
    if (round > 0u) {
        // What came straight from the lights is there from the first round.
        var indirect = bounced_in_round(round, p, n).xy;
        if (object != 0u) {
            indirect.x += baked_bounce(p, n);
        }
        surfel_light[index].y = pack2x16float(min(indirect * reflect, vec2f(65000.0)));
        return;
    }
    let start = p + n * SHADOW_OFFSET;
    var direct = vec2f(0.0);
    var rows = Rows(0.0, vec2f(0.0), 0u);
    for (var i = 0u; i < gi.light_count; i++) {
        let light = gi.lights[i];
        let is_constant = light.state == (LIGHT_BAKED | LIGHT_NOW);
        if (object != 0u && (light.state & LIGHT_NOW) == 0u) {
            continue;
        }
        let a = arrival(light, p, n);
        if (a.irradiance <= 0.0) {
            continue;
        }
        var shadow = 0.0;
        if ((light.state & LIGHT_NOW) != 0u) {
            shadow = object_shadow(start, a.direction, a.distance - SHADOW_OFFSET);
        }
        if (is_constant && object == 0u && shadow <= 0.0) {
            continue;
        }
        if (is_walled(start, a)) {
            continue;
        }
        var both = vec2f(light.share_open * (1.0 - shadow), light.share_closed);
        if (is_constant) {
            both = select(vec2f(0.0, shadow), vec2f(1.0 - shadow, 0.0), object != 0u);
        }
        both *= a.irradiance;
        direct += both;
        add_row(&rows, light, both);
    }
    let baked = surfel_light[index].w & 0xFFFFFFF8u;
    surfel_light[index] = vec4u(pack2x16float(min(direct * reflect, vec2f(65000.0))), 0u, pack2x16float(min(rows.light * reflect, vec2f(65000.0))), rows.slot | baked);
}
