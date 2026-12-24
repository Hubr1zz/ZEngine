// Grass sheet step 1 (GrassSheetFieldPass): the grass's signed answer to the wind over the covered area, 256 x 256 (the
// spring convolution is the expensive part; the sheet interpolates it). sheet_common.wgsl is prepended.

@group(0) @binding(0) var<uniform> sheet: GrassSheet;
@group(0) @binding(1) var wind_out: texture_storage_2d<r32float, write>;

@compute @workgroup_size(8, 8)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    let xz = sheet.field.xy + (vec2f(id.xy) + 0.5) * (sheet.field.w * f32(sheet.resolution) / f32(textureDimensions(wind_out).x));
    var value: f32;
    if (sheet.p.rebound_frequency > 0.0) {
        value = spring_response(xz, sheet.time);
    } else {
        value = wind_force(xz, sheet.time);
    }
    textureStore(wind_out, id.xy, vec4f(value, 0.0, 0.0, 0.0));
}
