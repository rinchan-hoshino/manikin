//! Unity project & baked avatar importers:
//! - [`baked_importer`]: `"MKMB"` v1/v2 binary mesh + `manifest.json` v1/v2/v3 + `.manikin.zip` importer & alpha classifier
//! - [`bake_cache`]: persistent content-fingerprinted LRU-24 local bake cache (`Library/ManikinCache/`)
//! - [`unity_yaml_scanner`]: pure-Rust Unity YAML scanner for `.unity` scenes & nested `.prefab` hierarchies
//! - [`unity_auto_bake`]: UnityBridge v23 script injector, resident/running Editor IPC handshake & headless `-batchmode` orchestrator

pub mod bake_cache;
pub mod baked_importer;
pub mod factory;
pub mod unity_auto_bake;
pub mod unity_yaml_scanner;

pub use bake_cache::{BakeCacheError, UnityBakeCache};
pub use baked_importer::{
    BakedImportError, ManikinBakedImporter, MaterialClassificationInput,
    UnityMaterialAlphaClassifier,
};
pub use factory::{AvatarImporter, AvatarImporterFactory, ImporterFactoryError};
pub use unity_auto_bake::{
    AutoBakeError, BridgeReadyDetails, BridgeRouteAction, UnityAutoBakeService, UnityBakeResult,
    UnityEditorLaunchResult, UnityProjectAvatarInfo,
};
pub use unity_yaml_scanner::UnityYamlAvatarScanner;
