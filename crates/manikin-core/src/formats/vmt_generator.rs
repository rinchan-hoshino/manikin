//! Source Engine Valve Material Type (`.vmt`) and L4D2 `addoninfo.txt` generator.

use crate::models::RetargetOptions;
use once_cell::sync::Lazy;
use regex::Regex;
use std::collections::HashMap;
use std::fs;
use std::io;
use std::path::Path;

static TRAILING_SURVIVOR_SUFFIX_RE: Lazy<Regex> = Lazy::new(|| {
    Regex::new(
        r"(?i)\s*[\(\u{FF08}]\s*(?:Zoey|Rochelle|Nick|Ellis|Coach|Bill|Francis|Louis|teenangst|producer|gambler|mechanic|namvet|biker|manager)\s*[\)\u{FF09}]\s*$",
    )
    .expect("valid trailing survivor regex")
});

/// Formats a float with up to `max_decimals` fractional digits, stripping trailing zeros
/// (equivalent to C# `ToString("0.###", CultureInfo.InvariantCulture)`).
pub(crate) fn format_trimmed_float(val: f32, max_decimals: usize) -> String {
    let s = format!("{val:.max_decimals$}");
    if let Some(dot) = s.find('.') {
        let trimmed = s.trim_end_matches('0').trim_end_matches('.');
        if trimmed == "-0" || trimmed.is_empty() {
            "0".to_owned()
        } else {
            let _ = dot;
            trimmed.to_owned()
        }
    } else if s == "-0" {
        "0".to_owned()
    } else {
        s
    }
}

/// Parameters controlling anime character `VertexLitGeneric` `.vmt` generation.
#[derive(Debug, Clone, Copy)]
pub struct AnimeVmtParams {
    pub enable_alpha_test: bool,
    pub enable_anime_lightwarp: bool,
    pub translucent_alpha: Option<f32>,
    pub force_translucent: bool,
    pub unlit_self_illum: bool,
    pub alpha_test_reference: f32,
    pub enable_no_cull: bool,
    pub allow_alpha_to_coverage: bool,
}

impl Default for AnimeVmtParams {
    fn default() -> Self {
        Self {
            enable_alpha_test: false,
            enable_anime_lightwarp: true,
            translucent_alpha: None,
            force_translucent: false,
            unlit_self_illum: false,
            alpha_test_reference: 0.4,
            enable_no_cull: true,
            allow_alpha_to_coverage: true,
        }
    }
}

pub struct VmtGenerator;

impl VmtGenerator {
    /// Generates an anime character `.vmt`.
    ///
    /// Always emits `VertexLitGeneric` (never `UnlitGeneric`) so 3D character/arm models respect
    /// L4D2 HDR auto-exposure and flashlights without blooming nuclear white.
    /// When `unlit_self_illum` is true, pairs `VertexLitGeneric` with `lightwarp_flat`;
    /// otherwise optionally pairs with `lightwarp_anime`.
    /// Uses `$alphatest 1` for cutout alpha (hair/lace), or `$translucent 1` + `$alpha` for genuine
    /// semi-transparent glass/lenses.
    pub fn generate_anime_character_vmt(
        material_sub_dir: &str,
        texture_name: &str,
        params: AnimeVmtParams,
    ) -> String {
        let prefix = material_sub_dir.trim_matches('/').replace('\\', "/");
        let mut out = String::with_capacity(512);

        out.push_str("\"VertexLitGeneric\"\n");
        out.push_str("{\n");
        out.push_str(&format!("    \"$basetexture\" \"{prefix}/{texture_name}\"\n"));
        out.push_str("    \"$color2\" \"[0.94 0.94 0.94]\"\n");
        if params.unlit_self_illum {
            out.push_str(&format!("    \"$lightwarptexture\" \"{prefix}/lightwarp_flat\"\n"));
        } else if params.enable_anime_lightwarp {
            out.push_str(&format!("    \"$lightwarptexture\" \"{prefix}/lightwarp_anime\"\n"));
        }
        out.push_str("    \"$halflambert\" \"1\"\n");
        if params.enable_no_cull {
            out.push_str("    \"$nocull\" \"1\"\n");
        }
        out.push_str("    \"$nodecal\" \"1\"\n");
        out.push_str("    \"$ambientocclusion\" \"0\"\n");

        let is_translucent = params.force_translucent
            || matches!(params.translucent_alpha, Some(a) if (0.0..0.98).contains(&a));

        if !is_translucent {
            // Route opaque and $alphatest character materials through Source Engine's phong_ps20b/ps30
            // shader path so dynamic flashlights sample $lightwarptexture and $halflambert.
            out.push_str(&format!("    \"$bumpmap\" \"{prefix}/flat_normal\"\n"));
            out.push_str("    \"$phong\" \"1\"\n");
            out.push_str("    \"$phongboost\" \"0.005\"\n");
            out.push_str("    \"$phongalbedotint\" \"1\"\n");
            out.push_str("    \"$phongexponent\" \"5\"\n");
            out.push_str("    \"$phongfresnelranges\" \"[0 0.5 1]\"\n");
        }

        if is_translucent {
            out.push_str("    \"$translucent\" \"1\"\n");
            if let Some(a) = params.translucent_alpha {
                if (0.0..0.98).contains(&a) {
                    let effective = a.clamp(0.0, 1.0);
                    out.push_str(&format!(
                        "    \"$alpha\" \"{}\"\n",
                        format_trimmed_float(effective, 3)
                    ));
                }
            }
        } else if params.enable_alpha_test {
            let cutoff = if params.alpha_test_reference.is_finite() {
                params.alpha_test_reference.clamp(0.005, 0.98)
            } else {
                0.4
            };
            out.push_str("    \"$alphatest\" \"1\"\n");
            out.push_str(&format!(
                "    \"$alphatestreference\" \"{}\"\n",
                format_trimmed_float(cutoff, 3)
            ));
            if params.allow_alpha_to_coverage {
                out.push_str("    \"$allowalphatocoverage\" \"1\"\n");
            }
        }
        out.push_str("}\n");
        out
    }

    /// Generates the inverted-hull outline `.vmt` (`outline_hull`).
    pub fn generate_outline_vmt(material_sub_dir: &str) -> String {
        let prefix = material_sub_dir.trim_matches('/').replace('\\', "/");
        let mut out = String::with_capacity(256);
        out.push_str("\"VertexLitGeneric\"\n");
        out.push_str("{\n");
        out.push_str(&format!("    \"$basetexture\" \"{prefix}/outline_hull\"\n"));
        out.push_str(&format!("    \"$lightwarptexture\" \"{prefix}/lightwarp_flat\"\n"));
        out.push_str("    \"$halflambert\" \"1\"\n");
        out.push_str("    \"$nodecal\" \"1\"\n");
        out.push_str("    \"$ambientocclusion\" \"0\"\n");
        out.push_str("}\n");
        out
    }

    /// Emits independent `.vmt` files for automatically chunked submesh materials
    /// (e.g. `jacket_chunk2.vmt`) reusing the exact VMT text of the base material so drawcalls
    /// split into safe Source DX9 index buffers with zero texture duplication.
    pub fn write_derived_material_vmts<S1, S2: std::hash::BuildHasher>(
        material_output_dir: &Path,
        derived_material_aliases: &HashMap<String, String, S1>,
        base_material_vmts: &HashMap<String, String, S2>,
    ) -> io::Result<usize> {
        if derived_material_aliases.is_empty() {
            return Ok(0);
        }

        fs::create_dir_all(material_output_dir)?;
        let mut written = 0usize;
        for (derived_name, base_name) in derived_material_aliases {
            if derived_name.trim().is_empty() || base_name.trim().is_empty() {
                continue;
            }
            let vmt_text = base_material_vmts.get(base_name).or_else(|| {
                base_material_vmts
                    .iter()
                    .find(|(k, _)| k.eq_ignore_ascii_case(base_name))
                    .map(|(_, v)| v)
            });
            let Some(vmt_text) = vmt_text else {
                continue;
            };
            if vmt_text.is_empty() {
                continue;
            }
            fs::write(
                material_output_dir.join(format!("{derived_name}.vmt")),
                vmt_text.as_bytes(),
            )?;
            written += 1;
        }
        Ok(written)
    }

    /// Generates an `UnlitGeneric` VGUI HUD `.vmt` for survivor icons/portraits.
    pub fn generate_vgui_vmt(vgui_texture_path: &str) -> String {
        let normalized = vgui_texture_path.trim_matches('/').replace('\\', "/");
        let mut out = String::with_capacity(256);
        out.push_str("\"UnlitGeneric\"\n");
        out.push_str("{\n");
        out.push_str(&format!("    \"$basetexture\" \"{normalized}\"\n"));
        out.push_str("    \"$translucent\" \"1\"\n");
        out.push_str("    \"$vertexalpha\" \"1\"\n");
        out.push_str("    \"$vertexcolor\" \"1\"\n");
        out.push_str("    \"$nolod\" \"1\"\n");
        out.push_str("    \"$ignorez\" \"1\"\n");
        out.push_str("}\n");
        out
    }

    /// Formats an add-on title as `<Title> (<Survivor>)`, stripping any existing trailing
    /// single-survivor suffix (such as `(Zoey)` or `（Nick）`).
    pub fn format_survivor_addon_title(
        base_title: Option<&str>,
        avatar_name: &str,
        survivor_display_name: &str,
    ) -> String {
        let fallback = if avatar_name.trim().is_empty() {
            "VRChat Avatar"
        } else {
            avatar_name.trim()
        };
        let raw = match base_title {
            Some(t) if !t.trim().is_empty() => t.trim(),
            _ => fallback,
        };

        let mut cleaned = raw.to_owned();
        while TRAILING_SURVIVOR_SUFFIX_RE.is_match(&cleaned) {
            cleaned = TRAILING_SURVIVOR_SUFFIX_RE
                .replace(&cleaned, "")
                .trim()
                .to_owned();
        }
        if cleaned.trim().is_empty() {
            cleaned = fallback.to_owned();
        }

        let survivor = if survivor_display_name.trim().is_empty() {
            "Survivor"
        } else {
            survivor_display_name.trim()
        };
        format!("{cleaned} ({survivor})")
    }

    /// Generates L4D2 `addoninfo.txt` content for VPK root.
    pub fn generate_addon_info(
        options: &RetargetOptions,
        avatar_name: &str,
        survivor_display_name: &str,
    ) -> String {
        let title = Self::format_survivor_addon_title(
            if options.addon_title.is_empty() {
                None
            } else {
                Some(&options.addon_title)
            },
            avatar_name,
            survivor_display_name,
        );

        let escape = |s: &str| s.replace('"', "'").replace('\r', "").replace('\n', " ");

        let mut out = String::with_capacity(512);
        out.push_str("\"AddonInfo\"\n");
        out.push_str("{\n");
        out.push_str("    addonSteamAppID         550\n");
        out.push_str(&format!("    addontitle              \"{}\"\n", escape(&title)));
        out.push_str("    addonversion            1.0\n");
        out.push_str(&format!(
            "    addonauthor             \"{}\"\n",
            escape(&options.addon_author)
        ));
        out.push_str(&format!(
            "    addonDescription        \"{}\"\n",
            escape(&options.addon_description)
        ));
        out.push_str("    addonContent_Survivor   1\n");
        out.push_str("}\n");
        out
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn anime_vmt_opaque_emits_phong_lightwarp_and_flat_normal() {
        let vmt = VmtGenerator::generate_anime_character_vmt(
            "models/survivors/k_lab/",
            "body_tex",
            AnimeVmtParams::default(),
        );
        assert!(vmt.contains("\"VertexLitGeneric\""));
        assert!(vmt.contains("\"$basetexture\" \"models/survivors/k_lab/body_tex\""));
        assert!(vmt.contains("\"$lightwarptexture\" \"models/survivors/k_lab/lightwarp_anime\""));
        assert!(vmt.contains("\"$bumpmap\" \"models/survivors/k_lab/flat_normal\""));
        assert!(vmt.contains("\"$phong\" \"1\""));
        assert!(vmt.contains("\"$nocull\" \"1\""));
        assert!(!vmt.contains("\"$alphatest\""));
        assert!(!vmt.contains("\"$translucent\""));
    }

    #[test]
    fn anime_vmt_cutout_and_translucent_and_unlit_modes() {
        let cutout = VmtGenerator::generate_anime_character_vmt(
            "models/test",
            "hair",
            AnimeVmtParams {
                enable_alpha_test: true,
                alpha_test_reference: 0.45,
                unlit_self_illum: true,
                enable_no_cull: false,
                ..Default::default()
            },
        );
        assert!(cutout.contains("\"$lightwarptexture\" \"models/test/lightwarp_flat\""));
        assert!(cutout.contains("\"$alphatest\" \"1\""));
        assert!(cutout.contains("\"$alphatestreference\" \"0.45\""));
        assert!(cutout.contains("\"$allowalphatocoverage\" \"1\""));
        assert!(!cutout.contains("\"$nocull\""));

        let glass = VmtGenerator::generate_anime_character_vmt(
            "models/test",
            "lens",
            AnimeVmtParams {
                translucent_alpha: Some(0.35),
                ..Default::default()
            },
        );
        assert!(glass.contains("\"$translucent\" \"1\""));
        assert!(glass.contains("\"$alpha\" \"0.35\""));
        assert!(!glass.contains("\"$phong\""));
    }

    #[test]
    fn vgui_and_outline_vmt_and_addon_info() {
        let vgui = VmtGenerator::generate_vgui_vmt("/vgui/s_panel_teenangst");
        assert!(vgui.contains("\"UnlitGeneric\""));
        assert!(vgui.contains("\"$basetexture\" \"vgui/s_panel_teenangst\""));
        assert!(vgui.contains("\"$ignorez\" \"1\""));

        let outline = VmtGenerator::generate_outline_vmt("models/char");
        assert!(outline.contains("\"$basetexture\" \"models/char/outline_hull\""));
        assert!(outline.contains("\"$lightwarptexture\" \"models/char/lightwarp_flat\""));

        assert_eq!(
            VmtGenerator::format_survivor_addon_title(Some("Rin（Nick） (Zoey)"), "Fallback", "Ellis"),
            "Rin (Ellis)"
        );

        let mut opts = RetargetOptions::default();
        opts.addon_title = "Kagamine Rin (Zoey)".to_owned();
        let info = VmtGenerator::generate_addon_info(&opts, "Rin", "Rochelle");
        assert!(info.contains("addonSteamAppID         550"));
        assert!(info.contains("addontitle              \"Kagamine Rin (Rochelle)\""));
        assert!(info.contains("addonContent_Survivor   1"));
    }
}
