// Grass sheet: one blade as sheet_generate.wgsl writes it and sheet_draw.wgsl reads it (GrassSheetResources.BladeStride).

struct Blade {
    root: vec3f,
    length: f32,       // m
    bend: vec2f,       // direction of the bend (xz), its length = angle (rad)
    half_width: f32,   // m
    random: f32,       // 0..1, + 1 for a gold blade
    shade0: vec4f,     // RootShade tone, shadow, back, lit
    interior_patch: u32,   // RootShade interior, patch_level (unorm16 each)
    path: f32,
    canopy_y: f32,
    relief: f32,
}
