struct MeshUniforms {
    world_view_proj: mat4x4<f32>,
    world: mat4x4<f32>,
    camera_pos: vec4<f32>,
    base_color: vec4<f32>,
    // x = hasTexture, y = alphaMode (-1 translucent, 0 opaque, 1 alphatest), z = highlightMix, w = enableAnimeLightwarp
    params: vec4<f32>,
    // x = outdoorSunlight2x, y = isWeaponMesh, z = unlitSelfIllum, w = alphaCutoff
    light_params: vec4<f32>,
    // x = isCompiledVmt, y = hasLightwarpTex, z = isSelfIllum, w = isAdditive
    material_flags: vec4<f32>,
    // x = hasBumpMap, y = bumpStrength, z = isWireframeOverlay, w = reserved
    extra_flags: vec4<f32>,
};

@group(0) @binding(0)
var<uniform> u: MeshUniforms;

@group(1) @binding(0)
var albedo_tex: texture_2d<f32>;
@group(1) @binding(1)
var lightwarp_tex: texture_2d<f32>;
@group(1) @binding(2)
var bump_tex: texture_2d<f32>;
@group(1) @binding(3)
var linear_samp: sampler;
@group(1) @binding(4)
var clamp_samp: sampler;

struct VsIn {
    @location(0) pos: vec3<f32>,
    @location(1) normal: vec3<f32>,
    @location(2) uv: vec2<f32>,
};

struct VsOut {
    @builtin(position) pos: vec4<f32>,
    @location(0) world_pos: vec3<f32>,
    @location(1) world_normal: vec3<f32>,
    @location(2) uv: vec2<f32>,
};

@vertex
fn vs_main(in: VsIn) -> VsOut {
    var out: VsOut;
    let wp = u.world * vec4<f32>(in.pos, 1.0);
    out.pos = u.world_view_proj * vec4<f32>(in.pos, 1.0);
    out.world_pos = wp.xyz;
    let world3 = mat3x3<f32>(u.world[0].xyz, u.world[1].xyz, u.world[2].xyz);
    let raw_n = world3 * in.normal;
    let n_len = length(raw_n);
    out.world_normal = select(vec3<f32>(0.0, 0.0, 1.0), raw_n / n_len, n_len > 1e-6);
    // Core AvatarModels uses OpenGL UV (V=0 bottom); wgpu textures are top-down.
    out.uv = vec2<f32>(in.uv.x, 1.0 - in.uv.y);
    return out;
}

fn safe_normalize(v: vec3<f32>, fallback: vec3<f32>) -> vec3<f32> {
    let l = length(v);
    return select(fallback, v / l, l > 1e-6);
}

fn srgb_to_linear(c: vec3<f32>) -> vec3<f32> {
    return pow(clamp(c, vec3<f32>(0.0), vec3<f32>(1.0)), vec3<f32>(2.2));
}

fn linear_to_srgb(c: vec3<f32>) -> vec3<f32> {
    return pow(max(c, vec3<f32>(0.0)), vec3<f32>(1.0 / 2.2));
}

fn apply_albedo_highlight_rolloff(srgb: vec3<f32>) -> vec3<f32> {
    // Exact 1:1 match with VtfWriter::apply_highlight_rolloff_rgba:
    // Preserve darks/midtones (m <= 0.60) untouched; C1-smooth hue-preserving shoulder above 0.60 -> max ~0.765 (195/255).
    let sc = clamp(srgb, vec3<f32>(0.0), vec3<f32>(1.0));
    let m = max(sc.r, max(sc.g, sc.b));
    if m <= 0.60 {
        return sc;
    }
    let x = (m - 0.60) / 0.40;
    let m_out = 0.60 + (0.40 * x) / (1.0 + 1.4242 * x);
    return sc * (m_out / m);
}

fn sample_anime_lightwarp_2x(half_lambert: f32) -> vec3<f32> {
    // Exact 1:1 match with VtfWriter::create_anime_lightwarp_vtf():
    // t <= 0.18 -> RGB(58, 56, 60), smoothstep to RGB(66, 65, 64) at t = 1.0, scaled by Source 2.0x overbright.
    let t = clamp(half_lambert, 0.0, 1.0);
    var s = 0.0;
    if t > 0.18 {
        let u_val = (t - 0.18) / (1.0 - 0.18);
        s = u_val * u_val * (3.0 - 2.0 * u_val);
    }
    let lw_shadow = vec3<f32>(58.0 / 255.0, 56.0 / 255.0, 60.0 / 255.0);
    let lw_lit = vec3<f32>(66.0 / 255.0, 65.0 / 255.0, 64.0 / 255.0);
    return mix(lw_shadow, lw_lit, s) * 2.0;
}

fn sample_material_lightwarp_2x(half_lambert: f32) -> vec3<f32> {
    if u.material_flags.y > 0.5 {
        let lut_uv = vec2<f32>(clamp(half_lambert, 0.0, 1.0), 0.5);
        return textureSampleLevel(lightwarp_tex, clamp_samp, lut_uv, 0.0).rgb * 2.0;
    }
    return sample_anime_lightwarp_2x(half_lambert);
}

fn perturb_normal_with_bump(
    n: vec3<f32>,
    bump_sample: vec3<f32>,
    dp1: vec3<f32>,
    dp2: vec3<f32>,
    duv1: vec2<f32>,
    duv2: vec2<f32>,
    strength: f32,
) -> vec3<f32> {
    var map_n = bump_sample * 2.0 - vec3<f32>(1.0);
    map_n = vec3<f32>(map_n.xy * strength, map_n.z);
    let dp2perp = cross(dp2, n);
    let dp1perp = cross(n, dp1);
    let t_vec = dp2perp * duv1.x + dp1perp * duv2.x;
    let b_vec = dp2perp * duv1.y + dp1perp * duv2.y;
    let max_len = max(dot(t_vec, t_vec), dot(b_vec, b_vec));
    if max_len < 1e-8 {
        return n;
    }
    let inv_max = inverseSqrt(max_len);
    let world_n = (t_vec * inv_max) * map_n.x + (b_vec * inv_max) * map_n.y + n * map_n.z;
    return safe_normalize(world_n, n);
}

fn soft_shoulder_rolloff(lin: vec3<f32>) -> vec3<f32> {
    // Gentle display tone-map preventing harsh display clipping while keeping [0..0.88] linear faithful.
    let knee = 0.88;
    let max_out = 0.99;
    let over = max(lin - vec3<f32>(knee), vec3<f32>(0.0));
    let span = max_out - knee;
    let compressed = vec3<f32>(knee) + span * (over / (over + vec3<f32>(span)));
    return min(lin, vec3<f32>(knee)) + (compressed - vec3<f32>(knee)) * step(vec3<f32>(knee), lin);
}

@fragment
fn fs_main(in: VsOut, @builtin(front_facing) is_front_face: bool) -> @location(0) vec4<f32> {
    // Evaluate texture samples and screen-space derivatives in uniform control flow BEFORE any discard.
    let sampled_albedo = textureSample(albedo_tex, linear_samp, in.uv);
    let sampled_bump = textureSample(bump_tex, linear_samp, in.uv).xyz;
    let dp1 = dpdx(in.world_pos);
    let dp2 = dpdy(in.world_pos);
    let duv1 = dpdx(in.uv);
    let duv2 = dpdy(in.uv);

    if u.extra_flags.z > 0.5 {
        return vec4<f32>(0.31, 0.66, 1.0, 0.85);
    }

    var albedo = u.base_color;
    if u.params.x > 0.5 {
        albedo = vec4<f32>(albedo.rgb * sampled_albedo.rgb, albedo.a * sampled_albedo.a);
    }

    let cutoff = select(0.42, u.light_params.w, u.light_params.w > 0.0005);
    if u.params.y > 0.5 && albedo.a < cutoff {
        discard;
    }

    var n = safe_normalize(in.world_normal, vec3<f32>(0.0, 0.0, 1.0));
    if !is_front_face {
        n = -n;
    }
    if u.extra_flags.x > 0.5 {
        let strength = select(1.0, u.extra_flags.y, u.extra_flags.y > 0.01);
        n = perturb_normal_with_bump(n, sampled_bump, dp1, dp2, duv1, duv2, strength);
    }

    let v = safe_normalize(u.camera_pos.xyz - in.world_pos, vec3<f32>(0.0, -1.0, 0.0));
    // Studio key light from front-upper-left (-Y is character forward, +Z is up).
    let key_dir = normalize(vec3<f32>(-0.34, -0.82, 0.46));
    let fill_dir = normalize(vec3<f32>(0.58, 0.52, 0.62));
    let is_compiled_vmt = u.material_flags.x > 0.5;
    let use_material_lightwarp = select(u.params.w > 0.5, u.material_flags.y > 0.5, is_compiled_vmt);
    let is_self_illum = (u.material_flags.z > 0.5) || (!is_compiled_vmt && u.light_params.z > 0.5);

    // Compiled VMT/VTF textures already have highlight roll-off baked into the VTF and $color2 baked into BaseColor.
    let effective_albedo_srgb = select(
        apply_albedo_highlight_rolloff(albedo.rgb),
        clamp(albedo.rgb, vec3<f32>(0.0), vec3<f32>(1.0)),
        (u.light_params.y > 0.5) || is_compiled_vmt,
    );
    let albedo_lin = srgb_to_linear(effective_albedo_srgb);
    let color2 = select(vec3<f32>(0.94, 0.94, 0.94), vec3<f32>(1.0, 1.0, 1.0), is_compiled_vmt);

    var lit: vec3<f32>;
    if is_self_illum {
        // Pure self-illuminated / UnlitGeneric output (for both characters and weapons).
        lit = effective_albedo_srgb * color2;
    } else if u.light_params.y > 0.5 {
        // Crisp metallic/gunmetal shading for mounted L4D2 weapon meshes, with optional $lightwarptexture.
        let ndl = clamp(dot(n, key_dir), 0.0, 1.0);
        let h = safe_normalize(key_dir + v, key_dir);
        let spec = pow(clamp(dot(n, h), 0.0, 1.0), 28.0) * 0.24;
        let rim = pow(1.0 - clamp(abs(dot(n, v)), 0.0, 1.0), 2.8) * 0.10;
        let fill = max(dot(n, fill_dir), 0.0) * 0.16;
        var diffuse_term = vec3<f32>(0.28 + ndl * 0.62 + fill);
        if u.material_flags.y > 0.5 {
            let half_lambert = dot(n, key_dir) * 0.5 + 0.5;
            let lw_2x = sample_material_lightwarp_2x(half_lambert);
            diffuse_term = vec3<f32>(0.28 + fill) + lw_2x * 0.62;
        }
        let lit_lin = albedo_lin * diffuse_term + vec3<f32>(0.75, 0.82, 0.92) * (spec + rim);
        lit = linear_to_srgb(soft_shoulder_rolloff(lit_lin));
    } else if u.light_params.x > 0.5 {
        // Outdoor strong sunlight simulation matching L4D2 TUMTaRA sunny light_environment.
        let sun_dir = normalize(vec3<f32>(-0.38, -0.78, 0.50));
        let half_lambert = dot(n, sun_dir) * 0.5 + 0.5;
        if use_material_lightwarp {
            let source_lightwarp_2x = sample_material_lightwarp_2x(half_lambert);
            let ambient_cube = mix(
                vec3<f32>(0.76, 0.78, 0.84),
                vec3<f32>(0.86, 0.88, 0.92),
                clamp(n.z * 0.5 + 0.5, 0.0, 1.0),
            );
            let sun_contrib = vec3<f32>(2.00, 1.97, 1.92) * source_lightwarp_2x;
            let h = safe_normalize(sun_dir + v, sun_dir);
            let phong = pow(clamp(dot(n, h), 0.0, 1.0), 5.0) * 0.005;
            let lit_lin = albedo_lin * color2 * (ambient_cube + sun_contrib) + albedo_lin * phong;
            lit = linear_to_srgb(soft_shoulder_rolloff(lit_lin));
        } else {
            let ndl = clamp(dot(n, sun_dir), 0.0, 1.0);
            lit = linear_to_srgb(soft_shoulder_rolloff(albedo_lin * color2 * (0.85 + ndl * 2.0)));
        }
    } else {
        // StudioIndoor: matches L4D2 indoor AmbientCube + gentle key light with per-material $lightwarptexture.
        let half_lambert = dot(n, key_dir) * 0.5 + 0.5;
        var lighting: vec3<f32>;
        if use_material_lightwarp {
            let lightwarp_2x = sample_material_lightwarp_2x(half_lambert);
            let ambient_indoor = mix(
                vec3<f32>(0.56, 0.58, 0.64),
                vec3<f32>(0.64, 0.65, 0.68),
                clamp(n.z * 0.5 + 0.5, 0.0, 1.0),
            );
            let key_indoor = vec3<f32>(1.12, 1.11, 1.10) * lightwarp_2x;
            lighting = ambient_indoor + key_indoor;
        } else {
            lighting = mix(
                vec3<f32>(0.62, 0.64, 0.70),
                vec3<f32>(1.08, 1.07, 1.06),
                half_lambert,
            );
        }

        let fill = max(dot(n, fill_dir), 0.0) * 0.07;
        let rim = pow(1.0 - clamp(abs(dot(n, v)), 0.0, 1.0), 3.8) * 0.025;
        let lit_lin = albedo_lin * color2 * (lighting + vec3<f32>(0.84, 0.90, 0.98) * fill)
            + vec3<f32>(0.55, 0.78, 0.84) * rim;
        lit = linear_to_srgb(soft_shoulder_rolloff(lit_lin));
    }

    if u.params.z > 0.001 {
        lit = mix(lit, vec3<f32>(0.18, 0.83, 0.75), u.params.z * 0.18);
    }

    // Opaque & alpha-test passes write alpha=1.0 so transparent-background VGUI captures stay solid;
    // translucent pass (params.y < -0.5) preserves albedo.a.
    let out_alpha = select(1.0, albedo.a, u.params.y < -0.5);
    return vec4<f32>(clamp(lit, vec3<f32>(0.0), vec3<f32>(1.0)), out_alpha);
}
