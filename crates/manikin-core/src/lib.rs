//! Native Rust core engine for Manikin: VRChat avatar to Left 4 Dead 2 survivor mod converter.

pub mod audio;
pub mod bone_mapper;
pub mod compiler;
pub mod diagnostics;
pub mod embedded;
pub mod exporters;
pub mod formats;
pub mod importers;
pub mod math;
pub mod models;
pub mod path_utils;
pub mod profile;
pub mod retarget;
pub mod source_engine;
pub mod updater;

pub use path_utils::{canonicalize_clean, strip_windows_verbatim_prefix};
pub use retarget::{AvatarRetargetPipeline, CompiledRetargetContext};
