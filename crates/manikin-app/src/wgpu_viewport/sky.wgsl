struct SkyUniforms {
    top_color: vec4<f32>,
    bottom_color: vec4<f32>,
};

@group(0) @binding(0)
var<uniform> u: SkyUniforms;

struct VsOut {
    @builtin(position) pos: vec4<f32>,
    @location(0) uv: vec2<f32>,
};

@vertex
fn vs_main(@builtin(vertex_index) vertex_id: u32) -> VsOut {
    var out: VsOut;
    let uv = vec2<f32>(f32((vertex_id << 1u) & 2u), f32(vertex_id & 2u));
    out.pos = vec4<f32>(uv * vec2<f32>(2.0, -2.0) + vec2<f32>(-1.0, 1.0), 1.0, 1.0);
    out.uv = uv;
    return out;
}

@fragment
fn fs_main(in: VsOut) -> @location(0) vec4<f32> {
    return mix(u.top_color, u.bottom_color, clamp(in.uv.y, 0.0, 1.0));
}
