// Decal pass (D21 secondary rows, DressingFile decals; clustered, docs/渲染收尾.md 第 4 节): one full-screen triangle.
// Per pixel: world position from depth (jittered inverse, same raster as Geometry), the cluster cell of the pixel
// (cluster.wgsl, the grid the lights use), then only the decals of that cell: into box space (unit box -0.5..0.5),
// outside -> next. uv = (x + 0.5, 0.5 - y) in the tile rect of the one atlas; fades by the angle between the G-buffer
// normal and the box +Z and toward the box ends in z. Foliage and emissive pixels get nothing. Output = the maximum over
// the decals of weights x atlas R + core weights x atlas G (r, g, b = weights of decal.row_r/g/b, a = darkening).
// Prepended: common.wgsl, scene_common.wgsl, cluster.wgsl.

struct Decal {
    model: mat4x4f,
    inv_model: mat4x4f,
    rect: vec4f,          // u0, v0, du, dv
    weights: vec4f,       // x atlas R
    core: vec4f,          // x atlas G
}

@group(1) @binding(0) var depth_tex: texture_depth_2d;
@group(1) @binding(1) var normal_tex: texture_2d<f32>;
@group(1) @binding(2) var material_tex: texture_2d<u32>;
@group(2) @binding(0) var<storage, read> decals: array<Decal>;
@group(2) @binding(1) var atlas: texture_2d<f32>;
@group(2) @binding(2) var atlas_sampler: sampler;
@group(2) @binding(3) var<uniform> cluster: Cluster;
@group(2) @binding(4) var<storage, read> cluster_cells: array<vec2u>;
@group(2) @binding(5) var<storage, read> cluster_items: array<u32>;

@fragment
fn fs_main(@builtin(position) frag: vec4f) -> @location(0) vec4f {
    let coord = vec2i(frag.xy);
    let z = textureLoad(depth_tex, coord, 0);
    let ndc = vec2f(frag.x / frame.viewport.x * 2.0 - 1.0, 1.0 - frag.y / frame.viewport.y * 2.0);
    let world_h = frame.inv_view_proj * vec4f(ndc, z, 1.0);
    let world = world_h.xyz / world_h.w;
    // Screen-space change of the world position, taken before any branch (uniform control flow); each decal turns it
    // into its uv gradient. A depth edge gives a large gradient = a blurry texel there.
    let world_dx = dpdx(world);
    let world_dy = dpdy(world);
    if (z >= 1.0) {
        return vec4f(0.0);
    }
    let m = textureLoad(material_tex, coord, 0);
    let mat = materials[m.a & MATERIAL_INDEX_MASK];
    if ((m.a & EMISSIVE_BIT) != 0u || (mat.flags & FOLIAGE_FLAG) != 0u) {
        return vec4f(0.0);
    }
    let cell = cluster_cell(frag.xy, world);
    var count = cell.decals;
    if (cluster.enabled == 0u) {
        count = cluster.decal_count;
    }
    let n = normalize(textureLoad(normal_tex, coord, 0).xyz);
    var value = vec4f(0.0);
    for (var k = 0u; k < count; k = k + 1u) {
        var index = k;
        if (cluster.enabled != 0u) {
            index = cluster_items[cell.offset + cell.lights + k];
        }
        let d = decals[index];
        let local = (d.inv_model * vec4f(world, 1.0)).xyz;
        if (any(abs(local) > vec3f(0.5))) {
            continue;
        }
        let uv = d.rect.xy + vec2f(local.x + 0.5, 0.5 - local.y) * d.rect.zw;
        let local_dx = (d.inv_model * vec4f(world_dx, 0.0)).xy;
        let local_dy = (d.inv_model * vec4f(world_dy, 0.0)).xy;
        let axis = normalize(d.model[2].xyz);
        let facing = smoothstep(0.15, 0.55, dot(n, axis));
        let ends = 1.0 - smoothstep(0.3, 0.5, abs(local.z));
        let texel = textureSampleGrad(atlas, atlas_sampler, uv, vec2f(local_dx.x, -local_dx.y) * d.rect.zw, vec2f(local_dy.x, -local_dy.y) * d.rect.zw);
        value = max(value, clamp((d.weights * texel.r + d.core * texel.g) * (facing * ends), vec4f(0.0), vec4f(1.0)));
    }
    return value;
}
