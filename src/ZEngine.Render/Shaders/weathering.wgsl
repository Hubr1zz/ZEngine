// Layer 2 material mask (Weathering.cs, 预研规划 第 5 节"场景旧化与装扮的核心能力"): per-pixel secondary-row weights from
// the world normal, the moisture field (moisture.wgsl, prepended) and world-space value noise. Three
// candidates, each with two flat plateaus (palette style, no smooth gradients): moss on up-facing wet surfaces, vertical
// streaks (rust) on walls where wet, dust on up-facing dry surfaces, grime in crevices (vertex _CAVITY, baked by the
// greybox script, or the texture's fine AO). The geometry pass keeps the strongest of these and
// the material's own secondary row. Weight 0 = no secondary row (the lighting pass then uses the probe bounce row).

struct Weathering {
    rows: vec4u,              // moss row, streak row, dust row, enabled
    moss: vec4f,              // up0, up1, moisture threshold, breakup
    streak: vec4f,            // threshold, breakup (moisture shift), cell width, cell length (m)
    dust: vec4f,              // threshold, breakup, noise scale (m); w = moss noise scale (m)
    grime: vec4f,             // threshold, breakup, texture AO weight, noise scale (m)
    grime_row: vec4u,         // x = grime row
}

fn weather_hash(p: vec3i) -> f32 {
    var h = u32(p.x) * 73856093u ^ u32(p.y) * 19349663u ^ u32(p.z) * 83492791u;
    h = (h ^ (h >> 16u)) * 0x45d9f3bu;
    h = (h ^ (h >> 16u)) * 0x45d9f3bu;
    return f32(h ^ (h >> 16u)) / 4294967295.0;
}

// Trilinear value noise, 0..1.
fn weather_noise(p: vec3f) -> f32 {
    let i = vec3i(floor(p));
    let f = fract(p);
    let s = f * f * (3.0 - 2.0 * f);
    let x00 = mix(weather_hash(i), weather_hash(i + vec3i(1, 0, 0)), s.x);
    let x10 = mix(weather_hash(i + vec3i(0, 1, 0)), weather_hash(i + vec3i(1, 1, 0)), s.x);
    let x01 = mix(weather_hash(i + vec3i(0, 0, 1)), weather_hash(i + vec3i(1, 0, 1)), s.x);
    let x11 = mix(weather_hash(i + vec3i(0, 1, 1)), weather_hash(i + vec3i(1, 1, 1)), s.x);
    return mix(mix(x00, x10, s.y), mix(x01, x11, s.y), s.z);
}

fn weather_fbm(p: vec3f) -> f32 {
    return 0.65 * weather_noise(p) + 0.35 * weather_noise(p * 2.7 + vec3f(5.2, 1.3, 7.9));
}

// Two plateaus: low weight from the threshold, high weight 0.14 above it (narrow ramps; TAA resolves the edges).
fn weather_plateaus(x: f32, threshold: f32, low: f32, high: f32) -> f32 {
    return low * smoothstep(threshold, threshold + 0.04, x) + (high - low) * smoothstep(threshold + 0.14, threshold + 0.18, x);
}

// (row, weight) after the layer 2 mask; amounts = material weather (moss, streak, dust, grime), cavity = vertex _CAVITY,
// texture_ao = the material's occlusion texture sample (1 = open).
fn weather_secondary(w: Weathering, field: Moisture, moisture_tex: texture_3d<f32>, moisture_sampler: sampler, world: vec3f, n: vec3f, amounts: vec4f, cavity: f32, texture_ao: f32, row: u32, weight: f32) -> vec2f {
    var best = vec2f(f32(row), weight);
    if (w.rows.w == 0u || all(amounts <= vec4f(0.0))) {
        return best;
    }
    let moisture = moisture_sample(field, moisture_tex, moisture_sampler, world);
    let up = smoothstep(w.moss.x, w.moss.y, n.y);

    let moss_x = moisture + (weather_fbm(world / w.dust.w) - 0.5) * 2.0 * w.moss.w;
    let moss = amounts.x * up * weather_plateaus(moss_x, w.moss.z, 0.55, 0.9);
    if (moss > best.y) {
        best = vec2f(f32(w.rows.x), moss);
    }

    let vertical = 1.0 - smoothstep(0.35, 0.65, abs(n.y));
    let cell = vec3f(world.x / w.streak.z, world.y / w.streak.w, world.z / w.streak.z);
    let streak_x = weather_noise(cell) + (moisture - 0.5) * w.streak.y;
    let streak = amounts.y * vertical * weather_plateaus(streak_x, w.streak.x, 0.5, 0.85);
    if (streak > best.y) {
        best = vec2f(f32(w.rows.y), streak);
    }

    let dust_x = (1.0 - moisture) + (weather_fbm(world / w.dust.z + vec3f(17.0)) - 0.5) * 2.0 * w.dust.y;
    let dust = amounts.z * up * weather_plateaus(dust_x, w.dust.x, 0.45, 0.7);
    if (dust > best.y) {
        best = vec2f(f32(w.rows.z), dust);
    }

    let crevice = max(cavity, (1.0 - texture_ao) * w.grime.z);
    let grime_x = crevice + (weather_noise(world / w.grime.w + vec3f(31.0)) - 0.5) * 2.0 * w.grime.y;
    let grime = amounts.w * weather_plateaus(grime_x, w.grime.x, 0.5, 0.85);
    if (grime > best.y) {
        best = vec2f(f32(w.grime_row.x), grime);
    }
    return best;
}
