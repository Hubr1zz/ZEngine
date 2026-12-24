// Frame step FroxelIntegrate (FroxelPass, compute, 8x8 groups): one thread per froxel column walks the slices front to
// back with the energy-conserving integration of Hillaire 2015 (Frostbite): slice k spans distances z(k)..z(k + 1),
// T_slice = exp(-sigma_t dz), S_int = (S - S T_slice) / sigma_t (S dz for a vanishing sigma_t), accum += T S_int,
// T *= T_slice; integrated(k) = (accum, T) = in-scatter (per component: sun, lamp, ambient luminance) and transmittance
// from the camera (from froxel.near) to the end of slice k (in-scatter clamped to 6e4 for rgba16float). sigma_t below 1e-5 takes the S dz limit, so a zero or tiny
// extinction never divides by zero. FroxelMath.Integrate mirrors it.
// Where regions have palettes of their own (a volume twice as deep, FroxelResources) the slices behind hold the color of
// the in-scatter: each slice adds what the light it brings changes in the color of the sum, in the palettes of the place
// of the slice. With one palette along the ray that is the color of the whole sum, as without regions.
// common.wgsl, scene_common.wgsl and shade_fog.wgsl are prepended at load time.

@group(1) @binding(0) var scatter: texture_3d<f32>;
@group(1) @binding(1) var integrated: texture_storage_3d<rgba16float, write>;

@compute @workgroup_size(8, 8, 1)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    if (id.x >= fog.grid_x || id.y >= fog.grid_y) {
        return;
    }
    var accum = vec3f(0.0);
    var transmittance = 1.0;
    var z0 = fog.near;
    let colored = textureDimensions(integrated).z > fog.slices;
    var color = vec3f(0.0);
    var sum_color = vec3f(0.0);
    for (var k = 0u; k < fog.slices; k = k + 1u) {
        let z1 = slice_distance(f32(k + 1u));
        let dz = z1 - z0;
        let coord = vec3i(i32(id.x), i32(id.y), i32(k));
        let s = textureLoad(scatter, coord, 0);
        let t_slice = exp(-s.a * dz);
        var s_int = s.rgb * dz;
        if (s.a >= 1e-5) {
            s_int = (s.rgb - s.rgb * t_slice) / s.a;
        }
        let before = min(accum, vec3f(6e4));
        accum = accum + transmittance * s_int;
        transmittance = transmittance * t_slice;
        textureStore(integrated, coord, vec4f(min(accum, vec3f(6e4)), transmittance));
        if (colored) {
            let last = palette_mix;
            use_palette_at(froxel_world(vec3f(vec2f(id.xy) + 0.5, f32(k) + 0.5)));
            if (last.slot != palette_mix.slot || last.other != palette_mix.other || last.weight != palette_mix.weight) {
                sum_color = inscatter_color(before);
            }
            let next = inscatter_color(min(accum, vec3f(6e4)));
            color = color + next - sum_color;
            sum_color = next;
            textureStore(integrated, coord + vec3i(0, 0, i32(fog.slices)), vec4f(clamp(color, vec3f(-6e4), vec3f(6e4)), 1.0));
        }
        z0 = z1;
    }
}
