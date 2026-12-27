// S5 shallow-water surface, a forward object (D32) over the lit and fogged image, after common.wgsl, scene_common.wgsl,
// cluster.wgsl, shade_light.wgsl, shade_fog.wgsl, water_common.wgsl. One quad per pair of neighbouring cell centres, height bed + depth (dry cells sink
// under the bed and fade out at the shore). Premultiplied blend over hdr.fog: the bottom (already fogged by FogApply)
// shows through exp(-absorb x path length), the rest is the water row of the palette at the 受光位置 (D21) of the lights
// of its cluster cell, each as on any surface (range, cone, cookie, shadow maps: shade_light.wgsl), plus a Fresnel
// reflection of the sky colour and a glint of every light that is not a glow. The water fogs itself (D35, shade_fog.wgsl): its own color x the
// capped transmittance plus the in-scatter x its opacity, so the fog over the bottom seen through it is not counted
// twice. Writes depth (TAA and the particles see the surface) and the surface's motion vector (from last frame's depth),
// blended by the same coverage.

// The frame uniforms again for the vertex stage (the scene group is fragment/compute only).
@group(1) @binding(0) var<uniform> vframe: Frame;
@group(1) @binding(1) var<uniform> water: WaterUniforms;
@group(1) @binding(2) var<storage, read> bed: array<f32>;
@group(1) @binding(3) var<storage, read> depth_now: array<f32>;
@group(1) @binding(4) var<storage, read> depth_prev: array<f32>;
@group(1) @binding(5) var froxel_volume: texture_3d<f32>;
@group(1) @binding(6) var froxel_sampler: sampler;
@group(1) @binding(10) var<uniform> cluster: Cluster;
@group(1) @binding(11) var<storage, read> cluster_cells: array<vec2u>;
@group(1) @binding(12) var<storage, read> cluster_items: array<u32>;
// water_rain.wgsl (bindings 8, 9) and water_fresnel and water_surroundings are appended: water_sky.wgsl, or water_reflection.wgsl (binding 7) with water.reflection on.

struct VsOut {
    @builtin(position) clip: vec4f,
    @location(0) world: vec3f,
    @location(1) normal: vec3f,
    @location(2) depth: f32,
    @location(3) clip_now: vec4f,
    @location(4) clip_prev: vec4f,
}

struct WaterOut {
    @location(0) color: vec4f,
    @location(1) motion: vec4f,
}

const DRY: f32 = 1e-3;

// Surface height for the normal: a dry neighbour counts as level with this cell (no slope into the bank).
fn neighbour(i: u32, j: u32, own: f32) -> f32 {
    let k = j * water.n + i;
    if (depth_now[k] < DRY) {
        return own;
    }
    return bed[k] + depth_now[k];
}

const CORNERS: array<vec2u, 6> = array<vec2u, 6>(vec2u(0u, 0u), vec2u(0u, 1u), vec2u(1u, 0u), vec2u(1u, 0u), vec2u(0u, 1u), vec2u(1u, 1u));

@vertex
fn vs_water(@builtin(vertex_index) vertex_index: u32) -> VsOut {
    let n = water.n;
    let quad = vertex_index / 6u;
    let corner = CORNERS[vertex_index % 6u];
    let i = quad % (n - 1u) + corner.x;
    let j = quad / (n - 1u) + corner.y;
    let k = j * n + i;
    let d = depth_now[k];
    let xz = cell_center(i, j);
    var y = bed[k] + d;
    var y_prev = bed[k] + depth_prev[k];
    if (d < DRY) {
        y = bed[k] - 0.05;
        y_prev = y;
    }
    let left = neighbour(max(i, 1u) - 1u, j, y);
    let right = neighbour(min(i + 1u, n - 1u), j, y);
    let back = neighbour(i, max(j, 1u) - 1u, y);
    let front = neighbour(i, min(j + 1u, n - 1u), y);
    var out: VsOut;
    let world = vec3f(xz.x, y, xz.y);
    out.clip = vframe.view_proj * vec4f(world, 1.0);
    out.world = world;
    out.normal = normalize(vec3f(left - right, 2.0 * water.cell, back - front));
    out.depth = d;
    out.clip_now = vframe.view_proj_nojitter * vec4f(world, 1.0);
    out.clip_prev = vframe.prev_view_proj * vec4f(xz.x, y_prev, xz.y, 1.0);
    return out;
}

fn clip_uv(clip: vec4f) -> vec2f {
    let ndc = clip.xy / clip.w;
    return vec2f(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
}

@fragment
fn fs_water(v: VsOut) -> WaterOut {
    let coverage = smoothstep(0.0, water.edge_fade, v.depth);
    if (coverage <= 0.004) {
        discard;
    }
    let calm = normalize(v.normal);
    var n = calm;
    let view = normalize(v.world - frame.camera_pos);
    var tone = 0.0;
    if (WATER_RAINED) {
        let foot = sqrt(length(dpdx(v.world.xz)) * length(dpdy(v.world.xz)));
        let drops = water_rain(v.world, foot, view);
        n = normalize(calm / max(calm.y, 0.2) - vec3f(drops.slope.x, 0.0, drops.slope.y));
        tone = drops.tone;
    }
    let cos_v = clamp(dot(-view, n), 0.0, 1.0);
    let fresnel = water_fresnel(cos_v);
    // Path through the water down to the bed, from the vertical depth and the view slant.
    let path = v.depth / max(-view.y, 0.15);
    let transmit = exp(-path * water.absorb);

    // 受光位置 of the water body: the lights of the pixel's cluster cell (N·L x range, cone, cookie and shadow, as in
    // lighting.wgsl) plus the ambient floor. The shadow is looked up at the calm surface: the rings of the rain tilt
    // the light, they do not move the water into another shadow.
    var light = luminance(frame.ambient);
    var glint = 0.0;
    let reflected = reflect(view, n);
    let view_depth = dot(v.world - frame.camera_pos, shadow.camera_forward);
    let angle = frame_ign(v.clip.xy) * 2.0 * PI;
    let rotation = vec2f(cos(angle), sin(angle));
    let walk = lights_at(v.clip.xy, v.world);
    for (var k = 0u; k < walk.count; k = k + 1u) {
        let i = walked_light(walk, k);
        let source = lights[i];
        let reach = light_reach(source, v.world);
        if (reach.atten <= 0.0) {
            continue;
        }
        let w = luminance(source.color) * source.intensity * frame.exposure * reach.atten * cookie(i, source, v.world) * light_shadow(source, v.world, calm, view_depth, rotation);
        light = light + w * max(dot(n, reach.l), 0.0);
        // Not of a glow (size > 0): it stands for lit fog, a glint would show a lamp in the air.
        if (source.size == 0.0) {
            glint = glint + w * frame.light_scale * pow(max(dot(reflected, reach.l), 0.0), 400.0);
        }
    }
    use_palette_at(v.world);
    let row = materials[water.material].palette_row;
    var light_pos = 1.0 - exp(-light * frame.light_scale);
    if (WATER_RAINED) {
        light_pos = saturate(light_pos + tone * 0.45);
    }
    let body = oklab_gamut_clip(sample_palette(row, light_pos));
    let highlight = oklab_gamut_clip(sample_palette(row, 1.0));

    // Premultiplied: result = src + bottom x (1 - alpha), bottom weight = transmit x (1 - fresnel).
    let around = water_surroundings(v, n);
    var rgb = body * (1.0 - transmit) * (1.0 - fresnel) + around * fresnel + highlight * min(glint, 4.0);
    var alpha = 1.0 - transmit * (1.0 - fresnel);
    if (WATER_RAINED) {
        // The rings also show over clear water: the bright side adds sky, both sides hide some of the bed.
        rgb += around * (fresnel * (water_ring_mirror(reflect(view, calm).y, reflected.y) * (1.0 + tone) - 1.0) + max(tone, 0.0) * 0.35);
        alpha = saturate(alpha + abs(tone) * 0.45);
    }
    let fogged = forward_fog(froxel_volume, froxel_sampler, v.clip.xy, v.world);
    var out: WaterOut;
    out.color = vec4f(rgb * fogged.transmittance + fogged.inscatter * alpha, alpha) * coverage;
    var motion = vec2f(4.0);
    if (v.clip_prev.w > 1e-6) {
        motion = clip_uv(v.clip_now) - clip_uv(v.clip_prev);
    }
    out.motion = vec4f(motion * coverage, 0.0, coverage);
    return out;
}
