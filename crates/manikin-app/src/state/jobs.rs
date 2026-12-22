//! Asynchronous background job queue (`BackgroundJobManager`) for the Manikin desktop workbench.
//!
//! Runs blocking core operations on a dedicated worker thread connected via `std::sync::mpsc`:
//! - `EnvironmentDoctor` 6-check scan
//! - `UnityAutoBakeService` fast avatar discovery
//! - `AvatarImporterFactory` `.manikin.zip` / `manifest.json` / Unity bake load + `AvatarDiagnosticsAnalyzer`
//!   + `L4d2AddonConflictScanner` preflight analysis
//! - `ManikinConverter::compile_for_live_preview` (with persistent `LivePreviewCompileCache`)
//! - Single VPK export, 8-survivor Roster batch export, standalone voice VPK export, and L4D2 addons install
//!
//! Also exposes [`BackgroundJobManager::run_command_blocking`] for deterministic unit tests.

use manikin_core::audio::voice_pack_builder::VoicePackBuildOptions;
use manikin_core::compiler::converter_vpk::{
    build_standalone_custom_voice_vpk, build_standalone_voice_vpk, StandaloneVoiceVpkReport,
};
use manikin_core::compiler::preview_session::{
    ConversionProgress, LivePreviewCompileCache, LivePreviewCompileReport,
};
use manikin_core::compiler::{AvatarInspectResult, ManikinConverter, RosterCompileItem};
use manikin_core::diagnostics::{
    AddonConflictEntry, EnvironmentDoctor, EnvironmentDoctorReport, L4d2EnvironmentInfo,
    PreFlightDiagnosticsReport,
};
use manikin_core::importers::{UnityAutoBakeService, UnityProjectAvatarInfo};
use manikin_core::models::{
    AvatarScene, BatchConversionReport, ConversionReport, ConvertOptions, SurvivorId, VoicePresetId,
};
use manikin_i18n::{tr, tr_fmt, ResolvedLanguage, TrKey};
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, Receiver, Sender};
use std::sync::{Arc, Mutex};

/// High-level category of a background job for UI progress & busy-state indicators.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum JobKind {
    EnvironmentScan,
    DiscoverUnityAvatars,
    ImportAvatar,
    PreflightAnalysis,
    LivePreviewCompile,
    ConvertSingleVpk,
    ConvertAllEight,
    ConvertRosterBatch,
    ExportStandaloneVoiceVpk,
    InstallVpkToAddons,
}

/// Commands dispatched from the UI thread to [`BackgroundJobManager`].
#[derive(Debug, Clone)]
pub enum JobCommand {
    RunEnvironmentDoctor {
        lang: ResolvedLanguage,
        unity_project_path: Option<PathBuf>,
        custom_unity_exe_path: Option<PathBuf>,
        custom_l4d2_root: Option<PathBuf>,
        custom_nekomdl_path: Option<PathBuf>,
        probe_addons_write: bool,
    },
    DiscoverUnityAvatars {
        project_path: PathBuf,
    },
    ImportAvatar {
        lang: ResolvedLanguage,
        input_path: PathBuf,
        entry_id: Option<String>,
        custom_unity_exe_path: Option<PathBuf>,
        force_rebake: bool,
        options: ConvertOptions,
        l4d2_addons_dir: Option<PathBuf>,
    },
    RunPreflightAnalysis {
        lang: ResolvedLanguage,
        scene: AvatarScene,
        options: ConvertOptions,
        l4d2_addons_dir: Option<PathBuf>,
        ignore_vpk_path: Option<PathBuf>,
    },
    CompileLivePreview {
        lang: ResolvedLanguage,
        scene: AvatarScene,
        options: ConvertOptions,
        sandbox_dir: PathBuf,
    },
    ConvertSingleVpk {
        lang: ResolvedLanguage,
        scene: AvatarScene,
        output_vpk_path: PathBuf,
        options: ConvertOptions,
        install_to_addons: bool,
    },
    ConvertAllEight {
        lang: ResolvedLanguage,
        scene: AvatarScene,
        output_dir: PathBuf,
        base_file_name: Option<String>,
        options: ConvertOptions,
        install_to_addons: bool,
    },
    ConvertRosterBatch {
        lang: ResolvedLanguage,
        items: Vec<RosterCompileItem>,
        output_dir: PathBuf,
        install_to_addons: bool,
    },
    ExportStandaloneVoiceVpk {
        lang: ResolvedLanguage,
        survivor: SurvivorId,
        preset: VoicePresetId,
        custom_voice_dir: Option<PathBuf>,
        output_vpk_path: PathBuf,
        title: Option<String>,
        voice_pack_zip_override: Option<String>,
        voice_cache_dir_override: Option<String>,
        verify_hash: bool,
        install_to_addons: bool,
        custom_l4d2_root: Option<String>,
    },
    InstallVpkToAddons {
        lang: ResolvedLanguage,
        vpk_path: PathBuf,
        custom_l4d2_root: Option<String>,
        overwrite: bool,
    },
}

impl JobCommand {
    pub const fn kind(&self) -> JobKind {
        match self {
            Self::RunEnvironmentDoctor { .. } => JobKind::EnvironmentScan,
            Self::DiscoverUnityAvatars { .. } => JobKind::DiscoverUnityAvatars,
            Self::ImportAvatar { .. } => JobKind::ImportAvatar,
            Self::RunPreflightAnalysis { .. } => JobKind::PreflightAnalysis,
            Self::CompileLivePreview { .. } => JobKind::LivePreviewCompile,
            Self::ConvertSingleVpk { .. } => JobKind::ConvertSingleVpk,
            Self::ConvertAllEight { .. } => JobKind::ConvertAllEight,
            Self::ConvertRosterBatch { .. } => JobKind::ConvertRosterBatch,
            Self::ExportStandaloneVoiceVpk { .. } => JobKind::ExportStandaloneVoiceVpk,
            Self::InstallVpkToAddons { .. } => JobKind::InstallVpkToAddons,
        }
    }
}

/// Events streamed back from the background worker thread to [`super::WorkbenchState`].
#[derive(Debug, Clone)]
pub enum JobEvent {
    Started {
        job_id: u64,
        kind: JobKind,
    },
    Progress {
        job_id: u64,
        kind: JobKind,
        stage: String,
        percent: i32,
        message: String,
    },
    LogLine {
        job_id: u64,
        line: String,
    },
    EnvironmentDoctorReady {
        job_id: u64,
        report: EnvironmentDoctorReport,
        env_info: L4d2EnvironmentInfo,
    },
    UnityAvatarsDiscovered {
        job_id: u64,
        project_path: PathBuf,
        avatars: Vec<UnityProjectAvatarInfo>,
    },
    AvatarImported {
        job_id: u64,
        input_path: PathBuf,
        scene: Box<AvatarScene>,
        inspect: AvatarInspectResult,
        preflight: PreFlightDiagnosticsReport,
        conflicts: Vec<AddonConflictEntry>,
    },
    PreflightAnalysisReady {
        job_id: u64,
        preflight: PreFlightDiagnosticsReport,
        conflicts: Vec<AddonConflictEntry>,
    },
    LivePreviewCompiled {
        job_id: u64,
        report: LivePreviewCompileReport,
    },
    SingleVpkCompleted {
        job_id: u64,
        report: ConversionReport,
        installed_path: Option<PathBuf>,
    },
    RosterBatchCompleted {
        job_id: u64,
        report: BatchConversionReport,
    },
    StandaloneVoiceVpkCompleted {
        job_id: u64,
        report: StandaloneVoiceVpkReport,
        installed_path: Option<PathBuf>,
    },
    VpkInstalled {
        job_id: u64,
        dest_path: PathBuf,
    },
    Failed {
        job_id: u64,
        kind: JobKind,
        error: String,
    },
}

/// Dedicated `mpsc` background worker queue driving heavy I/O and MDL compilation jobs.
pub struct BackgroundJobManager {
    cmd_tx: Sender<(u64, JobCommand)>,
    evt_rx: Receiver<JobEvent>,
    cancel_flag: Arc<AtomicBool>,
    live_cache: Arc<Mutex<LivePreviewCompileCache>>,
    next_job_id: u64,
    active_job: Option<(u64, JobKind)>,
}

impl Default for BackgroundJobManager {
    fn default() -> Self {
        Self::new()
    }
}

impl BackgroundJobManager {
    pub fn new() -> Self {
        let (cmd_tx, cmd_rx) = mpsc::channel::<(u64, JobCommand)>();
        let (evt_tx, evt_rx) = mpsc::channel::<JobEvent>();
        let cancel_flag = Arc::new(AtomicBool::new(false));
        let live_cache = Arc::new(Mutex::new(LivePreviewCompileCache::new()));

        let worker_cancel = Arc::clone(&cancel_flag);
        let worker_cache = Arc::clone(&live_cache);
        std::thread::Builder::new()
            .name("manikin-bg-jobs".into())
            .spawn(move || {
                while let Ok((job_id, cmd)) = cmd_rx.recv() {
                    worker_cancel.store(false, Ordering::Release);
                    let mut cache_guard = worker_cache
                        .lock()
                        .unwrap_or_else(|poisoned| poisoned.into_inner());
                    execute_command(job_id, cmd, &mut cache_guard, &worker_cancel, |evt| {
                        let _ = evt_tx.send(evt);
                    });
                }
            })
            .expect("spawn manikin background job thread");

        Self {
            cmd_tx,
            evt_rx,
            cancel_flag,
            live_cache,
            next_job_id: 1,
            active_job: None,
        }
    }

    /// Enqueues `cmd` for asynchronous execution on the worker thread and returns its `job_id`.
    pub fn submit(&mut self, cmd: JobCommand) -> u64 {
        let job_id = self.next_job_id;
        self.next_job_id = self.next_job_id.wrapping_add(1).max(1);
        let kind = cmd.kind();
        self.active_job = Some((job_id, kind));
        let _ = self.cmd_tx.send((job_id, cmd));
        job_id
    }

    /// Signals cancellation to the currently running job (if it supports cancellation).
    pub fn cancel_current(&self) {
        self.cancel_flag.store(true, Ordering::Release);
    }

    /// Clears the incremental live-preview VTF/MDL cache (e.g. when loading a new avatar).
    pub fn clear_live_preview_cache(&self) {
        if let Ok(mut guard) = self.live_cache.lock() {
            guard.clear();
        }
    }

    pub fn active_job(&self) -> Option<(u64, JobKind)> {
        self.active_job
    }

    pub fn is_busy(&self) -> bool {
        self.active_job.is_some()
    }

    /// Drains all pending [`JobEvent`]s emitted by the worker thread without blocking.
    pub fn poll(&mut self) -> Vec<JobEvent> {
        let mut events = Vec::new();
        while let Ok(evt) = self.evt_rx.try_recv() {
            match &evt {
                JobEvent::Started { job_id, kind } => {
                    self.active_job = Some((*job_id, *kind));
                }
                JobEvent::EnvironmentDoctorReady { job_id, .. }
                | JobEvent::UnityAvatarsDiscovered { job_id, .. }
                | JobEvent::AvatarImported { job_id, .. }
                | JobEvent::PreflightAnalysisReady { job_id, .. }
                | JobEvent::LivePreviewCompiled { job_id, .. }
                | JobEvent::SingleVpkCompleted { job_id, .. }
                | JobEvent::RosterBatchCompleted { job_id, .. }
                | JobEvent::StandaloneVoiceVpkCompleted { job_id, .. }
                | JobEvent::VpkInstalled { job_id, .. }
                | JobEvent::Failed { job_id, .. } => {
                    if self.active_job.map(|(id, _)| id) == Some(*job_id) {
                        self.active_job = None;
                    }
                }
                JobEvent::Progress { .. } | JobEvent::LogLine { .. } => {}
            }
            events.push(evt);
        }
        events
    }

    /// Executes a [`JobCommand`] synchronously and returns every emitted [`JobEvent`].
    /// Intended for deterministic unit tests and offline verification scripts.
    pub fn run_command_blocking(
        job_id: u64,
        cmd: JobCommand,
        live_cache: &mut LivePreviewCompileCache,
        cancel_flag: &AtomicBool,
    ) -> Vec<JobEvent> {
        let mut out = Vec::new();
        execute_command(job_id, cmd, live_cache, cancel_flag, |evt| out.push(evt));
        out
    }
}

fn execute_command<F>(
    job_id: u64,
    cmd: JobCommand,
    live_cache: &mut LivePreviewCompileCache,
    cancel_flag: &AtomicBool,
    mut emit: F,
) where
    F: FnMut(JobEvent),
{
    let kind = cmd.kind();
    emit(JobEvent::Started { job_id, kind });

    match cmd {
        JobCommand::RunEnvironmentDoctor {
            lang,
            unity_project_path,
            custom_unity_exe_path,
            custom_l4d2_root,
            custom_nekomdl_path,
            probe_addons_write,
        } => {
            emit(JobEvent::Progress {
                job_id,
                kind,
                stage: tr(lang, TrKey::ToolbarEnvironmentDoctor).to_owned(),
                percent: 25,
                message: tr(lang, TrKey::ToolbarEnvironmentDoctor).to_owned(),
            });
            let report = EnvironmentDoctor::diagnose(
                lang,
                unity_project_path.as_deref(),
                custom_unity_exe_path.as_deref(),
                custom_l4d2_root.as_deref(),
                custom_nekomdl_path.as_deref(),
                probe_addons_write,
            );
            let converter = ManikinConverter::with_language(lang);
            let env_info = converter.detect_environment(
                custom_l4d2_root.as_deref().and_then(|p| p.to_str()),
                custom_nekomdl_path.as_deref().and_then(|p| p.to_str()),
            );
            emit(JobEvent::Progress {
                job_id,
                kind,
                stage: tr(lang, TrKey::ConvStageDone).to_owned(),
                percent: 100,
                message: report.headline.clone(),
            });
            emit(JobEvent::EnvironmentDoctorReady {
                job_id,
                report,
                env_info,
            });
        }

        JobCommand::DiscoverUnityAvatars { project_path } => {
            let avatars = UnityAutoBakeService::discover_avatars_fast(&project_path);
            emit(JobEvent::UnityAvatarsDiscovered {
                job_id,
                project_path,
                avatars,
            });
        }

        JobCommand::ImportAvatar {
            lang,
            input_path,
            entry_id,
            custom_unity_exe_path,
            force_rebake,
            options,
            l4d2_addons_dir,
        } => {
            let file_name = input_path
                .file_name()
                .and_then(|n| n.to_str())
                .unwrap_or("avatar");
            let load_msg = tr_fmt(lang, TrKey::ConvMsgLoadingAvatar, &[("name", file_name)]);
            emit(JobEvent::Progress {
                job_id,
                kind,
                stage: tr(lang, TrKey::ConvStageImport).to_owned(),
                percent: 15,
                message: load_msg.clone(),
            });
            emit(JobEvent::LogLine {
                job_id,
                line: load_msg,
            });

            let converter = ManikinConverter::with_language(lang);
            match converter.load_scene(
                &input_path,
                entry_id.as_deref(),
                custom_unity_exe_path.as_deref(),
                force_rebake,
            ) {
                Ok(scene) => {
                    emit(JobEvent::Progress {
                        job_id,
                        kind,
                        stage: tr(lang, TrKey::PanelPreflightDiagnostics).to_owned(),
                        percent: 70,
                        message: scene.name.clone(),
                    });
                    let inspect = converter.inspect_scene(&scene);
                    let preflight = converter.preflight_diagnostics(
                        &scene,
                        None,
                        &options,
                        l4d2_addons_dir.as_deref(),
                        None,
                    );
                    let conflicts = converter.scan_addon_conflicts(
                        l4d2_addons_dir.as_deref(),
                        options.target_survivor,
                        None,
                    );
                    emit(JobEvent::Progress {
                        job_id,
                        kind,
                        stage: tr(lang, TrKey::ConvStageDone).to_owned(),
                        percent: 100,
                        message: format!(
                            "{} ({} tris, {} bones)",
                            inspect.avatar_name, inspect.total_triangles, inspect.total_bones
                        ),
                    });
                    emit(JobEvent::AvatarImported {
                        job_id,
                        input_path,
                        scene: Box::new(scene),
                        inspect,
                        preflight,
                        conflicts,
                    });
                }
                Err(error) => {
                    emit(JobEvent::LogLine {
                        job_id,
                        line: error.clone(),
                    });
                    emit(JobEvent::Failed {
                        job_id,
                        kind,
                        error,
                    });
                }
            }
        }

        JobCommand::RunPreflightAnalysis {
            lang,
            scene,
            options,
            l4d2_addons_dir,
            ignore_vpk_path,
        } => {
            let converter = ManikinConverter::with_language(lang);
            let preflight = converter.preflight_diagnostics(
                &scene,
                None,
                &options,
                l4d2_addons_dir.as_deref(),
                ignore_vpk_path.as_deref(),
            );
            let conflicts = converter.scan_addon_conflicts(
                l4d2_addons_dir.as_deref(),
                options.target_survivor,
                ignore_vpk_path.as_deref(),
            );
            emit(JobEvent::PreflightAnalysisReady {
                job_id,
                preflight,
                conflicts,
            });
        }

        JobCommand::CompileLivePreview {
            lang,
            scene,
            options,
            sandbox_dir,
        } => {
            let converter = ManikinConverter::with_language(lang);
            let mut on_progress = |p: ConversionProgress| {
                emit(JobEvent::Progress {
                    job_id,
                    kind,
                    stage: p.stage,
                    percent: p.percent,
                    message: p.message,
                });
            };
            let report = converter.compile_for_live_preview(
                &scene,
                &options,
                &sandbox_dir,
                Some(live_cache),
                Some(&mut on_progress),
                Some(cancel_flag),
            );
            if !report.compiler_log.trim().is_empty() {
                emit(JobEvent::LogLine {
                    job_id,
                    line: report.compiler_log.clone(),
                });
            }
            emit(JobEvent::LivePreviewCompiled { job_id, report });
        }

        JobCommand::ConvertSingleVpk {
            lang,
            scene,
            output_vpk_path,
            options,
            install_to_addons,
        } => {
            let converter = ManikinConverter::with_language(lang);
            let mut on_progress = |p: ConversionProgress| {
                let line = format!("[{:>3}%] {}: {}", p.percent, p.stage, p.message);
                emit(JobEvent::LogLine { job_id, line });
                emit(JobEvent::Progress {
                    job_id,
                    kind,
                    stage: p.stage,
                    percent: p.percent,
                    message: p.message,
                });
            };
            let report = converter.convert_scene(
                &scene,
                &output_vpk_path,
                &options,
                Some(&mut on_progress),
                Some(cancel_flag),
            );
            if !report.compiler_log.trim().is_empty() {
                emit(JobEvent::LogLine {
                    job_id,
                    line: report.compiler_log.clone(),
                });
            }
            let mut installed_path = None;
            if report.success && install_to_addons && !report.output_vpk_path.is_empty() {
                match converter.install_vpk_to_addons(
                    &report.output_vpk_path,
                    options.custom_l4d2_root_path.as_deref(),
                    true,
                ) {
                    Ok(dest) => {
                        emit(JobEvent::LogLine {
                            job_id,
                            line: format!("Installed VPK -> {}", dest.display()),
                        });
                        installed_path = Some(dest);
                    }
                    Err(err) => {
                        emit(JobEvent::LogLine {
                            job_id,
                            line: format!("Install to addons failed: {err}"),
                        });
                    }
                }
            }
            emit(JobEvent::SingleVpkCompleted {
                job_id,
                report,
                installed_path,
            });
        }

        JobCommand::ConvertAllEight {
            lang,
            scene,
            output_dir,
            base_file_name,
            options,
            install_to_addons,
        } => {
            let converter = ManikinConverter::with_language(lang);
            let mut on_progress = |p: ConversionProgress| {
                let line = format!("[{:>3}%] {}: {}", p.percent, p.stage, p.message);
                emit(JobEvent::LogLine { job_id, line });
                emit(JobEvent::Progress {
                    job_id,
                    kind,
                    stage: p.stage,
                    percent: p.percent,
                    message: p.message,
                });
            };
            let report = converter.convert_all_survivors(
                &scene,
                &output_dir,
                base_file_name.as_deref(),
                &options,
                Some(&mut on_progress),
                Some(cancel_flag),
            );
            if install_to_addons {
                for single in &report.reports {
                    if single.success && !single.output_vpk_path.is_empty() {
                        match converter.install_vpk_to_addons(
                            &single.output_vpk_path,
                            options.custom_l4d2_root_path.as_deref(),
                            true,
                        ) {
                            Ok(dest) => emit(JobEvent::LogLine {
                                job_id,
                                line: format!("Installed VPK -> {}", dest.display()),
                            }),
                            Err(err) => emit(JobEvent::LogLine {
                                job_id,
                                line: format!("Install to addons failed: {err}"),
                            }),
                        }
                    }
                }
            }
            emit(JobEvent::RosterBatchCompleted { job_id, report });
        }

        JobCommand::ConvertRosterBatch {
            lang,
            items,
            output_dir,
            install_to_addons,
        } => {
            let converter = ManikinConverter::with_language(lang);
            let mut on_progress = |p: ConversionProgress| {
                let line = format!("[{:>3}%] {}: {}", p.percent, p.stage, p.message);
                emit(JobEvent::LogLine { job_id, line });
                emit(JobEvent::Progress {
                    job_id,
                    kind,
                    stage: p.stage,
                    percent: p.percent,
                    message: p.message,
                });
            };
            let report = converter.convert_roster(
                &items,
                &output_dir,
                install_to_addons,
                Some(&mut on_progress),
                Some(cancel_flag),
            );
            emit(JobEvent::RosterBatchCompleted { job_id, report });
        }

        JobCommand::ExportStandaloneVoiceVpk {
            lang,
            survivor,
            preset,
            custom_voice_dir,
            output_vpk_path,
            title,
            voice_pack_zip_override,
            voice_cache_dir_override,
            verify_hash,
            install_to_addons,
            custom_l4d2_root,
        } => {
            emit(JobEvent::Progress {
                job_id,
                kind,
                stage: tr(lang, TrKey::ConvStageVoice).to_owned(),
                percent: 30,
                message: tr(lang, TrKey::ConvMsgBundlingVoicePack).to_owned(),
            });
            let report = if let Some(ref custom_dir) = custom_voice_dir {
                build_standalone_custom_voice_vpk(
                    survivor,
                    custom_dir,
                    &output_vpk_path,
                    title.as_deref(),
                    &VoicePackBuildOptions::default(),
                )
            } else {
                build_standalone_voice_vpk(
                    survivor,
                    preset,
                    &output_vpk_path,
                    title.as_deref(),
                    voice_pack_zip_override.as_deref(),
                    voice_cache_dir_override.as_deref(),
                    verify_hash,
                    &VoicePackBuildOptions::default(),
                    lang,
                )
            };
            let mut installed_path = None;
            if report.success && install_to_addons {
                let converter = ManikinConverter::with_language(lang);
                if let Ok(dest) = converter.install_vpk_to_addons(
                    &report.output_vpk_path,
                    custom_l4d2_root.as_deref(),
                    true,
                ) {
                    installed_path = Some(dest);
                }
            }
            emit(JobEvent::Progress {
                job_id,
                kind,
                stage: tr(lang, TrKey::ConvStageDone).to_owned(),
                percent: 100,
                message: report.output_vpk_path.clone(),
            });
            emit(JobEvent::StandaloneVoiceVpkCompleted {
                job_id,
                report,
                installed_path,
            });
        }

        JobCommand::InstallVpkToAddons {
            lang,
            vpk_path,
            custom_l4d2_root,
            overwrite,
        } => {
            let converter = ManikinConverter::with_language(lang);
            match converter.install_vpk_to_addons(
                &vpk_path,
                custom_l4d2_root.as_deref(),
                overwrite,
            ) {
                Ok(dest_path) => {
                    emit(JobEvent::LogLine {
                        job_id,
                        line: format!("Installed VPK -> {}", dest_path.display()),
                    });
                    emit(JobEvent::VpkInstalled { job_id, dest_path });
                }
                Err(error) => {
                    emit(JobEvent::Failed {
                        job_id,
                        kind,
                        error,
                    });
                }
            }
        }
    }
}
