// 受光 of a forward object's surface (D32): the light loop of a pixel, built from cluster.wgsl (which lights) and
// shade_light.wgsl (what each gives). After both; the pass declares the cluster bindings (ForwardPass does).

// Forward objects: direct light on the surface point p of pixel frag, the sum over the lights of its cluster cell of
// color x intensity x exposure x attenuation x cookie x N·L x shadow.
fn surface_direct_light(frag: vec2f, p: vec3f, n: vec3f, rotation: vec2f) -> vec3f {
    let view_depth = dot(p - frame.camera_pos, shadow.camera_forward);
    var sum = vec3f(0.0);
    let walk = lights_at(frag, p);
    for (var k = 0u; k < walk.count; k = k + 1u) {
        let i = walked_light(walk, k);
        let light = lights[i];
        let reach = light_reach(light, p);
        let ndl = max(dot(n, reach.l), 0.0);
        if (ndl <= 0.0 || reach.atten <= 0.0) {
            continue;
        }
        let s = light_shadow(light, p, n, view_depth, rotation);
        sum = sum + light.color * (light.intensity * frame.exposure * reach.atten * cookie(i, light, p)) * (ndl * s);
    }
    return sum;
}

// Forward objects: 受光量 of a surface point, the lighting pass's amount without its screen-space terms: luminance of
// the direct light plus the probes' indirect light and the ambient floor.
fn surface_light_amount(frag: vec2f, p: vec3f, n: vec3f, rotation: vec2f) -> f32 {
    return luminance(surface_direct_light(frag, p, n, rotation)) + sample_probes(p, n, true).irradiance + luminance(frame.ambient);
}
