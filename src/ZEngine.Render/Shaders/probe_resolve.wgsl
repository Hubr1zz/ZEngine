// Real-time probes, last step: writes the probe textures of the picture (ProbeResources), a blend from the previous
// result (probe_in) to the current one, so that light changes glide over the frames an update takes. Both hold the grids
// open, closed, sky and rows (palette row, share).

@group(0) @binding(8) var<storage, read> probe_in: array<vec4f>;
@group(0) @binding(12) var<storage, read> probe_now: array<vec4f>;
// Per probe the first two bytes of the aux texture: AO, validity.
@group(0) @binding(13) var<storage, read> probe_aux: array<u32>;
@group(0) @binding(14) var sh_texture: texture_storage_3d<rgba16float, write>;
@group(0) @binding(15) var aux_texture: texture_storage_3d<rgba8unorm, write>;

fn blended(at: u32, share: f32) -> vec4f {
    return clamp(mix(probe_in[at], probe_now[at], share), vec4f(-65000.0), vec4f(65000.0));
}

// job.mode = share of the current result, as the bits of a float.
@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    if (id.x >= job.count) {
        return;
    }
    let index = job.first + id.x;
    let share = bitcast<f32>(job.mode);
    let texel = vec3u(index % gi.probe_dims.x, index / gi.probe_dims.x % gi.probe_dims.y, index / (gi.probe_dims.x * gi.probe_dims.y));
    let layer = vec3u(0u, 0u, gi.probe_dims.z);
    textureStore(sh_texture, texel, blended(index, share));
    textureStore(sh_texture, texel + layer, blended(2u * gi.probe_count + index, share));
    if (textureDimensions(sh_texture).z > 2u * gi.probe_dims.z) {
        // Without a main light both states are the open one.
        let closed = select(0u, gi.probe_count, gi.has_two_states != 0u);
        textureStore(sh_texture, texel + layer * 2u, blended(closed + index, share));
    }
    // A row cannot be blended: another one fades in after the old one is gone.
    let before = probe_in[3u * gi.probe_count + index].xy;
    var row = probe_now[3u * gi.probe_count + index].xy;
    if (row.x == before.x) {
        row.y = mix(before.y, row.y, share);
    } else if (share < 0.5) {
        row = vec2f(before.x, before.y * (1.0 - 2.0 * share));
    } else {
        row.y *= 2.0 * share - 1.0;
    }
    textureStore(aux_texture, texel, vec4f(unpack4x8unorm(probe_aux[index]).xy, row.x / 255.0, row.y));
}
