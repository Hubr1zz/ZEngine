// D21/D22 palette shading. Per pixel: emissive exit, else light amount L = luminance(direct x shadow x cookie) x
// mix(1, AO, ao.direct) + (probe indirect E_probe + luminance(light.ambient) floor) x AO x capsule visibility, with
// AO = probe AO factor x small-radius AO (ao.small, GTAO) x texture AO (D22 "间接阴影"; Ao/AoMath.cs mirrors it)
// -> 受光位置 x = 1 - exp(-L x light_scale), moved by texture luminance, ramp, x decal darkening, palette lookup (OKLab, open/closed layers blended by the louver), pull toward
// avg_color x row shading (a, D35), texture detail (t), secondary row (material, else the probe's bounce row), D22 edge color for penumbra +
// terminator, back to linear sRGB with a saturation clip, then optional light dye (tint). Materials with shading = lit (D35) leave
// before the palette lookup: albedo x colored light, plus the D33 highlight of materials with specular > 0 (specular.wgsl).
// Materials with transmission > 0 also get the light from behind (transmission.wgsl), in both shading models. Main light shadows use PCSS, times the screen-space contact shadow
// (shadow.contact.*, the G channel of ao_small; contact_shadow.wgsl) while it is on.
// D23 wet surfaces (wetness.wgsl): material wetness darkens 受光位置 and adds a main light sheen after the palette; rain
// wetness, puddles and droplets (rain.wgsl) only change the inputs of those two hooks.
// The output is the display color (linear); the present pass only sRGB-encodes it unless present.tonemap = 1.
// scene_common.wgsl (structs, group 0, OKLab, palette, projection), the G-buffer bindings (group 1, generated from
// GBufferLayout), the ao_small texture (group 1) / Ao uniforms and capsules (group 2), ao_common.wgsl and the two
// fragments shared with forward objects, shade_light.wgsl (受光: what one light gives a point) and shade_palette.wgsl
// (调色板查表: 受光位置, palette / lit surface color), are prepended at load time (LightingPass.Source).

// Stable color per palette row (debug.view = row).
fn row_color(row: u32) -> vec3f {
    var h = row * 747796405u + 2891336453u;
    h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u;
    h = (h >> 22u) ^ h;
    return vec3f(f32(h & 255u), f32((h >> 8u) & 255u), f32((h >> 16u) & 255u)) / 255.0 * 0.8 + 0.2;
}

fn cascade_color(c: u32) -> vec3f {
    switch (c) {
        case 0u: { return vec3f(1.0, 0.25, 0.2); }
        case 1u: { return vec3f(0.25, 1.0, 0.3); }
        case 2u: { return vec3f(0.3, 0.45, 1.0); }
        case 3u: { return vec3f(1.0, 0.9, 0.25); }
        default: { return vec3f(0.5); }
    }
}

// Color of the pen strokes (OKLab): the ink of the pixel's rows, mixed as their colors are (blend_secondary_row, blend_decal_row).
fn hatch_ink(row: u32, row2: u32, w2: f32, decal: vec3f) -> vec3f {
    var ink = palette_row(row).ink;
    if (w2 > 0.0) {
        ink = mix(ink, palette_row(row2).ink, w2);
    }
    for (var i = 0u; i < 3u; i = i + 1u) {
        if (frame.decal_rows[i] != NO_ROW && decal[i] > 0.0) {
            ink = mix(ink, palette_row(frame.decal_rows[i]).ink, decal[i]);
        }
    }
    return ink;
}

const HATCH_NOOK: array<vec3f, 8> = array<vec3f, 8>(
    vec3f(0.0, 0.35, 0.25), vec3f(0.35, 0.7, 0.3), vec3f(-0.35, 0.7, 0.3), vec3f(0.0, 1.0, 0.45),
    vec3f(0.8, 0.25, 0.3), vec3f(-0.8, 0.25, 0.3), vec3f(0.3, -0.5, 0.3), vec3f(-0.3, -0.5, 0.3));

// How much of the space in front of a surface, mostly above it on walls, is taken within hatch.reach: under ledges, in corners,
// next to rubble. Looked up in the depth buffer at the same places for every pixel, so that it has no noise.
fn hatch_nook(p: vec3f, n: vec3f) -> f32 {
    let t = normalize(cross(select(vec3f(0.0, 1.0, 0.0), vec3f(0.0, 0.0, 1.0), abs(n.y) > 0.9), n));
    let b = cross(n, t);
    var taken = 0.0;
    for (var i = 0; i < 8; i = i + 1) {
        let o = HATCH_NOOK[i];
        let q = p + hatch.reach * (t * o.x + b * o.y + n * o.z);
        let clip = frame.view_proj * vec4f(q, 1.0);
        if (clip.w <= 1e-4) {
            continue;
        }
        let pixel = vec2f(clip.x / clip.w * 0.5 + 0.5, 0.5 - clip.y / clip.w * 0.5) * frame.viewport;
        if (any(pixel < vec2f(0.0)) || any(pixel >= frame.viewport)) {
            continue;
        }
        let front = world_position(pixel, textureLoad(depth, vec2i(pixel), 0));
        let behind = (length(q - frame.camera_pos) - length(front - frame.camera_pos)) / hatch.reach;
        taken = taken + smoothstep(0.02, 0.12, behind) * (1.0 - smoothstep(1.0, 3.0, behind));
    }
    return saturate(taken / 5.0);
}

// 0 = the surface looks to the main light and the sky, 1 = away from both.
fn hatch_away(n: vec3f) -> f32 {
    var light = vec3f(0.0, 1.0, 0.0);
    if (shadow.main_light < frame.light_count) {
        light = normalize(vec3f(0.0, 0.5, 0.0) - lights[shadow.main_light].direction);
    }
    return smoothstep(0.0, 1.0, 0.5 - 0.5 * dot(n, light));
}

// hatch_density of a place, share = what its color leaves of it. The nook costs eight lookups and is left out where it cannot
// change whether the line of this pixel is drawn (hatch_stroke).
fn hatch_place_density(mark: HatchMark, light_pos: f32, penumbra: f32, p: vec3f, n: vec3f, closed: f32, stain: f32, share: f32) -> f32 {
    let away = hatch_away(n);
    let least = hatch_density(light_pos, penumbra, away, closed, stain) * share;
    let most = hatch_density(light_pos, penumbra, away, 1.0, stain) * share;
    let decides = !mark.long || hatch.light_cut >= 1.0;   // not mixed with another place
    if (decides && (least * 1.1 - mark.needs >= 0.1 || most * 1.1 <= mark.needs)) {
        return least;
    }
    return hatch_density(light_pos, penumbra, away, max(hatch_nook(p, n), closed), stain) * share;
}

// Shadow factor for a decision, not for a surface: 4 samples over a wide filter instead of light_shadow's 16 to 32.
fn hatch_shadow(light: Light, p: vec3f, n: vec3f, view_depth: f32) -> f32 {
    if (light.shadowed == 0u) {
        return 1.0;
    }
    var q: vec3f;
    var layer: u32;
    var radius: f32;
    if (light.kind == 0u) {
        layer = cascade_at(p, view_depth);
        if (layer >= shadow.cascade_count) {
            return 1.0;
        }
        q = project(shadow.cascade_view_proj[layer], p + n * (shadow.offset_per_texel * shadow.cascade_texel[layer]));
        radius = 2.0 * shadow.pcf_radius / shadow.cascade_size;
    } else {
        layer = light.shadow_layer;
        if (light.kind == 1u) {
            layer = layer + cube_face(p - light.position);
        }
        q = project(local_view_proj[layer], p + n * (shadow.offset_per_texel * light.shadow_texel_per_meter * length(p - light.position)));
        radius = 2.0 * shadow.pcf_radius / shadow.local_size;
    }
    if (q.z < 0.0) {
        return 1.0;
    }
    var sum = 0.0;
    for (var i = 0u; i < 4u; i = i + 1u) {
        let at = q.xy + (vec2f(f32(i & 1u), f32(i >> 1u)) - 0.5) * radius;
        if (light.kind == 0u) {
            sum = sum + textureSampleCompareLevel(shadow_cascades, shadow_sampler, at, layer, q.z);
        } else {
            sum = sum + textureSampleCompareLevel(shadow_local, shadow_sampler, at, layer, q.z);
        }
    }
    return 0.25 * sum;
}

// hatch_density in the middle of a pixel's group of pen strokes, so that all its pixels agree. The middle is taken from
// the depth buffer, or, where something else is in front of it, on the plane of this pixel (p, n).
fn hatch_middle_density(mark: HatchMark, frag: vec2f, z: f32, p: vec3f, n: vec3f, mat: Material, row: u32, indirect: f32, probe_factor: f32, stain: f32, thin: f32) -> f32 {
    let size = vec2i(frame.viewport);
    let coord = clamp(mark.middle, vec2i(0), size - 1);
    let at = vec2f(coord) + 0.5;
    let pixel = length(world_position(frag + vec2f(1.0, 0.0), z) - p);
    let bound = pixel * (2.0 + 0.6 * length(at - frag));
    var middle = p;
    var normal = n;
    var open = 1.0;
    let middle_z = textureLoad(depth, coord, 0);
    let seen = world_position(at, middle_z);
    if (middle_z < 1.0 && abs(dot(seen - p, n)) < bound) {
        middle = seen;
        let normal_ao = textureLoad(gbuffer_normal, coord, 0);
        normal = normalize(normal_ao.xyz);
        open = normal_ao.w;
        if (ao.strength > 0.0) {
            open = open * small_ao_factor(textureLoad(ao_small, coord, 0).r, ao.strength, mat.ao_small);
        }
    } else {
        let ray = seen - frame.camera_pos;
        let slope = dot(ray, n);
        if (abs(slope) > 1e-6) {
            let hit = frame.camera_pos + ray * (dot(p - frame.camera_pos, n) / slope);
            if (length(hit - p) < 12.0 * bound) {
                middle = hit;
            }
        }
    }
    let view_depth = dot(middle - frame.camera_pos, shadow.camera_forward);
    let walk = lights_at(at, middle);
    var direct = 0.0;
    var weight_sum = 0.0;
    var edge = 0.0;
    for (var k = 0u; k < walk.count; k = k + 1u) {
        let i = walked_light(walk, k);
        let light = lights[i];
        let reach = light_reach(light, middle);
        let ndl = dot(normal, reach.l);
        let w = luminance(light.color) * (light.intensity * frame.exposure * reach.atten * cookie(i, light, middle));
        if (w <= 0.0) {
            continue;
        }
        var shadow_p = middle;
        var shadow_n = normal;
        if (thin > 0.0 && ndl < 0.0) {
            shadow_p = transmission_point(light, middle, reach.l, mat.transmission_depth);
            shadow_n = vec3f(0.0);
        }
        let s = hatch_shadow(light, shadow_p, shadow_n, view_depth);
        direct = direct + w * (max(ndl, 0.0) + transmitted(ndl, thin)) * s;
        weight_sum = weight_sum + w;
        edge = edge + w * (4.0 * s * (1.0 - s) + 1.0 - smoothstep(0.0, shadow.terminator_width, abs(ndl)));
    }
    let amount = ao_light_amount(direct, indirect, probe_factor * open, ao.direct, 1.0);
    let presence = 1.0 - exp(-weight_sum * frame.light_scale);
    let light_pos = ramp(row, light_position(amount));
    let share = 1.0 - hatch.pale_lines * hatch_pale(sample_palette(row, light_pos).x);
    return hatch_place_density(mark, light_pos, saturate(edge / max(weight_sum, 1e-6)) * frame.edge_strength * presence, middle, normal, 1.0 - open, stain, share);
}

@fragment
fn fs_main(@builtin(position) frag: vec4f) -> @location(0) vec4f {
    let coord = vec2i(frag.xy);
    let z = textureLoad(depth, coord, 0);
    if (shadow.debug_view == 22u) {
        let far = frame.inv_view_proj * vec4f(frag.x / frame.viewport.x * 2.0 - 1.0, 1.0 - frag.y / frame.viewport.y * 2.0, min(z, 0.99999), 1.0);
        let ray = far.xyz / far.w - frame.camera_pos;
        let facing = abs(dot(normalize(textureLoad(gbuffer_normal, coord, 0).xyz + vec3f(1e-5)), normalize(ray)));
        return debug_out(probe_levels_view(normalize(ray), length(ray), select(0.05 + 0.1 * facing, 0.02, z >= 1.0)));
    }
    if (z >= 1.0) {
        return vec4f(frame.clear_color, 1.0);
    }
    let m = textureLoad(gbuffer_material, coord, 0);
    let albedo_t = textureLoad(gbuffer_albedo, coord, 0);
    let normal_ao = textureLoad(gbuffer_normal, coord, 0);

    // Emissive surfaces: albedo, unlit; the sky as the weather has it (D24).
    if ((m.a & EMISSIVE_BIT) != 0u) {
        if (frame.atmosphere_count != 0u && (materials[m.a & MATERIAL_INDEX_MASK].flags & SKY_FLAG) != 0u) {
            use_palette_at(world_position(frag.xy, z));
            return vec4f(atmosphere_sky(albedo_t.rgb), 1.0);
        }
        return vec4f(albedo_t.rgb, 1.0);
    }

    let mat = materials[m.a & MATERIAL_INDEX_MASK];
    let foliage = (mat.flags & FOLIAGE_FLAG) != 0u;
    let ndc = vec2f(frag.x / frame.viewport.x * 2.0 - 1.0, 1.0 - frag.y / frame.viewport.y * 2.0);
    let world_h = frame.inv_view_proj * vec4f(ndc, z, 1.0);
    let p = world_h.xyz / world_h.w;
    let n = normalize(normal_ao.xyz);
    let texture_ao = normal_ao.w;
    let row = m.r & 0xFFu;      // the high bytes of rgb hold the pen strokes (hatch.wgsl)
    // A little off the surface: a wall face lying exactly in the face between two regions belongs to the room it looks into.
    use_palette_at(p + n * 0.01);
    let view_depth = dot(p - frame.camera_pos, shadow.camera_forward);
    pixel_noise = frame_ign(frag.xy);
    let angle = pixel_noise * 2.0 * PI;
    let rotation = vec2f(cos(angle), sin(angle));

    var direct_shadowed = vec3f(0.0);
    var penumbra = 0.0;
    var terminator = 0.0;
    var weight_sum = 0.0;
    var main_s = 1.0;
    var main_cookie = 1.0;
    var tint_rgb = vec3f(0.0);
    let view_dir = normalize(p - frame.camera_pos);
    let shiny = mat.specular > 0.0 && (mat.flags & LIT_FLAG) != 0u;
    let shine_power = specular_power(mat.roughness);
    var shine = vec3f(0.0);
    let brushed = mat.brush_light > 0.0;
    var brush_toward = vec3f(0.0);
    var brush_amount = 0.0;
    var thin = 0.0;
    if (mat.transmission > 0.0) {
        thin = thinness(mat, albedo_t.a);
    }
    // The side of the surface the camera sees. Cards and grass have bent normals and write it beside their palette rows.
    var side = n;
    if (foliage && thin > 0.0) {
        side = brush_axis_unpack(m.rg);
    }
    var through = vec3f(0.0);   // light that comes through the surface
    // Before the lights: every point and spot light leaves a highlight on what is wet (wetness.wgsl). Palette surfaces
    // only, like the main light's sheen.
    let rain_s = rain_surface(p, n, mat.wetness, mat.rain_dry);
    var lamp_sheen = vec3f(0.0);
    let sheen_wet = select(rain_s.wet, 0.0, (mat.flags & LIT_FLAG) != 0u || frame.decal_params.w <= 0.0);
    // Only the lights of the pixel's cluster cell (cluster.wgsl; ascending light index, so the sums keep their order).
    // A light left out is one whose range does not reach this cell: its range window is 0 here anyway.
    let cell = cluster_cell(frag.xy, p);
    let walk = cell_lights(cell);
    for (var k = 0u; k < walk.count; k = k + 1u) {
        let i = walked_light(walk, k);
        let light = lights[i];
        let reach = light_reach(light, p);
        let l = reach.l;
        let atten = reach.atten;
        var ndl = dot(n, l);
        if (mat.wrap > 0.0) {
            // Wrap lighting (leaves of cards catch light from behind their bent normal).
            ndl = (ndl + mat.wrap) / (1.0 + mat.wrap);
        }
        let from_behind = thin > 0.0 && dot(side, l) < 0.0;
        // One call for both cases: the compiler puts the whole shadow filter in at every call.
        var shadow_p = p;
        var shadow_n = n;
        if (from_behind) {
            shadow_p = transmission_point(light, p, l, mat.transmission_depth);
            shadow_n = vec3f(0.0);
        }
        var s = light_shadow(light, shadow_p, shadow_n, view_depth, rotation);
        // Screen-space contact shadow of the main light (ao_small G), multiplied into its shadow factor, not the AO. Not for
        // light from behind: the march starts on the side the camera sees and would meet the sheet itself.
        if (!from_behind && light.shadowed != 0u && light.kind == 0u && i == shadow.main_light && ao.contact_steps > 0u) {
            s = s * textureLoad(ao_small, coord, 0).g;
        }
        let ck = cookie(i, light, p);
        // Incident light before N·L and shadow; its luminance is the light's weight w_i.
        let incident = light.color * (light.intensity * frame.exposure * atten * ck);
        direct_shadowed = direct_shadowed + incident * max(ndl, 0.0) * s;
        // Not of a glow (size > 0): it stands for lit fog, a highlight would show a lamp in the air.
        if (shiny && light.size == 0.0) {
            shine = shine + specular_exposed(incident * s) * specular_lobe(n, l, view_dir, shine_power);
        }
        // Wet sheen of the lamps; the main light's is added after the loop. Not of a glow either, nor from behind.
        if (sheen_wet > 0.0 && light.kind != 0u && i != shadow.main_light && light.size == 0.0 && !from_behind) {
            lamp_sheen = lamp_sheen + wet_lamp_sheen(p, rain_s.sheen_n, l, incident, s, sheen_wet);
        }
        if (brushed && light.size == 0.0) {
            let arriving = luminance(incident) * s * saturate(ndl * 4.0);
            brush_toward = brush_toward + l * arriving;
            brush_amount = brush_amount + arriving;
        }
        if (from_behind) {
            let share = transmitted(dot(side, l), thin);
            through = through + incident * (share * s);
            tint_rgb = tint_rgb + light.color * (light.intensity * frame.exposure * share * atten * s * ck * light.tint);
        }
        if (foliage) {
            // Glow of cards and grass when looking toward the light (foliage.translucency), whatever way they face.
            direct_shadowed = direct_shadowed + incident * (s * frame.decal_params.y * pow(saturate(dot(view_dir, -l)), 4.0));
        }
        // D22 dye: color x direct_i x tint, added after the palette (direct_i = intensity x exposure x N·L x atten x s x cookie).
        tint_rgb = tint_rgb + light.color * (light.intensity * frame.exposure * max(ndl, 0.0) * atten * s * ck * light.tint);
        let w = luminance(incident);
        weight_sum = weight_sum + w;
        penumbra = penumbra + w * 4.0 * s * (1.0 - s);
        terminator = terminator + w * (1.0 - smoothstep(0.0, shadow.terminator_width, abs(ndl)));
        if (i == shadow.main_light) {
            main_s = select(s, 0.0, from_behind);   // for the wet sheen, which light from behind does not give
            main_cookie = ck;
        }
    }
    // w_i = share of each light's brightness.
    let inv_weight = 1.0 / max(weight_sum, 1e-6);
    penumbra = penumbra * inv_weight;
    terminator = terminator * inv_weight;

    if (shadow.debug_view == 26u) {
        return debug_out(albedo_t.rgb * (0.35 + 0.65 * abs(dot(normalize(textureLoad(gbuffer_normal, coord, 0).xyz + vec3f(1e-5)), shadow.camera_forward))));
    }
    if (shadow.debug_view == 1u) {
        return debug_out(vec3f(main_s));
    }
    if (shadow.debug_view == 19u) {
        return debug_out(cluster_heat(cell.lights));
    }
    if (shadow.debug_view == 20u) {
        return debug_out(cluster_heat(cell.decals));
    }
    if (shadow.debug_view == 2u) {
        return debug_out(cascade_color(cascade_index(view_depth)) * (0.35 + 0.65 * main_s));
    }
    if (shadow.debug_view == 3u) {
        return debug_out(vec3f(main_cookie));
    }
    if (shadow.debug_view == 21u) {
        var contact = 1.0;
        if (ao.contact_steps > 0u) {
            contact = textureLoad(ao_small, coord, 0).g;
        }
        return debug_out(vec3f(contact));
    }

    // D22 AO: only the indirect light (probe + ambient floor) unless ao.direct > 0. AO = probe x small x texture AO; the
    // creature capsules occlude the indirect light only (sky direction).
    let probe = sample_probes(p, n, true);
    let probe_factor = mix(1.0, probe.ao, probes.ao_strength);
    var small = 1.0;
    if (ao.strength > 0.0) {
        small = small_ao_factor(textureLoad(ao_small, coord, 0).r, ao.strength, mat.ao_small);
    }
    let ao_value = probe_factor * small * texture_ao;
    var capsule_visibility = 1.0;
    for (var g = 0u; g < ao.group_count; g = g + 1u) {
        let group = capsule_groups[g];
        let to_group = p - group.center;
        if (dot(to_group, to_group) >= group.radius * group.radius) {
            continue;
        }
        for (var i = group.first; i < group.first + group.count; i = i + 1u) {
            capsule_visibility = capsule_visibility * (1.0 - clamp(ao.capsule_strength * capsule_occlusion(p, n, capsules[i]), 0.0, 1.0));
        }
    }
    if (shadow.debug_view == 12u) {
        return debug_out(vec3f(probe_factor));
    }
    if (shadow.debug_view == 13u) {
        return debug_out(vec3f(small));
    }
    if (shadow.debug_view == 14u) {
        return debug_out(vec3f(capsule_visibility));
    }
    if (shadow.debug_view == 15u) {
        return debug_out(vec3f(ao_value * capsule_visibility));
    }

    // D21 受光位置: light amount (direct x shadow x cookie, indirect x AO), soft-saturated.
    let indirect = probe.irradiance + luminance(frame.ambient);
    let light_amount = ao_light_amount(luminance(direct_shadowed + through), indirect, ao_value, ao.direct, capsule_visibility);
    if (shadow.debug_view == 9u) {
        return debug_out(vec3f(1.0 - exp(-probe.irradiance * frame.light_scale)));
    }
    if (shadow.debug_view == 10u) {
        return debug_out(vec3f(probe.ao));
    }
    if (shadow.debug_view == 11u) {
        return debug_out(vec3f(probe_validity(p, n)));
    }
    if (shadow.debug_view == 23u) {
        return debug_out(probe_blocked_view(p, n));
    }
    if (shadow.debug_view == 27u) {
        return debug_out(vec3f(light_position(luminance(through))));
    }
    let x_light = light_position(light_amount);
    let albedo = albedo_t.rgb;
    let luma_ratio = clamp(luminance(albedo) / max(luminance(mat.avg_color), 1e-4), 0.0, 2.0);
    let x = x_light * mix(1.0, luma_ratio, frame.texture_luma_weight);
    // gbuffer.decal: rgb = weights of the decal secondary rows, a = darkening (soot, wet stains) of 受光位置.
    let decal = textureLoad(gbuffer_decal, coord, 0);
    if (shadow.debug_view == 16u) {
        return debug_out(vec3f(rain_s.rain_wet, rain_s.puddle, rain_s.drop));
    }
    if (shadow.debug_view == 18u) {
        return debug_out(vec3f(rain_s.field));
    }
    // decal soot x wet darkening x rain shading: lowers 受光位置 (palette) or the lit color (D35 lit).
    let surface_dark = (1.0 - decal.a * frame.decal_params.x) * wet_darkening(rain_s.wet) * rain_s.light;
    let light_pos = ramp(row, x) * surface_dark;
    var t = albedo_t.a * mat.t;
    if (mat.transmission > 0.0) {
        t = mat.t;   // the alpha is the thinness here
    }

    if (shadow.debug_view == 4u) {
        return debug_out(vec3f(light_pos));
    }
    if (shadow.debug_view == 5u) {
        return debug_out(row_color(row));
    }
    if (shadow.debug_view == 24u) {
        let own = row_color(palette_mix.slot + 1000u);
        return debug_out(mix(own, row_color(palette_mix.other + 1000u), palette_mix.weight) * (0.35 + 0.65 * light_pos));
    }
    if (shadow.debug_view == 6u) {
        return debug_out(mix(vec3f(0.5), vec3f(1.0, 0.0, 0.0), clamp(t, 0.0, 1.0)));
    }

    var row2 = m.g & 0xFFu;
    var w2 = f32(m.b & 0xFFu) / 255.0;

    // D35 lit (material.<name>.shading = lit): albedo x colored light. The palette only colors the indirect light
    // (ambient.row at the pixel's 受光位置, mixed toward the probe's bounce row) and the weathering rows; AO darkens the
    // indirect light only (D22). No ramp steps, texture-luma shift, edge color or dye (light.tint: the light color is
    // already in). Weathering rows are looked up at the 受光位置 of the luminance of the light.
    if ((mat.flags & LIT_FLAG) != 0u) {
        if (shadow.debug_view == 25u) {
            return debug_out(vec3f(0.0));
        }
        var ambient_hue = ambient_light_hue(x_light);
        if (probe.weight > 0.0) {
            ambient_hue = mix(ambient_hue, palette_hue(probe.row, x_light), probe.weight);
        }
        if (thin > 0.0) {
            direct_shadowed = direct_shadowed + through * palette_hue(mat.transmission_row, x_light);
        }
        let light = direct_shadowed * mix(1.0, ao_value, ao.direct) + ambient_hue * (indirect * ao_value * capsule_visibility);
        let weather_pos = smoothstep(0.0, 1.0, 1.0 - exp(-luminance(light) * frame.light_scale)) * surface_dark;
        var lit = oklab_from_linear_srgb(lit_color(albedo, light) * surface_dark);
        lit = blend_secondary_row(lit, row2, weather_pos, w2);
        lit = blend_decal_row(lit, frame.decal_rows.x, weather_pos, decal.r);
        lit = blend_decal_row(lit, frame.decal_rows.y, weather_pos, decal.g);
        lit = blend_decal_row(lit, frame.decal_rows.z, weather_pos, decal.b);
        let bare = (1.0 - saturate(w2)) * (1.0 - saturate(decal.r)) * (1.0 - saturate(decal.g)) * (1.0 - saturate(decal.b));
        var bright = vec3f(0.0);
        if (brushed) {
            let around = luminance(ambient_hue) * indirect;
            let band = brush_band(n, brush_axis_unpack(m.rg), view_dir, brush_toward + brush_indirect(probe.lobe) * around, brush_amount + around);
            bright = brush_color(albedo_t.a, band, albedo, light, mat.brush_light) * (bare * surface_dark);
        }
        if (shiny) {
            // Bare metal only: moss, dust and decals on top of it do not shine, soot and wet stains dim it.
            shine = shine + specular_indirect(p, n, view_dir, probe, shine_power, ambient_hue * (ao_value * capsule_visibility));
            return vec4f(oklab_gamut_clip(lit) + bright + specular_color(mat, albedo, shine) * (bare * surface_dark), 1.0);
        }
        return vec4f(oklab_gamut_clip(lit) + bright, 1.0);
    }

    let avg_lab = oklab_from_linear_srgb(mat.avg_color);
    let pal = sample_palette(row, light_pos);
    // D35: k is only needed (one more palette lookup) when a pulls toward the texture average.
    var k = 1.0;
    if (mat.coeff_a > 0.0) {
        k = row_light_ratio(pal.x, sample_palette(row, 1.0).x);
    }
    var c = base_color(pal, avg_lab, k, mat.coeff_a);
    c = apply_texture_detail(c, oklab_from_linear_srgb(albedo), avg_lab, t, k, mat.coeff_a);
    if (thin > 0.0 && mat.transmission_row != NO_ROW) {
        let share = transmitted_share(luminance(through) * mix(1.0, ao_value, ao.direct), light_amount);
        let behind = sample_palette(mat.transmission_row, ramp(mat.transmission_row, x) * surface_dark);
        c = transmitted_color(c, behind, apply_texture_detail(vec3f(0.0), oklab_from_linear_srgb(albedo), avg_lab, t, k, mat.coeff_a), share);
    }
    // D22 ②: without a material secondary row, the probe's bounce row (light.<name>.bounce_row) tints the bounce light.
    if (w2 <= 0.0 && probe.weight > 0.0) {
        row2 = probe.row;
        w2 = probe.weight;
    }
    c = blend_secondary_row(c, row2, light_pos, w2);
    c = blend_decal_row(c, frame.decal_rows.x, light_pos, decal.r);
    c = blend_decal_row(c, frame.decal_rows.y, light_pos, decal.g);
    c = blend_decal_row(c, frame.decal_rows.z, light_pos, decal.b);
    // The shares are normalized, so a faint light alone (e.g. a far lamp inside a cookie gap of the sun) would get a full
    // edge from its noisy penumbra; scale the edge by how much light reaches the pixel at all (same curve as 受光位置).
    let presence = 1.0 - exp(-weight_sum * frame.light_scale);
    let edge = saturate(penumbra + terminator) * frame.edge_strength * presence;
    c = edge_color_mix(c, row, edge);
    // Pen strokes: they need the lights, the palette and the row weights of this pixel, no texture of their own (架构地图 4.1).
    var strokes = 0.0;
    if ((mat.flags & HATCH_FLAG) != 0u && !foliage) {   // cards and grass draw none and keep their side in the same bytes
        let mark = hatch_unpack(m.rgb, coord);
        if (mark.cover > 0.0) {
            // Streaks and grime on walls (weathering.wgsl); moss on roofs is no stain.
            let stain = f32(m.b & 0xFFu) / 255.0 * (1.0 - abs(n.y));
            let pale = hatch_pale(c.x);
            var density = 0.0;
            if (mark.long) {
                density = hatch_place_density(mark, light_pos, edge, p, n, 1.0 - small * texture_ao, stain, 1.0 - hatch.pale_lines * pale);
            }
            if (!mark.long || hatch.light_cut < 1.0) {
                density = mix(hatch_middle_density(mark, frag.xy, z, p, n, mat, row, indirect, probe_factor, stain, thin), density, select(0.0, hatch.light_cut, mark.long));
            }
            strokes = hatch_stroke(mark, density, length(p - frame.camera_pos)) * (1.0 - hatch.pale_ink * pale);
        }
    }
    if (shadow.debug_view == 25u) {
        return debug_out(vec3f(strokes));
    }
    if (strokes > 0.0) {
        c = mix(c, hatch_ink(row, row2, w2, decal.rgb), strokes);
    }
    let color = oklab_gamut_clip(c) + tint_rgb + wet_sheen(p, rain_s.sheen_n, rain_s.wet, main_s, main_cookie) + rain_drop_sheen(p, rain_s, main_s, main_cookie) + lamp_sheen;
    return vec4f(color, 1.0);
}
