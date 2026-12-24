// The moisture field (docs/渲染收尾.md 第 3 节): how damp a place is, 0..1. One uniform and one texture serve the material
// mask (weathering.wgsl) and the surface wetness (rain.wgsl); the including pass declares the bindings.
// A scene has it baked over fixed bounds. In a streamed world it is a window that wraps around in the texture
// (MoistureWindow.cs): outside the loaded box only the world's own base value and height ramp are known.

struct Moisture {
    min: vec3f,         // min corner of the baked field; 0 in a streamed world
    present: f32,       // 0 = the scene has none
    inv_size: vec3f,    // 1 / extent of the texture
    windowed: f32,      // 1 = streamed world, the fields below are used
    box_min: vec3f,     // loaded part of the window
    base: f32,          // moisture.base
    box_max: vec3f,
    _pad: f32,
    height: vec4f,      // moisture.height: y0, y1, factor at y0, factor at y1
}

const MOISTURE_FADE: f32 = 8.0;     // m over which the window gives way to the world's own values

fn moisture_sample(m: Moisture, field: texture_3d<f32>, field_sampler: sampler, p: vec3f) -> f32 {
    if (m.present == 0.0) {
        return 0.0;
    }
    let value = textureSampleLevel(field, field_sampler, (p - m.min) * m.inv_size, 0.0).r;
    if (m.windowed == 0.0) {
        return value;
    }
    let ramp = saturate((p.y - m.height.x) / (m.height.y - m.height.x));
    let outside = saturate(m.base * mix(m.height.z, m.height.w, ramp));
    let inside = min(p - m.box_min, m.box_max - p);
    // The outermost texel is filtered with the one from the other end of the window.
    return mix(outside, value, saturate((min(inside.x, min(inside.y, inside.z)) - 1.0) / MOISTURE_FADE));
}
