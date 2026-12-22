//! Unified avatar importer factory routing between pre-baked `.manikin`/`.manikin.zip` bundles
//! and Unity project directories (auto-baked via Unity + VRCSDK).

use std::path::{Path, PathBuf};

use thiserror::Error;

use crate::importers::baked_importer::{BakedImportError, ManikinBakedImporter};
use crate::importers::unity_auto_bake::{AutoBakeError, UnityAutoBakeService};
use crate::models::AvatarScene;

/// Common trait for avatar scene importers.
pub trait AvatarImporter {
    /// Returns `true` if this importer can load the given path.
    fn can_import(&self, path: &Path) -> bool;

    /// Imports an [`AvatarScene`] from the given path.
    fn import(&self, path: &Path) -> Result<AvatarScene, ImporterFactoryError>;
}

/// Errors produced when routing or executing an avatar import through [`AvatarImporterFactory`].
#[derive(Debug, Error)]
pub enum ImporterFactoryError {
    #[error(
        "Unsupported avatar input: '{path}'. Supported: .manikin, .manikin.zip, or a Unity project directory (auto-baked via Unity + VRCSDK)."
    )]
    UnsupportedInput { path: PathBuf },

    #[error(transparent)]
    Baked(#[from] BakedImportError),

    #[error(transparent)]
    UnityAutoBake(#[from] AutoBakeError),
}

impl AvatarImporter for ManikinBakedImporter {
    fn can_import(&self, path: &Path) -> bool {
        ManikinBakedImporter::can_import(path)
    }

    fn import(&self, path: &Path) -> Result<AvatarScene, ImporterFactoryError> {
        Ok(ManikinBakedImporter::import(path)?)
    }
}

/// Routes avatar imports between [`ManikinBakedImporter`] (`.manikin` / `.manikin.zip`)
/// and [`UnityAutoBakeService`] (Unity project directory).
#[derive(Debug, Default, Clone, Copy)]
pub struct AvatarImporterFactory;

impl AvatarImporterFactory {
    /// Creates a new importer factory.
    pub fn new() -> Self {
        Self
    }

    /// Returns `true` if `path` is supported by any registered importer.
    pub fn can_import(&self, path: impl AsRef<Path>) -> bool {
        let p = path.as_ref();
        ManikinBakedImporter::can_import(p) || UnityAutoBakeService::is_unity_project_directory(p)
    }

    /// Imports an [`AvatarScene`] from a baked bundle or a Unity project directory.
    pub fn import(
        &self,
        path: impl AsRef<Path>,
        entry_id: Option<&str>,
        custom_unity_exe_path: Option<&Path>,
        force_rebake: bool,
    ) -> Result<AvatarScene, ImporterFactoryError> {
        let p = path.as_ref();
        if ManikinBakedImporter::can_import(p) {
            return Ok(ManikinBakedImporter::import(p)?);
        }

        if UnityAutoBakeService::is_unity_project_directory(p) {
            return Ok(UnityAutoBakeService::import_unity_project(
                p,
                entry_id,
                custom_unity_exe_path,
                force_rebake,
            )?);
        }

        Err(ImporterFactoryError::UnsupportedInput {
            path: p.to_path_buf(),
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn unique_temp_dir(label: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos();
        let dir = std::env::temp_dir().join(format!(
            "manikin_factory_test_{label}_{}_{nanos}",
            std::process::id()
        ));
        fs::create_dir_all(&dir).expect("create temp dir");
        dir
    }

    #[test]
    fn rejects_unsupported_input_path() {
        let dir = unique_temp_dir("unsupported");
        let random_file = dir.join("avatar.fbx");
        fs::write(&random_file, b"not a manikin file").unwrap();

        let factory = AvatarImporterFactory::new();
        assert!(!factory.can_import(&random_file));

        let err = factory.import(&random_file, None, None, false).unwrap_err();
        match err {
            ImporterFactoryError::UnsupportedInput { path } => assert_eq!(path, random_file),
            other => panic!("expected UnsupportedInput, got {other:?}"),
        }

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn recognizes_manikin_extension_and_unity_project_directory() {
        let dir = unique_temp_dir("recognize");
        let manikin_file = dir.join("sample.manikin");
        fs::write(&manikin_file, b"placeholder").unwrap();

        let unity_dir = dir.join("MyUnityProject");
        fs::create_dir_all(unity_dir.join("Assets")).unwrap();
        fs::create_dir_all(unity_dir.join("ProjectSettings")).unwrap();

        let factory = AvatarImporterFactory::new();
        assert!(factory.can_import(&manikin_file));
        assert!(factory.can_import(&unity_dir));

        let baked = ManikinBakedImporter;
        assert!(AvatarImporter::can_import(&baked, &manikin_file));
        assert!(!AvatarImporter::can_import(&baked, &unity_dir));

        let _ = fs::remove_dir_all(&dir);
    }
}
