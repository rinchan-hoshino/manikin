//! Full official L4D2 weapon/prop catalog auto-enumeration and arbitrary third-party `.vpk` /
//! loose `.mdl` weapon & prop loader with complete `.vmt`/`.vtf` [`WeaponMaterialSlot`] metadata
//! and `$BoneMerge` coverage diagnostics.

use std::collections::{BTreeMap, HashSet};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Arc;

use glam::Vec4;

use crate::diagnostics::SteamLocator;
use crate::models::{MaterialAlphaMode, MaterialCullMode, SmdBone};

use super::animation_catalog::SourceRecommendedWeapon;
use super::compiled_eval::{BoneMergeDiagnostics, CompiledMdlSequenceRouter};
use super::mdl_reader::SourceMdlArchive;
use super::pose_library::SourceWeaponMesh;
use super::vmt_parser::SourceVmtMaterial;
use super::vpk_loader::{PreviewMaterial, PreviewSubMesh};
use super::vpk_reader::SourceVpkReader;
use super::weapon_loader::SourceWeaponMeshLoader;
use super::SourceEngineError;

/// Structured weapon/prop category covering all official L4D2 and third-party Workshop items.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Default)]
#[repr(u8)]
pub enum WeaponCategory {
    #[default]
    Rifle = 0,
    Smg = 1,
    Shotgun = 2,
    Sniper = 3,
    Pistol = 4,
    Melee = 5,
    Throwable = 6,
    MedicalItem = 7,
    WorldProp = 8,
}

impl WeaponCategory {
    pub const ALL: [WeaponCategory; 9] = [
        Self::Rifle,
        Self::Smg,
        Self::Shotgun,
        Self::Sniper,
        Self::Pistol,
        Self::Melee,
        Self::Throwable,
        Self::MedicalItem,
        Self::WorldProp,
    ];

    #[inline]
    pub const fn key(self) -> &'static str {
        match self {
            Self::Rifle => "rifle",
            Self::Smg => "smg",
            Self::Shotgun => "shotgun",
            Self::Sniper => "sniper",
            Self::Pistol => "pistol",
            Self::Melee => "melee",
            Self::Throwable => "throwable",
            Self::MedicalItem => "medical_item",
            Self::WorldProp => "world_prop",
        }
    }
}

/// Origin of a weapon/prop asset (official L4D2 VPK, third-party Workshop `.vpk`, or loose `.mdl`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum WeaponSource {
    OfficialL4d2Vpk {
        vpk_path: Option<PathBuf>,
        relative_mdl_path: String,
    },
    ThirdPartyVpk {
        vpk_path: PathBuf,
        relative_mdl_path: String,
    },
    LooseMdl {
        mdl_path: PathBuf,
    },
}

/// Single enumerated weapon or prop entry in [`WeaponCatalog`].
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct WeaponCatalogEntry {
    pub id: String,
    pub display_name: String,
    pub category: WeaponCategory,
    pub is_viewmodel_1p: bool,
    pub world_mdl_path: Option<String>,
    pub viewmodel_mdl_path: Option<String>,
    pub source: WeaponSource,
}

impl WeaponCatalogEntry {
    /// Returns the preferred relative `.mdl` path for the requested perspective (`1P` vs `3P`).
    pub fn preferred_mdl_path(&self, prefer_viewmodel_1p: bool) -> Option<&str> {
        if prefer_viewmodel_1p {
            self.viewmodel_mdl_path
                .as_deref()
                .or(self.world_mdl_path.as_deref())
        } else {
            self.world_mdl_path
                .as_deref()
                .or(self.viewmodel_mdl_path.as_deref())
        }
    }
}

/// Structured material slot for a weapon or prop submesh, preserving exact `.vmt` parameters
/// (`$basetexture`, `$alphatest`, `$translucent`, `$nocull`, `$alphatestreference`, `$additive`,
/// `$selfillum`, `$color2`) and decoded `RGBA8888` texture bytes for `wgpu` rendering.
#[derive(Debug, Clone)]
pub struct WeaponMaterialSlot {
    pub slot_index: i32,
    pub material_name: String,
    pub vmt_path: Option<String>,
    pub base_texture_path: Option<String>,
    pub alpha_test: bool,
    pub alpha_test_reference: f32,
    pub translucent: bool,
    pub no_cull: bool,
    pub additive: bool,
    pub self_illum: bool,
    pub base_color: Vec4,
    pub cull_mode: MaterialCullMode,
    pub alpha_mode: MaterialAlphaMode,
    pub decoded_rgba: Option<Vec<u8>>,
    pub texture_width: usize,
    pub texture_height: usize,
    pub bump_map_path: Option<String>,
    pub lightwarp_path: Option<String>,
    pub lightwarp_rgba: Option<Vec<u8>>,
    pub lightwarp_width: usize,
    pub lightwarp_height: usize,
    pub source_vmt: Option<SourceVmtMaterial>,
}

impl WeaponMaterialSlot {
    /// Builds a [`WeaponMaterialSlot`] losslessly from a decoded [`PreviewMaterial`].
    pub fn from_preview_material(pm: &PreviewMaterial, vmt_path: Option<String>) -> Self {
        let (base_texture_path, alpha_test, alpha_test_reference, translucent, no_cull, additive, self_illum) =
            if let Some(ref vmt) = pm.source_vmt {
                (
                    vmt.base_texture.clone(),
                    vmt.alpha_test,
                    vmt.alpha_test_reference,
                    vmt.translucent,
                    vmt.no_cull,
                    vmt.additive,
                    vmt.self_illum,
                )
            } else {
                (
                    None,
                    pm.force_alpha_test || pm.alpha_mode == MaterialAlphaMode::Cutout,
                    pm.alpha_cutoff,
                    pm.alpha_mode == MaterialAlphaMode::Translucent,
                    pm.cull_mode == MaterialCullMode::Off,
                    pm.is_additive,
                    pm.is_self_illum,
                )
            };

        Self {
            slot_index: pm.index,
            material_name: pm.name.clone(),
            vmt_path,
            base_texture_path,
            alpha_test,
            alpha_test_reference,
            translucent,
            no_cull,
            additive,
            self_illum,
            base_color: pm.base_color,
            cull_mode: pm.cull_mode,
            alpha_mode: pm.alpha_mode,
            decoded_rgba: pm.decoded_rgba_bytes.clone(),
            texture_width: pm.texture_width,
            texture_height: pm.texture_height,
            bump_map_path: pm.bump_map_texture_path.clone(),
            lightwarp_path: pm.lightwarp_texture_path.clone(),
            lightwarp_rgba: pm.lightwarp_rgba_bytes.clone(),
            lightwarp_width: pm.lightwarp_width,
            lightwarp_height: pm.lightwarp_height,
            source_vmt: pm.source_vmt.clone(),
        }
    }

    /// Returns `true` when decoded RGBA8888 pixels are available for GPU upload.
    #[inline]
    pub fn has_decoded_texture(&self) -> bool {
        self.decoded_rgba.is_some() && self.texture_width > 0 && self.texture_height > 0
    }
}

/// Complete loaded weapon or prop bundle ready for 3P attachment or 1P `$BoneMerge` rendering.
#[derive(Debug, Clone)]
pub struct LoadedWeaponPropBundle {
    pub entry: WeaponCatalogEntry,
    pub mesh: SourceWeaponMesh,
    pub sub_meshes: Vec<PreviewSubMesh>,
    pub material_slots: Vec<WeaponMaterialSlot>,
    pub mdl_archive: Arc<SourceMdlArchive>,
    pub bonemerge_diagnostics: Option<BoneMergeDiagnostics>,
    pub warnings: Vec<String>,
}

/// Complete catalog of official L4D2 weapons/props plus registered third-party `.vpk`/`.mdl` items.
#[derive(Debug, Clone, Default)]
pub struct WeaponCatalog {
    pub entries: Vec<WeaponCatalogEntry>,
    pub scanned_vpks: Vec<PathBuf>,
}

impl WeaponCatalog {
    pub fn new() -> Self {
        Self::default()
    }

    #[inline]
    pub fn len(&self) -> usize {
        self.entries.len()
    }

    #[inline]
    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }

    /// Scans local L4D2 `pak01_dir.vpk` (plus `left4dead2_dlc1/2/3` and `update` VPKs and loose
    /// `models/w_models/weapons/` & `models/v_models/` directories if present) and enumerates all
    /// official weapons, melee items, throwables, medical items, and world props.
    pub fn scan_l4d2_official(l4d2_dir: Option<&Path>) -> Self {
        let resolved_root = l4d2_dir
            .filter(|p| !p.as_os_str().is_empty() && p.exists())
            .map(Path::to_path_buf)
            .or_else(|| {
                let env = SteamLocator::locate(None, None);
                env.l4d2_root_path.map(PathBuf::from).filter(|p| p.is_dir())
            });

        let Some(root) = resolved_root else {
            return Self::default();
        };

        let vpk_candidates = [
            root.join("update").join("pak01_dir.vpk"),
            root.join("left4dead2_dlc3").join("pak01_dir.vpk"),
            root.join("left4dead2_dlc2").join("pak01_dir.vpk"),
            root.join("left4dead2_dlc1").join("pak01_dir.vpk"),
            root.join("left4dead2").join("pak01_dir.vpk"),
            root.join("pak01_dir.vpk"),
        ];

        let mut scanned_vpks = Vec::new();
        let mut discovered: Vec<(Option<PathBuf>, String)> = Vec::new();
        let mut seen_paths: HashSet<String> = HashSet::new();

        for vpk_path in vpk_candidates {
            if !vpk_path.is_file() {
                continue;
            }
            let entries = SourceVpkReader::list_entries_with_extension(&vpk_path, ".mdl");
            if entries.is_empty() {
                continue;
            }
            scanned_vpks.push(vpk_path.clone());
            for rel in entries {
                let lower = rel.to_ascii_lowercase();
                if is_official_weapon_or_prop_mdl(&lower) && seen_paths.insert(lower) {
                    discovered.push((Some(vpk_path.clone()), rel));
                }
            }
        }

        // Also scan loose files under root/models/w_models/weapons and root/models/v_models
        for sub in [
            "left4dead2/models/w_models/weapons",
            "left4dead2/models/v_models",
            "models/w_models/weapons",
            "models/v_models",
        ] {
            let dir = root.join(sub);
            if !dir.is_dir() {
                continue;
            }
            for abs_path in collect_mdl_files_recursive(&dir) {
                let rel = abs_path
                    .strip_prefix(&root)
                    .unwrap_or(&abs_path)
                    .to_string_lossy()
                    .replace('\\', "/");
                let rel_trimmed = rel
                    .strip_prefix("left4dead2/")
                    .unwrap_or(&rel)
                    .to_owned();
                let lower = rel_trimmed.to_ascii_lowercase();
                if is_official_weapon_or_prop_mdl(&lower) && seen_paths.insert(lower) {
                    discovered.push((None, rel_trimmed));
                }
            }
        }

        let entries = build_catalog_entries_from_paths(discovered);
        Self {
            entries,
            scanned_vpks,
        }
    }

    /// Scans any third-party Workshop `.vpk` archive and returns all discovered weapon/prop `.mdl`
    /// entries classified into [`WeaponCategory`].
    pub fn scan_third_party_vpk(
        vpk_path: &Path,
    ) -> Result<Vec<WeaponCatalogEntry>, SourceEngineError> {
        if !vpk_path.is_file() {
            return Err(SourceEngineError::NotFound(format!(
                "Third-party VPK not found: '{}'",
                vpk_path.display()
            )));
        }

        let mdl_entries = SourceVpkReader::list_entries_with_extension(vpk_path, ".mdl");
        if mdl_entries.is_empty() {
            return Err(SourceEngineError::InvalidData(format!(
                "No .mdl files found inside third-party VPK '{}'",
                vpk_path.display()
            )));
        }

        let vpk_stem = vpk_path
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("workshop")
            .to_ascii_lowercase();

        let mut results = Vec::new();
        for rel in mdl_entries {
            let lower = rel.to_ascii_lowercase();
            if is_non_weapon_fragment(&lower) {
                continue;
            }
            let is_1p = lower.contains("/v_models/")
                || Path::new(&lower)
                    .file_name()
                    .and_then(|n| n.to_str())
                    .is_some_and(|n| n.starts_with("v_"));
            let stem = Path::new(&rel)
                .file_stem()
                .and_then(|s| s.to_str())
                .unwrap_or("weapon");
            let category = classify_weapon_mdl_path(&lower);
            let id = format!("vpk:{vpk_stem}:{}", stem.to_ascii_lowercase());
            let display_name = format_display_name(stem);

            results.push(WeaponCatalogEntry {
                id,
                display_name,
                category,
                is_viewmodel_1p: is_1p,
                world_mdl_path: (!is_1p).then(|| rel.clone()),
                viewmodel_mdl_path: is_1p.then(|| rel.clone()),
                source: WeaponSource::ThirdPartyVpk {
                    vpk_path: vpk_path.to_path_buf(),
                    relative_mdl_path: rel,
                },
            });
        }

        results.sort_by(|a, b| {
            a.category
                .cmp(&b.category)
                .then_with(|| a.display_name.cmp(&b.display_name))
        });
        Ok(results)
    }

    /// Creates a [`WeaponCatalogEntry`] for a loose `.mdl` file on disk.
    pub fn entry_from_loose_mdl(mdl_path: &Path) -> Result<WeaponCatalogEntry, SourceEngineError> {
        if !mdl_path.is_file() {
            return Err(SourceEngineError::NotFound(format!(
                "Loose weapon MDL not found: '{}'",
                mdl_path.display()
            )));
        }
        let stem = mdl_path
            .file_stem()
            .and_then(|s| s.to_str())
            .ok_or_else(|| {
                SourceEngineError::InvalidData(format!(
                    "Invalid weapon MDL path '{}'",
                    mdl_path.display()
                ))
            })?;
        let path_str = mdl_path.to_string_lossy().replace('\\', "/");
        let lower = path_str.to_ascii_lowercase();
        let is_1p = lower.contains("/v_models/")
            || stem.to_ascii_lowercase().starts_with("v_");
        let category = classify_weapon_mdl_path(&lower);

        Ok(WeaponCatalogEntry {
            id: format!("loose:{}", stem.to_ascii_lowercase()),
            display_name: format_display_name(stem),
            category,
            is_viewmodel_1p: is_1p,
            world_mdl_path: (!is_1p).then(|| path_str.clone()),
            viewmodel_mdl_path: is_1p.then(|| path_str),
            source: WeaponSource::LooseMdl {
                mdl_path: mdl_path.to_path_buf(),
            },
        })
    }

    /// Inserts or updates entries (e.g. from a third-party VPK or loose `.mdl`) into this catalog.
    pub fn upsert_entry(&mut self, entry: WeaponCatalogEntry) {
        if let Some(existing) = self
            .entries
            .iter_mut()
            .find(|e| e.id.eq_ignore_ascii_case(&entry.id))
        {
            *existing = entry;
        } else {
            self.entries.push(entry);
        }
    }

    /// Returns entries filtered by optional [`WeaponCategory`].
    pub fn entries_by_category(&self, category: Option<WeaponCategory>) -> Vec<&WeaponCatalogEntry> {
        self.entries
            .iter()
            .filter(|e| category.is_none_or(|c| e.category == c))
            .collect()
    }

    /// Finds an entry by its canonical `id` (case-insensitive).
    pub fn find_by_id(&self, id: &str) -> Option<&WeaponCatalogEntry> {
        self.entries
            .iter()
            .find(|e| e.id.eq_ignore_ascii_case(id))
    }

    /// Recommends a catalog entry matching a [`SourceRecommendedWeapon`] hint from an animation
    /// sequence.
    pub fn recommend_for_hint(
        &self,
        hint: SourceRecommendedWeapon,
    ) -> Option<&WeaponCatalogEntry> {
        let target_cat = match hint {
            SourceRecommendedWeapon::None => return None,
            SourceRecommendedWeapon::Rifle => WeaponCategory::Rifle,
            SourceRecommendedWeapon::Pistol => WeaponCategory::Pistol,
            SourceRecommendedWeapon::Shotgun => WeaponCategory::Shotgun,
            SourceRecommendedWeapon::Axe => WeaponCategory::Melee,
            SourceRecommendedWeapon::Medkit => WeaponCategory::MedicalItem,
        };
        let preferred_tokens: &[&str] = match hint {
            SourceRecommendedWeapon::Rifle => &["m16", "rifle", "ak47"],
            SourceRecommendedWeapon::Pistol => &["pistol", "magnum", "desert_eagle"],
            SourceRecommendedWeapon::Shotgun => &["shotgun", "pumpshotgun", "autoshotgun"],
            SourceRecommendedWeapon::Axe => &["axe", "fireaxe", "katana", "crowbar"],
            SourceRecommendedWeapon::Medkit => &["medkit", "firstaid", "pills"],
            SourceRecommendedWeapon::None => &[],
        };

        for tok in preferred_tokens {
            if let Some(entry) = self.entries.iter().find(|e| {
                e.category == target_cat && e.id.to_ascii_lowercase().contains(tok)
            }) {
                return Some(entry);
            }
        }
        self.entries.iter().find(|e| e.category == target_cat)
    }

    /// Loads an official L4D2 weapon/prop entry (with full `.vmt`/`.vtf` [`WeaponMaterialSlot`]s
    /// and optional `$BoneMerge` diagnostics against `arms_skeleton`).
    pub fn load_official_weapon(
        l4d2_dir: Option<&Path>,
        entry: &WeaponCatalogEntry,
        prefer_viewmodel_1p: bool,
        keep_model_space: bool,
        arms_skeleton: Option<&[SmdBone]>,
    ) -> Result<LoadedWeaponPropBundle, SourceEngineError> {
        let rel_mdl = entry
            .preferred_mdl_path(prefer_viewmodel_1p)
            .ok_or_else(|| {
                SourceEngineError::NotFound(format!(
                    "Weapon catalog entry '{}' has no MDL path.",
                    entry.id
                ))
            })?;

        let (stem, mdl_bytes, vvd_bytes, vtx_bytes) =
            read_mdl_trio_from_l4d2(l4d2_dir, rel_mdl)?;
        let archive = Arc::new(SourceMdlArchive::parse(mdl_bytes.clone(), None)?);
        let asset = SourceWeaponMeshLoader::parse_asset(
            &stem,
            &mdl_bytes,
            &vvd_bytes,
            &vtx_bytes,
            keep_model_space,
            |rel| SourceVpkReader::try_read_asset(l4d2_dir, rel),
        )?;

        let material_slots = build_weapon_material_slots(&archive, &asset.materials);
        let bonemerge_diagnostics = arms_skeleton.map(|skel| {
            CompiledMdlSequenceRouter::inspect_bonemerge_coverage(skel, &archive)
        });

        Ok(LoadedWeaponPropBundle {
            entry: entry.clone(),
            mesh: asset.mesh,
            sub_meshes: asset.sub_meshes,
            material_slots,
            mdl_archive: archive,
            bonemerge_diagnostics,
            warnings: asset.warnings,
        })
    }

    /// Loads a weapon/prop directly from any third-party Workshop `.vpk` archive, resolving its
    /// `.vmt`/`.vtf` materials from the `.vpk` first (with optional fallback to `l4d2_fallback_dir`).
    pub fn load_weapon_from_third_party_vpk(
        vpk_path: &Path,
        rel_mdl_path: Option<&str>,
        l4d2_fallback_dir: Option<&Path>,
        keep_model_space: bool,
        arms_skeleton: Option<&[SmdBone]>,
    ) -> Result<LoadedWeaponPropBundle, SourceEngineError> {
        let entries = Self::scan_third_party_vpk(vpk_path)?;
        let chosen_entry = if let Some(explicit) = rel_mdl_path.filter(|s| !s.trim().is_empty()) {
            let norm = explicit.replace('\\', "/").trim_start_matches('/').to_owned();
            entries
                .iter()
                .find(|e| {
                    e.world_mdl_path
                        .as_deref()
                        .is_some_and(|p| p.eq_ignore_ascii_case(&norm))
                        || e.viewmodel_mdl_path
                            .as_deref()
                            .is_some_and(|p| p.eq_ignore_ascii_case(&norm))
                })
                .cloned()
                .unwrap_or_else(|| {
                    let stem = Path::new(&norm)
                        .file_stem()
                        .and_then(|s| s.to_str())
                        .unwrap_or("weapon");
                    let lower = norm.to_ascii_lowercase();
                    let is_1p = lower.contains("/v_models/") || stem.to_ascii_lowercase().starts_with("v_");
                    WeaponCatalogEntry {
                        id: format!("vpk:custom:{}", stem.to_ascii_lowercase()),
                        display_name: format_display_name(stem),
                        category: classify_weapon_mdl_path(&lower),
                        is_viewmodel_1p: is_1p,
                        world_mdl_path: (!is_1p).then(|| norm.clone()),
                        viewmodel_mdl_path: is_1p.then(|| norm.clone()),
                        source: WeaponSource::ThirdPartyVpk {
                            vpk_path: vpk_path.to_path_buf(),
                            relative_mdl_path: norm,
                        },
                    }
                })
        } else {
            entries.into_iter().next().ok_or_else(|| {
                SourceEngineError::NotFound(format!(
                    "No weapon/prop .mdl found inside third-party VPK '{}'",
                    vpk_path.display()
                ))
            })?
        };

        let rel_mdl = match &chosen_entry.source {
            WeaponSource::ThirdPartyVpk {
                relative_mdl_path, ..
            } => relative_mdl_path.as_str(),
            _ => unreachable!(),
        };

        let norm_mdl = rel_mdl.replace('\\', "/");
        let stem_rel = norm_mdl
            .strip_suffix(".mdl")
            .or_else(|| norm_mdl.strip_suffix(".MDL"))
            .unwrap_or(&norm_mdl);
        let stem_name = Path::new(&norm_mdl)
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("weapon")
            .to_owned();

        let resolve_asset = |rel: &str| -> Option<Vec<u8>> {
            SourceVpkReader::try_read_from_vpk(vpk_path, rel)
                .or_else(|| SourceVpkReader::try_read_asset(l4d2_fallback_dir, rel))
        };

        let mdl_bytes = resolve_asset(&norm_mdl).ok_or_else(|| {
            SourceEngineError::NotFound(format!(
                "MDL '{norm_mdl}' not found in third-party VPK '{}'",
                vpk_path.display()
            ))
        })?;
        let vvd_bytes = resolve_asset(&format!("{stem_rel}.vvd")).ok_or_else(|| {
            SourceEngineError::NotFound(format!(
                "VVD '{stem_rel}.vvd' not found in third-party VPK '{}'",
                vpk_path.display()
            ))
        })?;
        let vtx_bytes = resolve_asset(&format!("{stem_rel}.dx90.vtx"))
            .or_else(|| resolve_asset(&format!("{stem_rel}.dx80.vtx")))
            .or_else(|| resolve_asset(&format!("{stem_rel}.sw.vtx")))
            .ok_or_else(|| {
                SourceEngineError::NotFound(format!(
                    "VTX for '{stem_rel}' not found in third-party VPK '{}'",
                    vpk_path.display()
                ))
            })?;

        let archive = Arc::new(SourceMdlArchive::parse(mdl_bytes.clone(), None)?);
        let asset = SourceWeaponMeshLoader::parse_asset(
            &stem_name,
            &mdl_bytes,
            &vvd_bytes,
            &vtx_bytes,
            keep_model_space,
            &resolve_asset,
        )?;

        let material_slots = build_weapon_material_slots(&archive, &asset.materials);
        let bonemerge_diagnostics = arms_skeleton.map(|skel| {
            CompiledMdlSequenceRouter::inspect_bonemerge_coverage(skel, &archive)
        });

        Ok(LoadedWeaponPropBundle {
            entry: chosen_entry,
            mesh: asset.mesh,
            sub_meshes: asset.sub_meshes,
            material_slots,
            mdl_archive: archive,
            bonemerge_diagnostics,
            warnings: asset.warnings,
        })
    }

    /// Loads a loose `.mdl` weapon/prop from disk alongside its companion `.vvd`/`.vtx` and
    /// `.vmt`/`.vtf` materials (searching same directory, inferred parent `materials/` root, and
    /// optional `l4d2_fallback_dir`).
    pub fn load_weapon_from_loose_mdl(
        mdl_path: &Path,
        l4d2_fallback_dir: Option<&Path>,
        keep_model_space: bool,
        arms_skeleton: Option<&[SmdBone]>,
    ) -> Result<LoadedWeaponPropBundle, SourceEngineError> {
        let entry = Self::entry_from_loose_mdl(mdl_path)?;
        let dir = mdl_path.parent().unwrap_or_else(|| Path::new("."));
        let stem = mdl_path
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("weapon");

        let vvd_path = dir.join(format!("{stem}.vvd"));
        let vtx_path = [
            dir.join(format!("{stem}.dx90.vtx")),
            dir.join(format!("{stem}.dx80.vtx")),
            dir.join(format!("{stem}.sw.vtx")),
        ]
        .into_iter()
        .find(|p| p.is_file())
        .ok_or_else(|| {
            SourceEngineError::NotFound(format!(
                "Missing companion .vtx for loose weapon MDL '{}'",
                mdl_path.display()
            ))
        })?;

        if !vvd_path.is_file() {
            return Err(SourceEngineError::NotFound(format!(
                "Missing companion .vvd for loose weapon MDL '{}'",
                mdl_path.display()
            )));
        }

        let mdl_bytes = fs::read(mdl_path)?;
        let vvd_bytes = fs::read(&vvd_path)?;
        let vtx_bytes = fs::read(&vtx_path)?;

        // Infer ancestor root containing `materials/` or parent of `models/`
        let inferred_root = infer_asset_root_from_mdl(mdl_path);

        let resolve_asset = |rel: &str| -> Option<Vec<u8>> {
            let norm = rel.replace('\\', "/");
            let norm = norm.trim_start_matches('/');
            // 1. Same directory as MDL (relative path or filename)
            let direct = dir.join(norm);
            if direct.is_file() {
                if let Ok(b) = fs::read(&direct) {
                    return Some(b);
                }
            }
            if let Some(fname) = Path::new(norm).file_name() {
                let sibling = dir.join(fname);
                if sibling.is_file() {
                    if let Ok(b) = fs::read(&sibling) {
                        return Some(b);
                    }
                }
            }
            // 2. Inferred ancestor root (e.g. `<mod_root>/materials/...`)
            if let Some(ref root) = inferred_root {
                let p = root.join(norm);
                if p.is_file() {
                    if let Ok(b) = fs::read(&p) {
                        return Some(b);
                    }
                }
            }
            // 3. Optional L4D2 base VPK/loose fallback
            SourceVpkReader::try_read_asset(l4d2_fallback_dir, norm)
        };

        let archive = Arc::new(SourceMdlArchive::parse(mdl_bytes.clone(), None)?);
        let asset = SourceWeaponMeshLoader::parse_asset(
            stem,
            &mdl_bytes,
            &vvd_bytes,
            &vtx_bytes,
            keep_model_space,
            &resolve_asset,
        )?;

        let material_slots = build_weapon_material_slots(&archive, &asset.materials);
        let bonemerge_diagnostics = arms_skeleton.map(|skel| {
            CompiledMdlSequenceRouter::inspect_bonemerge_coverage(skel, &archive)
        });

        Ok(LoadedWeaponPropBundle {
            entry,
            mesh: asset.mesh,
            sub_meshes: asset.sub_meshes,
            material_slots,
            mdl_archive: archive,
            bonemerge_diagnostics,
            warnings: asset.warnings,
        })
    }
}

/// Classifies an L4D2 or third-party weapon/prop `.mdl` path into one of the 9 [`WeaponCategory`]
/// buckets.
pub fn classify_weapon_mdl_path(path_lower: &str) -> WeaponCategory {
    let fname = Path::new(path_lower)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or(path_lower);

    // Medical & deployable support items
    if fname.contains("medkit")
        || fname.contains("firstaid")
        || fname.contains("painpills")
        || fname.contains("pills")
        || fname.contains("adrenaline")
        || fname.contains("defib")
        || fname.contains("ammopack")
        || fname.contains("upgradepack")
        || fname.contains("incendiary_ammo")
        || fname.contains("explosive_ammo")
    {
        return WeaponCategory::MedicalItem;
    }

    // Throwables
    if fname.contains("molotov")
        || fname.contains("pipebomb")
        || fname.contains("vomitjar")
        || fname.contains("bile")
        || fname.contains("grenade") && !fname.contains("grenade_launcher")
    {
        return WeaponCategory::Throwable;
    }

    // World carry props (cola, gascan, propane, oxygen, firework, gnome)
    if fname.contains("cola")
        || fname.contains("gascan")
        || fname.contains("propane")
        || fname.contains("oxygen")
        || fname.contains("firework")
        || fname.contains("gnome")
        || path_lower.contains("props_junk/")
        || path_lower.contains("props_equipment/")
    {
        return WeaponCategory::WorldProp;
    }

    // Melee weapons
    if path_lower.contains("/melee/")
        || fname.contains("melee")
        || fname.contains("axe")
        || fname.contains("crowbar")
        || fname.contains("katana")
        || fname.contains("machete")
        || fname.contains("chainsaw")
        || fname.contains("cricket")
        || fname.contains("bat")
        || fname.contains("frying")
        || fname.contains("pan")
        || fname.contains("guitar")
        || fname.contains("golf")
        || fname.contains("tonfa")
        || fname.contains("knife")
        || fname.contains("shovel")
        || fname.contains("pitchfork")
        || fname.contains("riotshield")
    {
        return WeaponCategory::Melee;
    }

    // Snipers
    if fname.contains("sniper")
        || fname.contains("hunting_rifle")
        || fname.contains("awp")
        || fname.contains("scout")
        || fname.contains("sg552_sniper")
    {
        return WeaponCategory::Sniper;
    }

    // Shotguns
    if fname.contains("shotgun")
        || fname.contains("spas")
        || fname.contains("chrome")
        || fname.contains("benelli")
    {
        return WeaponCategory::Shotgun;
    }

    // SMGs
    if fname.contains("smg")
        || fname.contains("uzi")
        || fname.contains("mp5")
        || fname.contains("mac10")
    {
        return WeaponCategory::Smg;
    }

    // Pistols
    if fname.contains("pistol")
        || fname.contains("desert_eagle")
        || fname.contains("deagle")
        || fname.contains("magnum")
        || fname.contains("dual")
        || fname.contains("glock")
    {
        return WeaponCategory::Pistol;
    }

    // Rifles & heavy primaries (M16, AK47, SCAR, M60, SG552, Grenade Launcher)
    if fname.contains("rifle")
        || fname.contains("ak47")
        || fname.contains("m16")
        || fname.contains("scar")
        || fname.contains("m60")
        || fname.contains("sg552")
        || fname.contains("grenade_launcher")
        || fname.contains("minigun")
    {
        return WeaponCategory::Rifle;
    }

    WeaponCategory::WorldProp
}

fn is_official_weapon_or_prop_mdl(lower: &str) -> bool {
    if !lower.ends_with(".mdl") || is_non_weapon_fragment(lower) {
        return false;
    }
    lower.starts_with("models/w_models/weapons/")
        || lower.starts_with("models/v_models/")
        || lower.starts_with("models/weapons/melee/")
        || (lower.starts_with("models/props_junk/")
            && (lower.contains("gascan")
                || lower.contains("propane")
                || lower.contains("oxygen")
                || lower.contains("gnome")
                || lower.contains("explosive_box")))
}

fn is_non_weapon_fragment(lower: &str) -> bool {
    let fname = Path::new(lower)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or(lower);
    fname.starts_with("v_arms")
        || fname.contains("arms_")
        || fname.contains("_arms.")
        || fname.contains("shell")
        || fname.contains("casing")
        || fname.contains("_gib")
        || fname.contains("_debris")
        || fname.contains("_broken")
        || fname.contains("muzzle")
        || fname.contains("laser_sight")
        || fname.contains("ammobox_small")
        || fname.contains("survivor_")
        || fname.contains("manikin_prop_")
}

fn build_catalog_entries_from_paths(
    discovered: Vec<(Option<PathBuf>, String)>,
) -> Vec<WeaponCatalogEntry> {
    let mut grouped: BTreeMap<String, WeaponCatalogEntry> = BTreeMap::new();

    for (vpk_path, rel_path) in discovered {
        let lower = rel_path.to_ascii_lowercase();
        let stem = Path::new(&rel_path)
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("weapon");
        let stem_lower = stem.to_ascii_lowercase();
        let is_1p = lower.starts_with("models/v_models/") || stem_lower.starts_with("v_");

        let canonical_key = stem_lower
            .strip_prefix("v_")
            .or_else(|| stem_lower.strip_prefix("w_"))
            .unwrap_or(&stem_lower)
            .to_owned();

        let category = classify_weapon_mdl_path(&lower);

        grouped
            .entry(canonical_key.clone())
            .and_modify(|existing| {
                if is_1p {
                    if existing.viewmodel_mdl_path.is_none() {
                        existing.viewmodel_mdl_path = Some(rel_path.clone());
                    }
                } else if existing.world_mdl_path.is_none() {
                    existing.world_mdl_path = Some(rel_path.clone());
                }
            })
            .or_insert_with(|| WeaponCatalogEntry {
                id: canonical_key.clone(),
                display_name: format_display_name(&canonical_key),
                category,
                is_viewmodel_1p: is_1p,
                world_mdl_path: (!is_1p).then(|| rel_path.clone()),
                viewmodel_mdl_path: is_1p.then(|| rel_path.clone()),
                source: WeaponSource::OfficialL4d2Vpk {
                    vpk_path,
                    relative_mdl_path: rel_path,
                },
            });
    }

    let mut entries: Vec<WeaponCatalogEntry> = grouped.into_values().collect();
    entries.sort_by(|a, b| {
        a.category
            .cmp(&b.category)
            .then_with(|| a.display_name.cmp(&b.display_name))
    });
    entries
}

fn build_weapon_material_slots(
    archive: &SourceMdlArchive,
    preview_materials: &[PreviewMaterial],
) -> Vec<WeaponMaterialSlot> {
    preview_materials
        .iter()
        .map(|pm| {
            let vmt_path = infer_vmt_path(&pm.name, &archive.cd_textures);
            WeaponMaterialSlot::from_preview_material(pm, vmt_path)
        })
        .collect()
}

fn infer_vmt_path(tex_name: &str, cd_textures: &[String]) -> Option<String> {
    let clean = tex_name.trim().replace('\\', "/").trim_start_matches('/').to_owned();
    if clean.is_empty() {
        return None;
    }
    if let Some(cd) = cd_textures.first() {
        let normalized_cd = cd.trim().replace('\\', "/");
        let clean_cd = normalized_cd.trim_matches('/');
        if clean_cd.is_empty() {
            return Some(format!("materials/{clean}.vmt"));
        }
        return Some(format!("materials/{clean_cd}/{clean}.vmt"));
    }
    Some(format!("materials/{clean}.vmt"))
}

fn read_mdl_trio_from_l4d2(
    l4d2_dir: Option<&Path>,
    rel_mdl_path: &str,
) -> Result<(String, Vec<u8>, Vec<u8>, Vec<u8>), SourceEngineError> {
    let normalized = rel_mdl_path.replace('\\', "/");
    let stem_rel = normalized
        .strip_suffix(".mdl")
        .or_else(|| normalized.strip_suffix(".MDL"))
        .unwrap_or(&normalized);
    let name = Path::new(&normalized)
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or("weapon")
        .to_owned();

    let mdl = SourceVpkReader::try_read_asset(l4d2_dir, &normalized).ok_or_else(|| {
        SourceEngineError::NotFound(format!("Weapon MDL not found: '{normalized}'"))
    })?;
    let vvd = SourceVpkReader::try_read_asset(l4d2_dir, &format!("{stem_rel}.vvd")).ok_or_else(
        || SourceEngineError::NotFound(format!("Weapon VVD not found: '{stem_rel}.vvd'")),
    )?;
    let vtx = SourceVpkReader::try_read_asset(l4d2_dir, &format!("{stem_rel}.dx90.vtx"))
        .or_else(|| SourceVpkReader::try_read_asset(l4d2_dir, &format!("{stem_rel}.dx80.vtx")))
        .or_else(|| SourceVpkReader::try_read_asset(l4d2_dir, &format!("{stem_rel}.sw.vtx")))
        .ok_or_else(|| {
            SourceEngineError::NotFound(format!("Weapon VTX not found for '{stem_rel}'"))
        })?;
    Ok((name, mdl, vvd, vtx))
}

fn infer_asset_root_from_mdl(mdl_path: &Path) -> Option<PathBuf> {
    let mut cur = mdl_path.parent()?;
    for _ in 0..8 {
        if cur.join("materials").is_dir() {
            return Some(cur.to_path_buf());
        }
        if cur
            .file_name()
            .and_then(|n| n.to_str())
            .is_some_and(|n| n.eq_ignore_ascii_case("models"))
        {
            return cur.parent().map(Path::to_path_buf);
        }
        cur = cur.parent()?;
    }
    None
}

fn collect_mdl_files_recursive(dir: &Path) -> Vec<PathBuf> {
    let mut out = Vec::new();
    let Ok(rd) = fs::read_dir(dir) else {
        return out;
    };
    for entry in rd.flatten() {
        let p = entry.path();
        if p.is_dir() {
            out.extend(collect_mdl_files_recursive(&p));
        } else if p
            .extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| e.eq_ignore_ascii_case("mdl"))
        {
            out.push(p);
        }
    }
    out
}

fn format_display_name(stem: &str) -> String {
    stem.split(['_', '-'])
        .filter(|part| !part.is_empty())
        .map(|part| {
            let mut chars = part.chars();
            match chars.next() {
                Some(first) => {
                    let mut s = first.to_uppercase().to_string();
                    s.push_str(chars.as_str());
                    s
                }
                None => String::new(),
            }
        })
        .collect::<Vec<_>>()
        .join(" ")
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::formats::vtf_writer::VtfWriter;
    use crate::formats::{VpkFileEntry, VpkWriter};
    use glam::{Mat4, Vec2, Vec3};

    fn unique_temp_dir(tag: &str) -> PathBuf {
        let mut p = std::env::temp_dir();
        let pid = std::process::id();
        let nanos = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        p.push(format!("manikin_weapon_catalog_{tag}_{pid}_{nanos}"));
        fs::create_dir_all(&p).unwrap();
        p
    }

    fn write_i32(buf: &mut [u8], off: usize, v: i32) {
        buf[off..off + 4].copy_from_slice(&v.to_le_bytes());
    }

    fn write_u16(buf: &mut [u8], off: usize, v: u16) {
        buf[off..off + 2].copy_from_slice(&v.to_le_bytes());
    }

    fn write_f32(buf: &mut [u8], off: usize, v: f32) {
        buf[off..off + 4].copy_from_slice(&v.to_le_bytes());
    }

    /// Minimal synthetic MDL + VVD + DX90.VTX weapon trio with 1 bone (`ValveBiped.weapon_bone`),
    /// 1 texture (`w_custom_tex`) under `cd_textures = ["models/weapons/"]`, and 1 triangle.
    fn build_synthetic_weapon_trio() -> (Vec<u8>, Vec<u8>, Vec<u8>) {
        let mut mdl = vec![0u8; 1100];
        mdl[0..4].copy_from_slice(b"IDST");
        write_i32(&mut mdl, 4, 48);

        let bone_off = 408;
        write_i32(&mut mdl, 156, 1);
        write_i32(&mut mdl, 160, bone_off as i32);
        let bone_name_off = 624;
        let bone_name = b"ValveBiped.weapon_bone\0";
        mdl[bone_name_off..bone_name_off + bone_name.len()].copy_from_slice(bone_name);
        write_i32(&mut mdl, bone_off, (bone_name_off - bone_off) as i32);
        write_i32(&mut mdl, bone_off + 4, -1);
        write_f32(&mut mdl, bone_off + 56, 1.0);

        let tex_off = 660;
        let tex_name_off = 724;
        let tex_name = b"w_custom_tex\0";
        mdl[tex_name_off..tex_name_off + tex_name.len()].copy_from_slice(tex_name);
        write_i32(&mut mdl, 204, 1);
        write_i32(&mut mdl, 208, tex_off as i32);
        write_i32(&mut mdl, tex_off, (tex_name_off - tex_off) as i32);

        let cd_off = 740;
        let cd_str_off = 744;
        let cd_str = b"models/weapons/\0";
        mdl[cd_str_off..cd_str_off + cd_str.len()].copy_from_slice(cd_str);
        write_i32(&mut mdl, 212, 1);
        write_i32(&mut mdl, 216, cd_off as i32);
        write_i32(&mut mdl, cd_off, cd_str_off as i32);

        let skin_off = 764;
        write_i32(&mut mdl, 220, 1);
        write_i32(&mut mdl, 224, 1);
        write_i32(&mut mdl, 228, skin_off as i32);
        write_u16(&mut mdl, skin_off, 0);

        let bp_off = 768;
        let model_off = 784;
        let mesh_off = 932;
        write_i32(&mut mdl, 232, 1);
        write_i32(&mut mdl, 236, bp_off as i32);
        write_i32(&mut mdl, bp_off + 4, 1);
        write_i32(&mut mdl, bp_off + 12, (model_off - bp_off) as i32);
        write_i32(&mut mdl, model_off + 72, 1);
        write_i32(&mut mdl, model_off + 76, (mesh_off - model_off) as i32);
        write_i32(&mut mdl, model_off + 84, 0);
        write_i32(&mut mdl, mesh_off, 0);
        write_i32(&mut mdl, mesh_off + 16, 0);
        let mdl_len = mdl.len() as i32;
        write_i32(&mut mdl, 76, mdl_len);

        let mut vvd = vec![0u8; 64 + 3 * 48];
        vvd[0..4].copy_from_slice(b"IDSV");
        write_i32(&mut vvd, 4, 4);
        write_i32(&mut vvd, 12, 1);
        write_i32(&mut vvd, 16, 3);
        write_i32(&mut vvd, 56, 64);
        let verts = [
            (Vec3::new(0.0, 0.0, 0.0), Vec3::Z, Vec2::new(0.0, 0.0)),
            (Vec3::new(1.0, 0.0, 0.0), Vec3::Z, Vec2::new(1.0, 0.0)),
            (Vec3::new(0.0, 1.0, 0.0), Vec3::Z, Vec2::new(0.0, 1.0)),
        ];
        for (i, (p, n, uv)) in verts.iter().enumerate() {
            let vo = 64 + i * 48;
            write_f32(&mut vvd, vo, 1.0);
            vvd[vo + 15] = 1;
            write_f32(&mut vvd, vo + 16, p.x);
            write_f32(&mut vvd, vo + 20, p.y);
            write_f32(&mut vvd, vo + 24, p.z);
            write_f32(&mut vvd, vo + 28, n.x);
            write_f32(&mut vvd, vo + 32, n.y);
            write_f32(&mut vvd, vo + 36, n.z);
            write_f32(&mut vvd, vo + 40, uv.x);
            write_f32(&mut vvd, vo + 44, uv.y);
        }

        let bp_v = 36;
        let mod_v = bp_v + 8;
        let lod_v = mod_v + 8;
        let mesh_v = lod_v + 12;
        let sg_v = mesh_v + 9;
        let verts_v = sg_v + 25;
        let idx_v = verts_v + 3 * 9;
        let mut vtx = vec![0u8; idx_v + 6];
        write_i32(&mut vtx, 0, 7);
        write_i32(&mut vtx, 28, 1);
        write_i32(&mut vtx, 32, bp_v as i32);
        write_i32(&mut vtx, bp_v, 1);
        write_i32(&mut vtx, bp_v + 4, (mod_v - bp_v) as i32);
        write_i32(&mut vtx, mod_v, 1);
        write_i32(&mut vtx, mod_v + 4, (lod_v - mod_v) as i32);
        write_i32(&mut vtx, lod_v, 1);
        write_i32(&mut vtx, lod_v + 4, (mesh_v - lod_v) as i32);
        write_i32(&mut vtx, mesh_v, 1);
        write_i32(&mut vtx, mesh_v + 4, (sg_v - mesh_v) as i32);
        write_i32(&mut vtx, sg_v, 3);
        write_i32(&mut vtx, sg_v + 4, (verts_v - sg_v) as i32);
        write_i32(&mut vtx, sg_v + 8, 3);
        write_i32(&mut vtx, sg_v + 12, (idx_v - sg_v) as i32);
        for i in 0..3 {
            write_u16(&mut vtx, verts_v + i * 9 + 4, i as u16);
            write_u16(&mut vtx, idx_v + i * 2, i as u16);
        }

        (mdl, vvd, vtx)
    }

    #[test]
    fn classifies_all_nine_official_weapon_categories_and_edge_cases() {
        assert_eq!(WeaponCategory::ALL.len(), 9);

        let cases = [
            ("models/w_models/weapons/w_rifle_m16a2.mdl", WeaponCategory::Rifle),
            ("models/w_models/weapons/w_rifle_ak47.mdl", WeaponCategory::Rifle),
            ("models/w_models/weapons/w_grenade_launcher.mdl", WeaponCategory::Rifle),
            ("models/w_models/weapons/w_smg_uzi.mdl", WeaponCategory::Smg),
            ("models/w_models/weapons/w_shotgun_spas.mdl", WeaponCategory::Shotgun),
            ("models/w_models/weapons/w_pumpshotgun_a.mdl", WeaponCategory::Shotgun),
            ("models/w_models/weapons/w_sniper_military.mdl", WeaponCategory::Sniper),
            ("models/w_models/weapons/w_sniper_mini14.mdl", WeaponCategory::Sniper),
            ("models/v_models/v_hunting_rifle.mdl", WeaponCategory::Sniper),
            ("models/w_models/weapons/w_desert_eagle.mdl", WeaponCategory::Pistol),
            ("models/v_models/v_pistola.mdl", WeaponCategory::Pistol),
            ("models/weapons/melee/w_katana.mdl", WeaponCategory::Melee),
            ("models/weapons/melee/w_fireaxe.mdl", WeaponCategory::Melee),
            ("models/w_models/weapons/w_eq_molotov.mdl", WeaponCategory::Throwable),
            ("models/w_models/weapons/w_eq_pipebomb.mdl", WeaponCategory::Throwable),
            ("models/w_models/weapons/w_eq_medkit.mdl", WeaponCategory::MedicalItem),
            ("models/w_models/weapons/w_eq_painpills.mdl", WeaponCategory::MedicalItem),
            ("models/w_models/weapons/w_eq_defibrillator.mdl", WeaponCategory::MedicalItem),
            ("models/props_junk/gascan001a.mdl", WeaponCategory::WorldProp),
            ("models/w_models/weapons/w_cola.mdl", WeaponCategory::WorldProp),
        ];

        let mut seen = HashSet::new();
        for (path, expected) in cases {
            let actual = classify_weapon_mdl_path(path);
            assert_eq!(actual, expected, "path '{path}' misclassified");
            seen.insert(actual);
        }
        assert_eq!(seen.len(), 9, "all 9 WeaponCategory variants must be exercised");
    }

    #[test]
    fn loads_third_party_vpk_weapon_and_parses_vmt_parameters_into_material_slot() {
        let dir = unique_temp_dir("third_party_vpk");
        let vpk_path = dir.join("workshop_rifle.vpk");
        let (mdl, vvd, vtx) = build_synthetic_weapon_trio();
        let vmt_bytes = br#"VertexLitGeneric
{
    "$basetexture" "models/weapons/w_custom_albedo"
    "$alphatest" "1"
    "$alphatestreference" "0.42"
    "$translucent" "1"
    "$nocull" "1"
    "$selfillum" "1"
}"#
        .to_vec();
        let vtf_bytes = VtfWriter::encode_solid_color(220, 120, 60, 255, 4, false).vtf_bytes;

        let entries = vec![
            VpkFileEntry::new("models/v_models/v_rifle_custom.mdl", mdl),
            VpkFileEntry::new("models/v_models/v_rifle_custom.vvd", vvd),
            VpkFileEntry::new("models/v_models/v_rifle_custom.dx90.vtx", vtx),
            // Non-weapon fragment that must be filtered out by scan_third_party_vpk
            VpkFileEntry::new("models/v_models/v_arms_zoey.mdl", vec![0u8; 16]),
            VpkFileEntry::new("materials/models/weapons/w_custom_tex.vmt", vmt_bytes),
            VpkFileEntry::new("materials/models/weapons/w_custom_albedo.vtf", vtf_bytes),
        ];
        VpkWriter::write(&entries, &vpk_path).expect("write test vpk");

        let scanned = WeaponCatalog::scan_third_party_vpk(&vpk_path).expect("scan third-party vpk");
        assert_eq!(scanned.len(), 1);
        assert_eq!(scanned[0].category, WeaponCategory::Rifle);
        assert!(scanned[0].is_viewmodel_1p);

        let arms = [SmdBone {
            id: 0,
            name: "ValveBiped.weapon_bone".to_owned(),
            parent_id: -1,
            local_matrix: Mat4::IDENTITY,
            world_matrix: Mat4::IDENTITY,
            ..Default::default()
        }];
        let bundle = WeaponCatalog::load_weapon_from_third_party_vpk(
            &vpk_path,
            Some("models/v_models/v_rifle_custom.mdl"),
            None,
            true,
            Some(&arms),
        )
        .expect("load third-party vpk weapon");

        assert_eq!(bundle.material_slots.len(), 1);
        let slot = &bundle.material_slots[0];
        assert_eq!(
            slot.base_texture_path.as_deref(),
            Some("models/weapons/w_custom_albedo")
        );
        assert!(slot.alpha_test);
        assert!((slot.alpha_test_reference - 0.42).abs() < 1e-4);
        assert!(slot.translucent);
        assert!(slot.no_cull);
        assert!(slot.self_illum);
        assert_eq!(slot.cull_mode, MaterialCullMode::Off);
        assert!(slot.has_decoded_texture());
        assert_eq!(slot.texture_width, 4);
        assert_eq!(slot.texture_height, 4);
        assert!(bundle.bonemerge_diagnostics.is_some());

        SourceVpkReader::invalidate_cache(&vpk_path);
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn loads_loose_mdl_weapon_with_parent_materials_vmt_and_vtf() {
        let dir = unique_temp_dir("loose_mdl");
        let models_dir = dir.join("models").join("weapons").join("melee");
        let mats_dir = dir.join("materials").join("models").join("weapons");
        fs::create_dir_all(&models_dir).unwrap();
        fs::create_dir_all(&mats_dir).unwrap();

        let (mdl, vvd, vtx) = build_synthetic_weapon_trio();
        let mdl_path = models_dir.join("w_custom_katana.mdl");
        fs::write(&mdl_path, mdl).unwrap();
        fs::write(models_dir.join("w_custom_katana.vvd"), vvd).unwrap();
        fs::write(models_dir.join("w_custom_katana.dx90.vtx"), vtx).unwrap();

        let vmt = r#"VertexLitGeneric
{
    "$basetexture" "models/weapons/katana_blade"
    "$alphatest" "1"
    "$alphatestreference" "0.6"
    "$nocull" "1"
}"#;
        fs::write(mats_dir.join("w_custom_tex.vmt"), vmt).unwrap();
        let vtf = VtfWriter::encode_solid_color(180, 190, 210, 255, 2, false).vtf_bytes;
        fs::write(mats_dir.join("katana_blade.vtf"), vtf).unwrap();

        let bundle = WeaponCatalog::load_weapon_from_loose_mdl(&mdl_path, None, false, None)
            .expect("load loose mdl weapon");
        assert_eq!(bundle.entry.category, WeaponCategory::Melee);
        assert_eq!(bundle.material_slots.len(), 1);
        let slot = &bundle.material_slots[0];
        assert_eq!(
            slot.base_texture_path.as_deref(),
            Some("models/weapons/katana_blade")
        );
        assert!(slot.alpha_test);
        assert!((slot.alpha_test_reference - 0.6).abs() < 1e-4);
        assert!(!slot.translucent);
        assert!(slot.no_cull);
        assert_eq!(slot.cull_mode, MaterialCullMode::Off);
        assert!(slot.has_decoded_texture());

        let _ = fs::remove_dir_all(&dir);
    }
}
