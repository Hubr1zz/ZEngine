// Shadow pass: depth only (no fragment stage). Indirect mesh draws into one layer of shadow.cascades or shadow.local;
// view_proj comes from a 256-byte slot selected by dynamic offset. The instance slot comes from the view's visible list
// (instance-step vertex buffer, location 6). Instance is declared in common.wgsl.

@group(0) @binding(0) var<uniform> view_proj: mat4x4f;
@group(0) @binding(1) var<storage, read> instances: array<Instance>;

@vertex
fn vs_main(@location(0) position: vec3f, @location(6) slot: u32) -> @builtin(position) vec4f {
    return view_proj * vec4f(instance_point(instances[slot], position), 1.0);
}
