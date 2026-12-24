// Real-time probes, step 1: what each ray of the probes in the list hits (VoxelGi.cs). The rays are those of the bake
// (ProbeBaker.BakeProbe) and fixed per probe, so this runs only where geometry changed; new light needs steps 2 to 4 alone.
// job.mode = 1 after a window has moved: only rays that hit nothing go on, from the edge of what the window had before.

// 3 words per probe: rotation of its rays (quaternion, 4 x snorm16), index (NO_PROBE = none here).
@group(0) @binding(7) var<storage, read> probe_list: array<u32>;
@group(0) @binding(10) var<storage, read> far_triangles: array<FarTriangle>;
@group(0) @binding(11) var<storage, read_write> hits: array<u32>;

// Distance to a triangle, from either side; max_distance when the ray misses it.
fn far_distance(f: FarTriangle, origin: vec3f, direction: vec3f, max_distance: f32) -> f32 {
    let p = cross(direction, f.edge2);
    let determinant = dot(f.edge1, p);
    if (determinant == 0.0) {
        return max_distance;
    }
    let offset = origin - f.corner;
    let u = dot(offset, p) / determinant;
    let q = cross(offset, f.edge1);
    let v = dot(direction, q) / determinant;
    let t = dot(f.edge2, q) / determinant;
    if (u < 0.0 || v < 0.0 || u + v > 1.0 || t <= 0.0) {
        return max_distance;
    }
    return min(t, max_distance);
}

// Distance at which a ray from inside the kept box leaves it.
fn leaves_kept(origin: vec3f, direction: vec3f) -> f32 {
    let dir = select(direction, vec3f(1e-7), abs(direction) < vec3f(1e-7));
    let t = max((gi.kept_low - origin) / dir, (gi.kept_high - origin) / dir);
    return max(min(t.x, min(t.y, t.z)) - gi.voxel_size, 0.0);
}

// Rays of one invocation (VoxelGi.RaysPerInvocation): all of a probe one after the other would keep a few cores busy and
// the others idle when a tile has just some hundred probes.
const RAYS = 8u;

@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    let parts = (gi.rays + RAYS - 1u) / RAYS;
    if (id.x >= job.count * parts) {
        return;
    }
    let entry = job.first + id.x / parts;
    let first_ray = id.x % parts * RAYS;
    let rotation = normalize(vec4f(unpack2x16snorm(probe_list[entry * 3u]), unpack2x16snorm(probe_list[entry * 3u + 1u])));
    let index = probe_list[entry * 3u + 2u];
    if (index == NO_PROBE) {
        return;
    }
    let origin = gi.probe_origin + vec3f(probe_cell(index)) * gi.probe_spacing;
    for (var r = first_ray; r < min(first_ray + RAYS, gi.rays); r++) {
        let direction = rotate(rotation, fibonacci(r));
        var start = 0.0;
        if (job.mode == 1u) {
            if (hits[entry * gi.rays + r] != HIT_NOTHING) {
                continue;
            }
            start = leaves_kept(origin, direction);
        }
        let hit = voxel_trace(origin, direction, start, 1e5, false);
        var result = HIT_NOTHING;
        if (hit.surfel != NO_SURFEL) {
            result = select(HIT_BACK, hit.surfel, hit.front);
        }
        var closest = hit.distance;
        for (var i = 0u; i < gi.far_count; i++) {
            let at = far_distance(far_triangles[i], origin, direction, closest);
            if (at < closest) {
                closest = at;
                result = HIT_FAR + i;
            }
        }
        hits[entry * gi.rays + r] = result;
    }
}
