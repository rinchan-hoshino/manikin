//! Pre-flight diagnostics, environment health checker, and L4D2 addon VPK conflict scanner.
//!
//! All user-facing titles, summaries, explanations, causes, fix suggestions, and action labels
//! are localized across all 4 supported UI languages (`en`, `zh-CN`, `zh-TW`, `ja`) via
//! [`manikin_i18n`].

pub mod avatar_diagnostics;
pub mod environment_doctor;

pub use avatar_diagnostics::{
    AvatarDiagnosticItem, AvatarDiagnosticSeverity, AvatarDiagnosticsAnalyzer, DiagnosticCategory,
    DiagnosticFocusAction, PreFlightDiagnosticsReport,
};
pub use environment_doctor::{
    AddonConflictEntry, AddonConflictKind, DoctorActionKind, DoctorStatus, EnvironmentCheckItem,
    EnvironmentDoctor, EnvironmentDoctorReport, L4d2AddonConflictScanner, L4d2EnvironmentInfo,
    SteamLocator, VpkDirectoryReader,
};
