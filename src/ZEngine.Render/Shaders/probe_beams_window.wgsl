// probe_beams.wgsl for the window of a streamed world: a ray may meet a moving thing first (probe_meet.wgsl).

@group(0) @binding(17) var<storage, read> met: array<u32>;

fn beams_before(ray: u32, origin: vec3f, direction: vec3f, end: f32) -> f32 {
    var thing = MET_NOTHING;
    if (gi.object_count > 0u) {
        thing = met[ray];
    }
    let light = beams_along(origin, direction, end);
    if (thing == MET_NOTHING) {
        return light;
    }
    let o = gi.objects[(thing >> MET_OBJECT) & 7u];
    let place = o.position + rotate(o.rotation, o.origin + surfel_in_top(surfels[thing & MET_SURFEL]) * o.voxel_size);
    return mix(light, beams_along(origin, direction, dot(place - origin, direction)), o.strength);
}
