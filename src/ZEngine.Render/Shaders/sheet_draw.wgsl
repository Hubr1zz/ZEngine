// Grass sheet step 5 (GrassSheetDrawPass): the floor under the blades, the blades, the ground around the sheet (relief
// mesh near the camera, a plain beyond). No light color: the tone moves along the sheet's two color ramps (sunlit,
// shadow), baked from its own steps or from palette rows (GrassSheetRamp). Objects of the scene shade the grass
// through the main light's cascades; the sheet itself casts nothing. The other lights come from sheet_light.wgsl.
// Every draw fogs itself with the engine's fog (shade_fog.wgsl). Atmosphere profiles: a weaker sun moves everything toward the shadow ramp like a cloud, and the whole
// is as bright as the stronger of what is left of the sun there and of the sky (daylight). Meshes have no vertex buffers: grid corners are decoded from vertex_index. common.wgsl,
// scene_common.wgsl, shade_light.wgsl, shade_palette.wgsl, transmission.wgsl, cluster.wgsl, shade_fog.wgsl, sheet_common.wgsl,
// sheet_blade.wgsl, sheet_root.wgsl and sheet_light.wgsl are prepended.

@group(1) @binding(0) var<uniform> sheet: GrassSheet;
@group(1) @binding(1) var field_tex: texture_2d<f32>;
@group(1) @binding(2) var land_tex: texture_2d<f32>;
@group(1) @binding(3) var mask_tex: texture_2d<f32>;
@group(1) @binding(4) var tuft_tex: texture_2d<f32>;
@group(1) @binding(5) var ramp_tex: texture_2d<f32>;      // 1024 x 2: sunlit ramp, shadow ramp
@group(1) @binding(6) var field_sampler: sampler;          // linear, clamp
@group(1) @binding(7) var<storage, read> blades: array<Blade>;
@group(1) @binding(8) var froxel_volume: texture_3d<f32>;
@group(1) @binding(9) var froxel_sampler: sampler;
@group(1) @binding(10) var<uniform> cluster: Cluster;
@group(1) @binding(11) var<storage, read> cluster_cells: array<vec2u>;
@group(1) @binding(12) var<storage, read> cluster_items: array<u32>;

const NEAR_SEGMENTS = 7.0;
const FAR_SEGMENTS = 3.0;
const FAR_VERTICES = 16u;       // far blades have vertex numbers from here on (GrassSheetResources.BladeIndices)
const GRID_SPACING = 0.5;      // m, floor and relief mesh (GrassSheetMesh.Spacing)
const WET_SHEEN_POWER = 6.0;

fn fogged(color: vec3f, frag: vec4f, p: vec3f) -> vec4f {
    let f = forward_fog(froxel_volume, froxel_sampler, frag.xy, vec3f(p.xy, -p.z));
    return vec4f(color * f.transmittance + f.inscatter, 1.0);
}

// Shadow of the scene's objects from the cascades of the main light, 1 = lit: 3 x 3 tent of 2 x 2 comparisons
// shadow.pcf_radius texels apart. No per-pixel rotation: without TAA it would show as grain on the flat colors.
fn object_shadow(p: vec3f) -> f32 {
    if (shadow.main_light == 0xFFFFFFFFu) {
        return 1.0;
    }
    let world = vec3f(p.xy, -p.z);
    let view_depth = dot(world - frame.camera_pos, shadow.camera_forward);
    let c = cascade_index(view_depth);
    if (c >= shadow.cascade_count) {
        return 1.0;
    }
    let q = project(shadow.cascade_view_proj[c], world);
    if (q.z < 0.0) {
        return 1.0;
    }
    let texel = shadow.pcf_radius / shadow.cascade_size;
    var sum = 0.0;
    for (var y = -1; y <= 1; y++) {
        for (var x = -1; x <= 1; x++) {
            let weight = f32((2 - abs(x)) * (2 - abs(y))) / 16.0;
            sum += weight * textureSampleCompareLevel(shadow_cascades, shadow_sampler, q.xy + vec2f(f32(x), f32(y)) * texel, c, q.z);
        }
    }
    return mix(sum, 1.0, smoothstep(0.9, 1.0, view_depth / shadow.max_distance));
}

fn sheet_ramp(tone: f32, row: f32) -> vec3f {
    return textureSampleLevel(ramp_tex, field_sampler, vec2f(mix(0.5, 1023.5, sheet_saturate(tone)) / 1024.0, row), 0.0).rgb;
}

fn sheet_color(tone: f32, shade: f32) -> vec3f {
    return mix(sheet_ramp(tone, 0.25), sheet_ramp(tone, 0.75), shade);
}

// Share of the sun that is up, for the place on the ramps.
fn sun_share() -> f32 {
    return sheet_saturate(sheet.daylight.x);
}

// Brightness of a place that gets this much of the sun (0..1, without sun_share).
fn day_level(open_to_sun: f32) -> f32 {
    return max(sheet.daylight.y, sheet.daylight.x * open_to_sun);
}

// Sunlight coming through: less with thickness, more looking into the sun, uneven between color patches.
fn sheet_glow(thickness: f32, interior: f32, view_ray: vec3f, patch_level: f32) -> f32 {
    let facing = dot(normalize(view_ray.xz + 1e-5), normalize(sheet.to_light.xz + 1e-5)) * 0.5 + 0.5;
    let glow = exp(-thickness * sheet.p.transmission_density) * (1.0 - interior * sheet.p.lit_core) * mix(1.0, facing * 1.3, GLOW_FACING);
    return sheet_saturate(glow * mix(1.0, 0.45 + 0.8 * patch_level, sheet_saturate(sheet.p.patch_strength * 2.0)));
}

// tip: 0 root, 1 tip; strand: 1 blade, 0 floor; obstacle: object_shadow; lamp: sheet_light, all 0 without other lights, which
// leaves every term below as it is.
fn canopy_color(root: RootShade, p: vec3f, tip: f32, tangent: vec3f, strand: f32, obstacle: f32, lamp: SheetLight) -> vec3f {
    let to_light = sheet.to_light;
    // The deeper below the sheet, the more the grass around blocks.
    let depth = max(root.canopy_y - p.y, 0.0);
    let occlusion = exp(-depth * sheet.p.occlusion);
    let open_to_sun = root.shadow * obstacle;
    let sun = open_to_sun * sun_share();
    let lit = root.lit * sun;
    let view_ray = p - sheet.camera;
    let path = root.path + depth / max(to_light.y, 0.15) * 0.35;
    let glow = sun * sheet_glow(path, root.interior, view_ray, root.patch_level) * (1.0 - root.back);

    let lamplit = screen_light(lamp.front, lamp.through);
    var tone = root.tone + tip * sheet.p.tip_tone - (1.0 - screen_light(sun, lamplit)) * sheet.p.shadow_tone + glow * sheet.p.transmission * 0.6 - root.back * (1.0 - lamplit) * 0.2 + lamp.through * 0.6;
    tone = mix(0.05, tone, occlusion);
    let shade = 1.0 - screen_light(sun * (1.0 - root.back), lamplit) * mix(1.0 - sheet.p.shadow_depth, 1.0, occlusion);
    var color = sheet_color(tone, shade) * mix(sheet.p.root_darken, 1.0, occlusion);
    let highlight = max(max(lit * lit * LIT_HIGHLIGHT, smoothstep(0.45, 0.85, glow) * sheet.p.transmission), smoothstep(0.45, 0.85, lamp.through)) * occlusion;
    color = mix(color, sheet.sunlit.rgb, highlight);

    // Light through the blades when looking into the sun.
    let view_direction = normalize(-view_ray);
    let backlit = pow(sheet_saturate(dot(view_direction, -normalize(to_light + vec3f(0.0, 0.3, 0.0)))), 3.0);
    color += sheet.sunlit.rgb * backlit * sheet.p.backlight * sun * occlusion * mix(0.4, 1.0, tip);

    // Blades shine like threads: the highlight moves with their direction.
    let along = dot(tangent, normalize(to_light + view_direction));
    color += sheet.sunlit.rgb * pow(sqrt(sheet_saturate(1.0 - along * along)), sheet.p.gloss_power) * sheet.p.gloss * sun * occlusion * tip * strand;

    color = color * max(day_level(open_to_sun), lamplit) + lamp.dye * occlusion;

    // Wet blades mirror the sky the same way, sun or not.
    if (sheet.sunlit.w > 0.0) {
        let up = dot(tangent, normalize(vec3f(0.0, 1.0, 0.0) + view_direction));
        color += sheet.sky_horizon.rgb * frame.sky_intensity * pow(sheet_saturate(1.0 - up * up), WET_SHEEN_POWER) * sheet.sunlit.w * occlusion * tip * strand;
    }
    return color;
}

fn debug_grey(value: f32) -> vec4f {
    return vec4f(vec3f(sheet_saturate(value)), 1.0);
}

// sheet.debug (GrassSheetDebug): the shared part of what a surface shows instead of its color.
fn debug_color(root: RootShade, xz: vec2f, obstacle: f32, lamp: SheetLight, kind: vec3f) -> vec4f {
    switch (sheet.debug_view) {
        case 1u: {
            return debug_grey((root.canopy_y - sheet.ground_y) / max(sheet.p.canopy_height + sheet.p.terrain_height, 1e-3));
        }
        case 2u: {
            let lean = sample_field(xz).y;
            return vec4f(sheet_saturate(lean), 0.0, sheet_saturate(-lean * 2.0), 1.0);
        }
        case 3u: {
            return debug_grey(root.tone);
        }
        case 4u: {
            return debug_grey(root.shadow * obstacle);
        }
        case 5u: {
            return debug_grey(root.patch_level);
        }
        case 6u: {
            return debug_grey(root.path / max(sheet.p.canopy_height, 1e-3) * 0.25);
        }
        case 8u: {
            return vec4f(lamp.front, lamp.through, 0.0, 1.0);
        }
        default: {
            return vec4f(kind, 1.0);
        }
    }
}

// ---- blades ----

struct BladeVarying {
    @builtin(position) position: vec4f,
    @location(0) world: vec4f,              // w: 0 root, 1 tip
    @location(1) tangent: vec3f,
    @location(2) dots: vec3f,               // dotted blades: x across (m), y half width there (m), z 1 = dotted
    @location(3) @interpolate(flat) shade0: vec4f,
    @location(4) @interpolate(flat) shade1: vec4f,
    @location(5) @interpolate(flat) shade2: vec4f,  // RootShade relief, root height, sun_reach_scale, gold_glint
    @location(6) @interpolate(flat) kind: vec2f,    // x 1 = gold, y 1 = far
}

// Blades keep their shape; only where they take shadow from is raised, as if they were longer, so some tips come out of
// the shadow of slopes and objects (sheet.sun_reach). Few blades reach far: scattered lit tips, not an even edge.
fn sun_reach_scale(random: f32) -> f32 {
    let reach = fract(random * 31.71);
    return sheet.p.sun_reach * reach * reach;
}

// height: m above the root; along: 0 root, 1 tip.
fn sun_lift(height: f32, along: f32, reach_scale: f32) -> f32 {
    let start = 1.0 - sheet.p.sun_reach_range;
    return max(height, 0.0) * reach_scale * smoothstep(start - 0.15, start + 0.15, along);
}

// Brightness of a gold blade: it flashes when the wind bends it to an angle of its own, brighter in stronger wind, and
// more so when its tip mirrors the sun to the camera (above 1 then). Between flashes it looks like any other blade.
fn gold_glint(blade: Blade) -> f32 {
    let angle = length(blade.bend);
    let phase = angle * sheet.p.gold_sparkle_rate + fract(blade.random * 91.37);
    var flash = pow(0.5 + 0.5 * cos(phase * SHEET_TWO_PI), GOLD_SHARPNESS);
    flash *= mix(GOLD_CALM, 1.0, smoothstep(0.0, GOLD_GUST, abs(sample_field(blade.root.xz).y)));

    // The blade as a thread: brightest when it runs across the half vector.
    let leaning = blade.bend / max(angle, 1e-4) * sin(angle);
    let to_camera = sheet.camera - blade.root;
    let along = dot(vec3f(leaning.x, cos(angle), leaning.y), normalize(sheet.to_light + normalize(to_camera)));
    flash *= mix(1.0, GOLD_MIRROR_GAIN * pow(sheet_saturate(1.0 - along * along), 0.5 * GOLD_MIRROR), sheet.p.gold_reflect);

    // Far blades are thinner than a pixel: bright ones would flicker.
    var nearness = 1.0;
    if (sheet.p.gold_fade_distance > 0.0) {
        nearness = min(1.0, sheet.p.gold_fade_distance / length(to_camera));
    }
    return mix(1.0, flash, sheet.p.gold_sparkle) * nearness * nearness;
}

fn blade_half_width(blade: Blade, s: f32) -> f32 {
    return blade.half_width * (1.0 - pow(abs(s), sheet.p.blade_fullness));
}

@vertex
fn vs_blade(@builtin(vertex_index) index: u32, @builtin(instance_index) instance: u32) -> BladeVarying {
    // Not told apart by first_instance: D3D12 leaves it out of instance_index in indirect draws.
    let is_far = index >= FAR_VERTICES;
    let blade = blades[instance + select(0u, sheet.near_capacity, is_far)];
    let vertex = index % FAR_VERTICES;
    let segments = select(NEAR_SEGMENTS, FAR_SEGMENTS, is_far);
    let s = f32(vertex / 2u) / segments;
    let side = select(-1.0, 1.0, (vertex & 1u) != 0u);

    // An arc of constant curvature, so bending keeps the length.
    let magnitude = length(blade.bend);
    var bend_direction = vec2f(1.0, 0.0);
    if (magnitude > 1e-4) {
        bend_direction = blade.bend / magnitude;
    }
    let angle = max(magnitude, 1e-3);
    let start = 0.15 * angle;
    let arc = 0.85 * angle;
    let phi = start + arc * s;
    let horizontal = (cos(start) - cos(phi)) / arc;
    let vertical = (sin(phi) - sin(start)) / arc;
    var p = blade.root + blade.length * vec3f(bend_direction.x * horizontal, vertical, bend_direction.y * horizontal);
    let tangent = vec3f(bend_direction.x * sin(phi), cos(phi), bend_direction.y * sin(phi));

    // Mostly turned to the camera, so a blade never vanishes edge-on.
    let face_side = vec3f(-bend_direction.y, 0.0, bend_direction.x);
    var view_side = normalize(cross(tangent, sheet.camera - p) + 1e-5);
    if (dot(view_side, face_side) < 0.0) {
        view_side = -view_side;
    }
    // At least a pixel wide below the tip; without multisampling it would break into dots otherwise.
    let pixel_size = distance(sheet.camera, p) * sheet.pixel_scale;
    var half_width = blade_half_width(blade, s);
    var drawn_width = max(half_width, select(0.0, 0.5 * pixel_size, s < 0.999));
    var dots = vec3f(0.0);
    let dot_share = sheet.p.dot_amount * smoothstep(sheet.p.dot_start, max(sheet.p.dot_full, sheet.p.dot_start + 0.01), distance(sheet.camera, blade.root));
    if (fract(blade.random * 47.13) < dot_share) {
        // Dotted blades: drawn wider, cut to the true shape per pixel in the fragment shader.
        let margin = 1.5 * pixel_size;
        if (s > 0.999) {
            p += tangent * margin;
            half_width = -blade_half_width(blade, 1.0 - 1.0 / segments) * margin * segments / max(blade.length, 1e-3);
        }
        drawn_width = max(half_width, 0.0) + margin;
        dots = vec3f(side * drawn_width, half_width, 1.0);
    }
    p += normalize(mix(face_side, view_side, 0.75)) * (side * drawn_width);

    var out: BladeVarying;
    out.position = sheet.view_proj * vec4f(p, 1.0);
    out.world = vec4f(p, s);
    out.tangent = tangent;
    out.dots = dots;
    out.shade0 = blade.shade0;
    out.shade1 = vec4f(unpack2x16unorm(blade.interior_patch), blade.path, blade.canopy_y);
    var glint = 0.0;
    if (blade.random >= 1.0) {
        glint = gold_glint(blade);
    }
    out.shade2 = vec4f(blade.relief, blade.root.y, sun_reach_scale(blade.random), glint);
    out.kind = vec2f(step(1.0, blade.random), select(0.0, 1.0, is_far));
    return out;
}

@fragment
fn fs_blade(in: BladeVarying) -> @location(0) vec4f {
    if (in.dots.z > 0.5 && abs(in.dots.x) >= in.dots.y) {
        discard;
    }
    let p = in.world.xyz;
    let lift = sun_lift(p.y - in.shade2.y, in.world.w, in.shade2.z);
    let at_root = RootShade(in.shade0.x, in.shade0.y, in.shade0.z, in.shade0.w, in.shade1.x, in.shade1.y, in.shade1.z, in.shade1.w, in.shade2.x);
    let root = reach_sun(at_root, max(p.y - at_root.canopy_y, 0.0) + lift);
    let obstacle = object_shadow(p + vec3f(0.0, lift, 0.0));
    var lamp = SheetLight(0.0, 0.0, vec3f(0.0));
    if (SHEET_LIGHTS) {
        lamp = sheet_light(p, in.position.xy, sample_land(p.xz).yz, normalize(in.tangent), max(root.canopy_y - p.y, 0.0), true);
    }
    if (sheet.debug_view != 0u) {
        return debug_color(root, p.xz, obstacle, lamp, mix(mix(vec3f(0.9, 0.3, 0.2), vec3f(0.2, 0.4, 0.9), in.kind.y), vec3f(1.0, 0.9, 0.1), in.kind.x));
    }
    var color = canopy_color(root, p, in.world.w, normalize(in.tangent), 1.0, obstacle, lamp);
    if (in.kind.x > 0.5) {
        // Gold blades light up only in the sun, and not where they are buried in the grass.
        let buried = exp(-max(root.canopy_y - p.y, 0.0) * sheet.p.occlusion);
        let sunlit = smoothstep(GOLD_THRESHOLD, GOLD_THRESHOLD + 0.3, root.lit * root.shadow * obstacle) * buried;
        let gold = in.shade2.w * pow(max(in.world.w, 1e-3), sheet.p.gold_tip_focus) * sunlit * sheet.gold.w * sun_share();
        color = mix(color, sheet.gold.rgb * mix(0.75, 1.0, in.world.w), sheet_saturate(gold)) * max(gold, 1.0);
    }
    return fogged(color, in.position, p);
}

// ---- floor and ground ----

struct GroundVarying {
    @builtin(position) position: vec4f,
    @location(0) world: vec3f,
    @location(1) land: vec3f,                       // xy slope, z terrain shadow
    @location(2) @interpolate(flat) plain: u32,     // 1 = the plain beyond the relief mesh
}

// Corner of a square grid of 2 x rings cells per side, centered on the origin (GrassSheetMesh).
fn grid_corner(index: u32, rings: u32) -> vec2f {
    let side = 2u * rings + 1u;
    return (vec2f(f32(index % side), f32(index / side)) - f32(rings)) * GRID_SPACING;
}

@vertex
fn vs_floor(@builtin(vertex_index) index: u32) -> GroundVarying {
    let xz = sheet.floor_center + grid_corner(index, sheet.floor_rings);
    let terrain = sample_land(xz).x;
    let grass = sample_field(xz).x - terrain;
    let offset = xz - sheet.camera.xz;
    // Rises to the height of the sheet where the blades thin out, and comes back to the ground at the end of the field.
    var share = mix(sheet.p.floor_height, 1.0, smoothstep(0.55 * sheet.p.blade_radius, sheet.p.blade_radius, length(offset)));
    let field_radius = 0.5 / sheet.field.z;
    share *= 1.0 - smoothstep(0.85 * field_radius, 0.97 * field_radius, max(abs(offset.x), abs(offset.y)));
    var out: GroundVarying;
    out.world = vec3f(xz.x, sheet.ground_y + terrain + grass * share, xz.y);
    out.position = sheet.view_proj * vec4f(out.world, 1.0);
    return out;
}

@fragment
fn fs_floor(in: GroundVarying) -> @location(0) vec4f {
    let p = in.world;
    if (any(abs(p.xz - sheet.bounds.xy) > sheet.bounds.zw)) {
        discard;
    }
    let root = reach_sun(root_shading(p.xz, 0.5), 0.0);
    let obstacle = object_shadow(p);
    var lamp = SheetLight(0.0, 0.0, vec3f(0.0));
    if (SHEET_LIGHTS) {
        lamp = sheet_light(p, in.position.xy, sample_land(p.xz).yz, vec3f(0.0, 1.0, 0.0), max(root.canopy_y - p.y, 0.0), true);
    }
    if (sheet.debug_view != 0u) {
        return debug_color(root, p.xz, obstacle, lamp, vec3f(0.12));
    }
    let color = canopy_color(root, p, 0.0, vec3f(0.0, 1.0, 0.0), 0.0, obstacle, lamp);
    return fogged(color, in.position, p);
}

@vertex
fn vs_relief(@builtin(vertex_index) index: u32) -> GroundVarying {
    let xz = sheet.relief.xy + grid_corner(index, sheet.relief_rings);
    let height = terrain_height(xz);
    var out: GroundVarying;
    out.world = vec3f(xz.x, sheet.ground_y + height, xz.y);
    out.land = vec3f(terrain_gradient(xz), relief_shade(terrain_shadow_depth(xz, height)));
    out.position = sheet.view_proj * vec4f(out.world, 1.0);
    return out;
}

@vertex
fn vs_plain(@builtin(vertex_index) index: u32) -> GroundVarying {
    var corners = array<vec2f, 6>(vec2f(-1.0, -1.0), vec2f(1.0, -1.0), vec2f(1.0, 1.0), vec2f(-1.0, -1.0), vec2f(1.0, 1.0), vec2f(-1.0, 1.0));
    let xz = sheet.bounds.xy + corners[index] * sheet.relief.w;
    var out: GroundVarying;
    out.world = vec3f(xz.x, sheet.ground_y, xz.y);
    out.plain = 1u;
    out.position = sheet.view_proj * vec4f(out.world, 1.0);
    return out;
}

@fragment
fn fs_ground(in: GroundVarying) -> @location(0) vec4f {
    let p = in.world;
    let offset = abs(p.xz - sheet.relief.xy);
    // The plain leaves out what the relief mesh covers, except half a meter of overlap (no gap with multisampling).
    if (in.plain == 1u && max(offset.x, offset.y) < sheet.relief.z - 0.5) {
        discard;
    }
    let n = normalize(vec3f(-in.land.x * sheet.p.terrain_contrast, 1.0, -in.land.y * sheet.p.terrain_contrast));
    let back = back_shade(n);
    let patch_level = color_patch(p.xz);
    let open_to_sun = object_shadow(p) * (1.0 - cloud_shadow(p.xz).x * sheet.p.cloud_strength) * (1.0 - in.land.z * sheet.p.relief_shadow);
    let sun = open_to_sun * sun_share();
    let glow = sun * (1.0 - back) * sheet_glow(0.0, 1.0, p - sheet.camera, patch_level);
    var lamp = SheetLight(0.0, 0.0, vec3f(0.0));
    if (SHEET_LIGHTS) {
        lamp = sheet_light(p, in.position.xy, in.land.xy, vec3f(0.0, 1.0, 0.0), 0.0, false);
    }
    let lamplit = screen_light(lamp.front, lamp.through);
    let tone = base_tone(p.xz, patch_level) + GROUND_TONE - (1.0 - screen_light(sun, lamplit)) * sheet.p.shadow_tone + glow * sheet.p.transmission * 0.6 - back * (1.0 - lamplit) * 0.2 + lamp.through * 0.6;
    if (sheet.debug_view != 0u) {
        let root = RootShade(tone, sun, back, 0.0, 1.0, patch_level, 0.0, p.y, 0.0);
        return debug_color(root, p.xz, 1.0, lamp, vec3f(0.3, 0.25, 0.2));
    }
    let highlight = max(smoothstep(0.45, 0.85, glow) * sheet.p.transmission, smoothstep(0.45, 0.85, lamp.through));
    let color = mix(sheet_color(tone, 1.0 - screen_light(sun * (1.0 - back), lamplit)), sheet.sunlit.rgb, highlight);
    return fogged(color * max(day_level(open_to_sun), lamplit) + lamp.dye, in.position, p);
}
