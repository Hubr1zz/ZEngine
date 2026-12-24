// D22 AO shared by ssao_gtao.wgsl, contact_shadow.wgsl and lighting.wgsl: the Ao uniform struct (AoUniforms in Ao/AoResources.cs), the
// creature capsule (GpuCapsule) and the pure AO math. Ao/AoMath.cs mirrors every function here; change both together.
// Prepended after scene_common.wgsl; bindings are declared by each pass.

struct Ao {
    view: mat4x4f,                // world -> view (right-handed, camera looks down -z)
    radius: f32,                  // ao.radius (meters)
    strength: f32,                // ao.strength; 0 = small AO off (the pass did not run, use 1)
    direct: f32,                  // ao.direct: share of the AO that also darkens direct light
    capsule_strength: f32,        // ao.capsule.strength, 0 when disabled
    slices: u32,                  // GTAO slices / steps per slice side (AoMath.SliceSteps of ao.samples)
    steps: u32,
    capsule_count: u32,
    pixel_scale: f32,             // view-space pixel size at depth 1 = 2 tan(fov / 2) / viewport height
    group_count: u32,             // capsule groups (AoMath.BuildGroups: runs of one creature chain)
    contact_length: f32,          // shadow.contact.length (meters)
    contact_steps: u32,           // shadow.contact.steps; 0 = contact shadows off (ao.small G is 1 or unwritten, use 1)
    contact_thickness: f32,       // assumed occluder thickness (ContactShadowMath.Thickness of the length)
}

struct Capsule {
    a: vec3f,
    radius: f32,
    b: vec3f,
    _pad0: f32,
}

// Bounding sphere of a run of capsules (GpuCapsuleGroup).
struct CapsuleGroup {
    center: vec3f,
    radius: f32,
    first: u32,
    count: u32,
    _pad0: u32,
    _pad1: u32,
}

const CAPSULE_FADE_START: f32 = 3.0;   // AoMath.CapsuleFadeStart (radii)
const CAPSULE_FADE_END: f32 = 6.0;     // AoMath.CapsuleFadeEnd (radii)

// Small AO factor: mix(1, GTAO visibility, saturate(ao.strength x material ao_small)). AoMath.SmallAoFactor.
fn small_ao_factor(visibility: f32, strength: f32, material_strength: f32) -> f32 {
    return mix(1.0, visibility, clamp(strength * material_strength, 0.0, 1.0));
}

// D22 light amount: direct x shadow x mix(1, AO, ao.direct) + indirect x AO x capsule visibility. AoMath.LightAmount.
fn ao_light_amount(direct_shadowed: f32, indirect: f32, ao_value: f32, ao_direct: f32, capsule_visibility: f32) -> f32 {
    return direct_shadowed * mix(1.0, ao_value, ao_direct) + indirect * ao_value * capsule_visibility;
}

// Cosine-weighted form factor about an axis of a sphere seen under sin^2 sigma at cos theta (Quilez above the horizon,
// Snyder / Lagarde sphere illuminance / pi across it). AoMath.SphereFormFactor.
fn sphere_form_factor(cos_theta: f32, sin_sigma_sq: f32) -> f32 {
    let s2 = clamp(sin_sigma_sq, 0.0, 0.9999);
    if (cos_theta * cos_theta > s2) {
        return s2 * max(cos_theta, 0.0);
    }
    let sin_theta = sqrt(max(1.0 - cos_theta * cos_theta, 0.0));
    let x = sqrt(1.0 / s2 - 1.0);
    let y = -x * cos_theta / sin_theta;
    let sin_theta_sqrt_y = sin_theta * sqrt(max(1.0 - y * y, 0.0));
    let illuminance = (cos_theta * acos(clamp(y, -1.0, 1.0)) - x * sin_theta_sqrt_y) * s2 + atan(sin_theta_sqrt_y / x);
    return clamp(illuminance / PI, 0.0, 1.0);
}

// Point of segment a-b closest to the ray p + t dir (t >= 0). AoMath.SegmentPointClosestToRay.
fn segment_point_closest_to_ray(a: vec3f, b: vec3f, p: vec3f, dir: vec3f) -> vec3f {
    let d1 = b - a;
    let r = a - p;
    let length_sq = dot(d1, d1);
    if (length_sq < 1e-12) {
        return a;
    }
    let along = dot(d1, dir);
    let c = dot(d1, r);
    let f = dot(dir, r);
    let denominator = length_sq - along * along;
    var s = 0.0;
    if (denominator > 1e-8) {
        s = clamp((along * f - c) / denominator, 0.0, 1.0);
    }
    let t = along * s + f;
    if (t < 0.0) {
        s = clamp(-c / length_sq, 0.0, 1.0);
    }
    return a + d1 * s;
}

// Occlusion of the sky (up) light at receiver p / normal n by one capsule: sphere at the capsule point closest to the
// up ray, form factor about +Y, x share above the receiver's tangent plane, x distance fade. AoMath.CapsuleOcclusion.
fn capsule_occlusion(p: vec3f, n: vec3f, capsule: Capsule) -> f32 {
    let r = capsule.radius;
    if (r <= 0.0) {
        return 0.0;
    }
    // Early out (exact): outside the bounding sphere of the influence region nothing is occluded.
    let mid = 0.5 * (capsule.a + capsule.b);
    let bound = 0.5 * length(capsule.b - capsule.a) + CAPSULE_FADE_END * r;
    let to_mid = p - mid;
    if (dot(to_mid, to_mid) >= bound * bound) {
        return 0.0;
    }
    let center = segment_point_closest_to_ray(capsule.a, capsule.b, p, vec3f(0.0, 1.0, 0.0));
    let d = center - p;
    let distance = length(d);
    if (distance >= CAPSULE_FADE_END * r || distance < 1e-6) {
        return 0.0;
    }
    let ratio = min(r / distance, 1.0);
    let form_factor = sphere_form_factor(d.y / distance, ratio * ratio);
    let above = clamp((dot(n, d) + r) / (2.0 * r), 0.0, 1.0);
    let fade = 1.0 - smoothstep(CAPSULE_FADE_START * r, CAPSULE_FADE_END * r, distance);
    return form_factor * above * fade;
}
