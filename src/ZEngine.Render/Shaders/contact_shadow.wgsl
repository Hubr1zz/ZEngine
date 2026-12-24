// Screen-space contact shadows of the main (cascaded directional) light, one thread per full-resolution pixel. Marches
// shadow.contact.steps steps of shadow.contact.length meters toward the light from the pixel's world position over the
// hardware depth; a step whose screen texel lies in front of the ray by more than the bias and less than the thickness
// occludes, with visibility (t / length)^2 of its distance t. Writes visibility (1 = lit, 0 = contact shadow) to the
// intermediate texture shadow.contact; ssao_gtao.wgsl copies it into the G channel of ao.small, which lighting.wgsl
// multiplies into the main light's shadow factor. Step jitter = the per-frame IGN (frame_ign), converged by TAA; no blur.
// Grass blades and foliage cards in the depth buffer occlude and receive like solid geometry (not handled yet).
// Ao/ContactShadowMath.cs mirrors the step schedule, bias, thickness and the occlusion test; change both together.
// Prepended: common.wgsl, scene_common.wgsl (group 0: frame, lights, shadow), ao_common.wgsl (Ao struct). Group 1 below.

@group(1) @binding(0) var depth: texture_depth_2d;
@group(1) @binding(1) var gbuffer_normal: texture_2d<f32>;
@group(1) @binding(2) var<uniform> ao: Ao;
@group(1) @binding(3) var contact_out: texture_storage_2d<CONTACT_FORMAT, write>;

const CONTACT_BIAS_PIXELS: f32 = 2.0;     // ContactShadowMath.BiasPixels
const CONTACT_BIAS_MIN: f32 = 0.002;      // ContactShadowMath.BiasMin (meters)
const CONTACT_OFFSET_PIXELS: f32 = 1.5;   // ContactShadowMath.OffsetPixels

// Distance from the camera plane (view-space depth, meters) of a world point.
fn linear_depth(p: vec3f) -> f32 {
    return -(ao.view * vec4f(p, 1.0)).z;
}

// ContactShadowMath.Occludes: the scene surface lies in front of the ray point by (bias, thickness).
fn contact_occludes(ray_depth: f32, scene_depth: f32, bias: f32, thickness: f32) -> bool {
    let d = ray_depth - scene_depth;
    return d > bias && d < thickness;
}

// ContactShadowMath.Fade: visibility of a hit at distance t along the ray, (t / length)^2, so only real contact stays
// dark and the far end of the ray fades into the cascaded shadow's soft edge instead of a hard rim.
fn contact_fade(t: f32, length: f32) -> f32 {
    let f = clamp(t / length, 0.0, 1.0);
    return f * f;
}

@compute @workgroup_size(8, 8, 1)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    let size = vec2i(textureDimensions(contact_out));
    let pix = vec2i(id.xy);
    if (pix.x >= size.x || pix.y >= size.y) {
        return;
    }
    let z = textureLoad(depth, pix, 0);
    if (z >= 1.0 || shadow.main_light == 0xFFFFFFFFu) {
        textureStore(contact_out, pix, vec4f(1.0));
        return;
    }
    let l = -lights[shadow.main_light].direction;
    let n = normalize(textureLoad(gbuffer_normal, pix, 0).xyz);
    if (dot(n, l) <= 0.0) {
        textureStore(contact_out, pix, vec4f(1.0));
        return;
    }
    let p = world_position(vec2f(pix) + 0.5, z);
    let pixel_size = linear_depth(p) * ao.pixel_scale;
    let start = p + n * (CONTACT_OFFSET_PIXELS * pixel_size);
    let noise = frame_ign(vec2f(pix) + vec2f(113.0, 71.0));
    let steps = f32(ao.contact_steps);
    var visibility = 1.0;
    for (var i = 0u; i < ao.contact_steps; i = i + 1u) {
        let t = (f32(i) + noise) / steps * ao.contact_length;
        let q = start + l * t;
        let clip = frame.view_proj * vec4f(q, 1.0);
        if (clip.w <= 0.0) {
            break;
        }
        let ndc = clip.xy / clip.w;
        let coord = vec2i(floor(vec2f(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5) * vec2f(size)));
        if (any(coord < vec2i(0)) || any(coord >= size)) {
            break;
        }
        if (all(coord == pix)) {
            continue;
        }
        let scene_z = textureLoad(depth, coord, 0);
        if (scene_z >= 1.0) {
            continue;
        }
        let ray_depth = linear_depth(q);
        let scene_depth = linear_depth(world_position(vec2f(coord) + 0.5, scene_z));
        let bias = max(CONTACT_BIAS_PIXELS * ray_depth * ao.pixel_scale, CONTACT_BIAS_MIN);
        if (contact_occludes(ray_depth, scene_depth, bias, ao.contact_thickness)) {
            visibility = contact_fade(t, ao.contact_length);
            break;
        }
    }
    textureStore(contact_out, pix, vec4f(visibility));
}
