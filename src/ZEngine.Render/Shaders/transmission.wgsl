// Light through thin things (docs/薄片透光.md): materials with transmission > 0 (.materials, .dressing), whatever draws them:
// meshes, foliage cards, grass. A light behind the surface adds to the side the camera sees. Called from lighting.wgsl;
// needs shade_light.wgsl for the shadow maps and nothing of the G-buffer, so forward passes can use it too.
// With transmission = 0 nothing here changes a pixel. ShadingMath.Transmitted, TransmittedShare and TransmittedColor mirror it.

// Thinness of a pixel: mask = 1 for a leaf, 0 for its stem (gbuffer.albedo.a of these materials).
fn thinness(mat: Material, mask: f32) -> f32 {
    return mat.transmission * mask;
}

// Share of the light arriving from direction l that comes out of the side with normal n; facing = dot(n, l).
fn transmitted(facing: f32, thin: f32) -> f32 {
    return thin * max(-facing, 0.0);
}

// Where to look up the shadow of light that comes through (light_shadow): on the side turned to the light, at most depth meters
// away. A sheet no longer shades itself there, while anything thicker still has its own far side in front of the light. Use it
// with the normal 0: the point has already left the surface, and shadow.normal_offset grows with the distance to a local light
// (9 cm at 11 m in a scene without a sun), enough to jump over the wall behind ivy.
fn transmission_point(light: Light, p: vec3f, l: vec3f, depth: f32) -> vec3f {
    var way = depth;
    if (light.kind != 0u) {
        way = min(way, 0.5 * length(light.position - p));
    }
    return p + l * way;
}

// Share of transmitted light in the light amount of a pixel.
fn transmitted_share(through: f32, amount: f32) -> f32 {
    return saturate(through / max(amount, 1e-6));
}

// Palette materials: the share of the light that came through shows the color of transmission_row, with the texture detail kept.
fn transmitted_color(c: vec3f, row_color: vec3f, detail: vec3f, share: f32) -> vec3f {
    return mix(c, row_color + detail, share);
}
