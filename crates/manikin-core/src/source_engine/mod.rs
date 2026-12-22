//! Source Engine binary & material format readers and compiled L4D2 character VPK loader.
//!
//! Submodules:
//! - [`vpk_reader`]: Valve VPK v1/v2 directory & archive reader (`_dir.vpk` + numbered chunks +
//!   inline `0x7FFF` single-file archives, plus loose/VPK L4D2 asset search).
//! - [`vtf_reader`]: Valve Texture Format (VTF v7.0–v7.5) decoder to straight `RGBA8888`.
//! - [`vmt_parser`]: Case-insensitive Valve KeyValues `.vmt` material parser (including `Patch`
//!   `"insert"`/`"replace"` blocks and `$include`).
//! - [`mdl_reader`]: StudioMDL v48/v49 `.mdl` + `.ani` parser (bones, procedural
//!   `QuatInterp`/`AxisInterp`/`JiggleBone`, attachments, bone controllers, hitboxes, textures,
//!   bodyparts/meshes/flexes, sequences/animations, and frame/RLE animation pose evaluation) +
//!   `.vvd` vertex/fixup reader.
//! - [`vpk_loader`]: End-to-end compiled L4D2 character `.vpk` / directory loader combining
//!   `.mdl` + `.vvd` + `.dx90.vtx`/`.dx80.vtx`/`.sw.vtx` + `.vmt` + `.vtf` + `$proportiontrick`
//!   companion `.mdl` + 1P `v_arms` into GPU-ready preview & retargeted model bundles.
//! - [`pose_library`]: Built-in L4D2 survivor preview poses (`BindPose`, `Pistol`, `Rifle`,
//!   `Shotgun`, `Melee`, `Medkit`, `CrouchRifle`, `Run`) and procedural fallback weapon meshes.
//! - [`animation_catalog`]: ~1,000+ official L4D2 survivor sequence browser, curated presets,
//!   multilingual search, and 2D pose-parameter / AimMatrix / delta-overlay blending.
//! - [`pose_evaluator`]: Real-time 3P skeleton pose evaluator with LBS skinning, analytical
//!   two-bone foregrip IK, procedural `QuatInterp`/`AxisInterp` bones, and jiggle-bone stepping.
//! - [`jiggle_sim`]: Stateful Source Engine `$JiggleBone` (`-386.09 in/s²`) spring-damper &
//!   cone/pitch/yaw/base-spring physics simulator implementing [`JiggleBoneStepper`].
//! - [`facial_flex`]: Export-exact VTA & compiled MDL/VVD facial flex controller/rule evaluator
//!   with 4-language localized expression presets.
//! - [`weapon_loader`]: Source Engine world/viewmodel weapon `.mdl`/`.vvd`/`.vtx`/`.vmt`/`.vtf`
//!   geometry, submesh, and material loader from disk or L4D2 VPK archives.
//! - [`attachment_eval`]: 3P `$Attachment` world transform & holstered equipment evaluator.
//! - [`viewmodel_eval`]: Authentic L4D2 `51°` FOV 1st-person `v_arms` `$bonemerge` + 5-weapon
//!   preview evaluator with automatic camera-basis selection (requires local L4D2 `pak01_dir.vpk`).

pub mod animation_catalog;
pub mod attachment_eval;
pub mod compiled_eval;
pub mod facial_flex;
pub mod jiggle_sim;
pub mod mdl_reader;
pub mod pose_evaluator;
pub mod pose_library;
pub mod viewmodel_eval;
pub mod vmt_parser;
pub mod vpk_loader;
pub mod vpk_reader;
pub mod vtf_reader;
pub mod weapon_catalog;
pub mod weapon_loader;

use thiserror::Error;

/// Unified error type for Source Engine binary & material parsing operations.
#[derive(Debug, Error)]
pub enum SourceEngineError {
    #[error("I/O error: {0}")]
    Io(#[from] std::io::Error),

    #[error("Invalid Source Engine data: {0}")]
    InvalidData(String),

    #[error("Unsupported Source Engine version: {0}")]
    UnsupportedVersion(String),

    #[error("Unsupported Source Engine format: {0}")]
    UnsupportedFormat(String),

    #[error("Source Engine asset not found: {0}")]
    NotFound(String),

    #[error("Binary bounds or integer overflow: {0}")]
    BoundsOverflow(String),
}

pub use animation_catalog::{
    SourceAnimationCatalog, SourceAnimationCategory, SourceAnimationSampleInfo,
    SourceAnimationSequenceEntry, SourceInspectionPreset, SourceRecommendedWeapon,
    SurvivorAnimationLibrary,
};
pub use attachment_eval::{
    AttachmentPreviewEvaluator, EvaluatedAttachmentItem, EvaluatedNamedAttachment,
    HolsteredAttachmentSlot,
};
pub use compiled_eval::{
    is_viewmodel_helper_bone_name, BoneMergeAlignmentResult, BoneMergeDiagnostics,
    CompiledMdlSequenceRouter, CompiledSequenceRouteError, CompiledSequenceRouteInfo,
    PreviewEvaluationStage,
};
pub use facial_flex::{
    DeformedFacialMesh, FacialExpressionPreset, FacialFlexPreviewer, StudioFlexOp,
};
pub use jiggle_sim::{SourceJiggleBoneSimulator, SOURCE_GRAVITY_INCHES_PER_SEC_SQ};
pub use mdl_reader::{
    f16_bits_to_f32, parse_mdl_body_parts, parse_skin_ref_table, parse_vvd_lod0_vertices,
    MdlBodyPartDesc, MdlFlexBlock, MdlFlexVertAnim, MdlMeshDesc, MdlModelDesc, SourceBonePose,
    SourceMdlAnimInfo, SourceMdlArchive, SourceMdlAttachment, SourceMdlAxisInterpBone,
    SourceMdlBone, SourceMdlBoneController, SourceMdlFlexController, SourceMdlFlexOp,
    SourceMdlFlexRule, SourceMdlHitbox, SourceMdlHitboxSet, SourceMdlJiggleBone,
    SourceMdlPoseParam, SourceMdlQuatInterpBone, SourceMdlQuatInterpTrigger,
    SourceMdlSequenceInfo, StudioJiggleFlags, StudioProcType, VvdSkinnedVertex,
};
pub use pose_evaluator::{EvaluatedSkeletonPose, JiggleBoneStepper, SourcePoseEvaluator};
pub use pose_library::{
    BuiltinPoseLibrary, PreviewPoseKind, SourceWeaponMesh, SourceWeaponVertex,
};
pub use viewmodel_eval::{
    EvaluatedViewmodelPreview, ViewmodelActionKind, ViewmodelCameraSpec,
    ViewmodelEvaluationResult, ViewmodelPreviewEvaluator, ViewmodelWeaponKind,
};
pub use vmt_parser::{SourceVmtMaterial, SourceVmtParser};
pub use vpk_loader::{
    build_preview_mesh_part, AvatarPreviewData, CompiledCharacterVpkLoader, CompiledSurvivorEntry,
    PreviewBone, PreviewMaterial, PreviewMeshPart, PreviewSubMesh, PreviewVertex,
};
pub use vpk_reader::{SourceVpkReader, VpkArchive, VpkEntryInfo};
pub use vtf_reader::{DecodedVtfTexture, SourceVtfFormat, SourceVtfReader};
pub use weapon_catalog::{
    classify_weapon_mdl_path, LoadedWeaponPropBundle, WeaponCatalog, WeaponCatalogEntry,
    WeaponCategory, WeaponMaterialSlot, WeaponSource,
};
pub use weapon_loader::{LoadedWeaponAsset, SourceWeaponMeshLoader};
