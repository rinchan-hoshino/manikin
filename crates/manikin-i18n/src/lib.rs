//! Compile-time exhaustive 4-language localization (`en`, `zh-CN`, `zh-TW`, `ja`) for Manikin.
//!
//! Asset-internal matching lexicons (bone names, blendshapes, shader keywords) are strictly
//! kept outside this crate and are never translated with UI language changes.

mod catalog;

use serde::{Deserialize, Deserializer, Serialize, Serializer};
use std::fmt;

/// Concrete resolved UI language (never `Auto`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum ResolvedLanguage {
    En,
    ZhCn,
    ZhTw,
    Ja,
}

impl ResolvedLanguage {
    pub const ALL: [ResolvedLanguage; 4] = [
        ResolvedLanguage::En,
        ResolvedLanguage::ZhCn,
        ResolvedLanguage::ZhTw,
        ResolvedLanguage::Ja,
    ];

    pub const fn tag(self) -> &'static str {
        match self {
            Self::En => "en",
            Self::ZhCn => "zh-CN",
            Self::ZhTw => "zh-TW",
            Self::Ja => "ja",
        }
    }

    pub const fn native_label(self) -> &'static str {
        match self {
            Self::En => "English",
            Self::ZhCn => "简体中文",
            Self::ZhTw => "繁體中文",
            Self::Ja => "日本語",
        }
    }

    pub fn from_tag(raw: &str) -> Option<Self> {
        let norm = raw.trim().replace('_', "-").to_ascii_lowercase();
        let norm = norm.split('.').next().unwrap_or(&norm);
        let norm = norm.split('@').next().unwrap_or(norm);
        match norm {
            "en" | "en-us" | "en-gb" | "en-au" | "en-ca" => Some(Self::En),
            "zh-cn" | "zh-hans" | "zh-sg" | "zh-hans-cn" | "zh-hans-sg" | "zh" => Some(Self::ZhCn),
            "zh-tw" | "zh-hant" | "zh-hk" | "zh-mo" | "zh-hant-tw" | "zh-hant-hk"
            | "zh-hant-mo" => Some(Self::ZhTw),
            "ja" | "ja-jp" => Some(Self::Ja),
            _ if norm.starts_with("en-") => Some(Self::En),
            _ if norm.starts_with("zh-hant")
                || norm.starts_with("zh-tw")
                || norm.starts_with("zh-hk")
                || norm.starts_with("zh-mo") =>
            {
                Some(Self::ZhTw)
            }
            _ if norm.starts_with("zh-") => Some(Self::ZhCn),
            _ if norm.starts_with("ja-") => Some(Self::Ja),
            _ => None,
        }
    }

    /// Maps a Windows `LANGID` (from `GetUserDefaultUILanguage`) to a `ResolvedLanguage`.
    pub const fn from_windows_lang_id(lang_id: u16) -> Self {
        let primary = lang_id & 0x03FF;
        let sub = (lang_id >> 10) & 0x003F;
        match primary {
            // LANG_CHINESE (0x04)
            0x04 => match sub {
                // SUBLANG_CHINESE_TRADITIONAL (0x01), HONGKONG (0x03), MACAU (0x05)
                0x01 | 0x03 | 0x05 => Self::ZhTw,
                // SUBLANG_CHINESE_SIMPLIFIED (0x02), SINGAPORE (0x04), etc.
                _ => Self::ZhCn,
            },
            // LANG_JAPANESE (0x11)
            0x11 => Self::Ja,
            _ => Self::En,
        }
    }
}

/// User-selectable UI language preference persisted in `workspace-profile.json` and `--lang`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub enum UiLanguage {
    #[default]
    Auto,
    En,
    ZhCn,
    ZhTw,
    Ja,
}

impl UiLanguage {
    pub const ALL: [UiLanguage; 5] = [
        UiLanguage::Auto,
        UiLanguage::En,
        UiLanguage::ZhCn,
        UiLanguage::ZhTw,
        UiLanguage::Ja,
    ];

    pub const fn tag(self) -> &'static str {
        match self {
            Self::Auto => "auto",
            Self::En => "en",
            Self::ZhCn => "zh-CN",
            Self::ZhTw => "zh-TW",
            Self::Ja => "ja",
        }
    }

    pub const fn native_label(self) -> &'static str {
        match self {
            Self::Auto => "Auto",
            Self::En => "English",
            Self::ZhCn => "简体中文",
            Self::ZhTw => "繁體中文",
            Self::Ja => "日本語",
        }
    }

    pub fn from_tag(raw: &str) -> Option<Self> {
        let trimmed = raw.trim();
        if trimmed.eq_ignore_ascii_case("auto")
            || trimmed.eq_ignore_ascii_case("system")
            || trimmed.is_empty()
        {
            return Some(Self::Auto);
        }
        ResolvedLanguage::from_tag(trimmed).map(|r| match r {
            ResolvedLanguage::En => Self::En,
            ResolvedLanguage::ZhCn => Self::ZhCn,
            ResolvedLanguage::ZhTw => Self::ZhTw,
            ResolvedLanguage::Ja => Self::Ja,
        })
    }

    pub fn resolve(self) -> ResolvedLanguage {
        match self {
            Self::Auto => detect_system_language(),
            Self::En => ResolvedLanguage::En,
            Self::ZhCn => ResolvedLanguage::ZhCn,
            Self::ZhTw => ResolvedLanguage::ZhTw,
            Self::Ja => ResolvedLanguage::Ja,
        }
    }

    pub fn resolve_with_system(self, system: ResolvedLanguage) -> ResolvedLanguage {
        match self {
            Self::Auto => system,
            Self::En => ResolvedLanguage::En,
            Self::ZhCn => ResolvedLanguage::ZhCn,
            Self::ZhTw => ResolvedLanguage::ZhTw,
            Self::Ja => ResolvedLanguage::Ja,
        }
    }
}

impl fmt::Display for UiLanguage {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.tag())
    }
}

impl Serialize for UiLanguage {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_str(self.tag())
    }
}

impl<'de> Deserialize<'de> for UiLanguage {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let s = String::deserialize(deserializer)?;
        Ok(UiLanguage::from_tag(&s).unwrap_or(UiLanguage::Auto))
    }
}

/// Detects the current OS preferred UI language.
/// On Windows, queries `GetUserDefaultUILanguage()` via `kernel32`.
/// On Unix/macOS, inspects `LC_ALL`, `LC_MESSAGES`, and `LANG`.
pub fn detect_system_language() -> ResolvedLanguage {
    #[cfg(windows)]
    {
        #[link(name = "kernel32")]
        extern "system" {
            fn GetUserDefaultUILanguage() -> u16;
        }
        // SAFETY: Win32 `GetUserDefaultUILanguage` takes no pointers and returns a u16 LANGID.
        let lang_id = unsafe { GetUserDefaultUILanguage() };
        ResolvedLanguage::from_windows_lang_id(lang_id)
    }

    #[cfg(not(windows))]
    {
        for var in ["LC_ALL", "LC_MESSAGES", "LANG"] {
            if let Ok(val) = std::env::var(var) {
                if let Some(lang) = ResolvedLanguage::from_tag(&val) {
                    return lang;
                }
            }
        }
        ResolvedLanguage::En
    }
}

/// Maps a list of BCP-47 preferred language tags (e.g. from Windows `GetUserPreferredUILanguages`)
/// to the first matching `ResolvedLanguage`, falling back to `En`.
pub fn resolve_preferred_language_tags<I, S>(tags: I) -> ResolvedLanguage
where
    I: IntoIterator<Item = S>,
    S: AsRef<str>,
{
    for tag in tags {
        if let Some(lang) = ResolvedLanguage::from_tag(tag.as_ref()) {
            return lang;
        }
    }
    ResolvedLanguage::En
}

/// Compile-time exhaustive translation key enum covering all Manikin UI, diagnostics,
/// voice presets, poses, animations, portrait studio, updater, and CLI strings.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum TrKey {
    // App chrome & navigation
    AppTitle,
    AppSubtitle,
    ToolbarSelectUnityProject,
    ToolbarDiagnosticsAndLogs,
    ToolbarEnvironmentDoctor,
    ToolbarExportVpk,
    ToolbarInstallToL4d2Addons,
    ToolbarBatchExportRoster,
    ToolbarLanguageLabel,
    ToolbarLanguageAuto,

    // Workbench panels
    PanelSourceAvatar,
    PanelSurvivorRoster,
    PanelPartsAndBodygroups,
    PanelRetargetAndHeight,
    PanelPhysicsAndJiggle,
    PanelMaterialsAndShaders,
    PanelVoicePack,
    PanelVguiPortraitStudio,
    PanelViewport3d,
    PanelPreflightDiagnostics,
    PanelAddonConflicts,
    PanelCompilerOutput,

    // Source & Avatar actions
    BtnBrowseUnityProject,
    BtnRefreshAvatars,
    BtnCancel,
    BtnResetDefaults,
    BtnApply,
    BtnSavePreset,
    BtnNewRosterPreset,
    BtnDuplicateRosterPreset,
    BtnRenameRosterPreset,
    BtnDeleteRosterPreset,
    DefaultRosterPresetName,
    LabelNoAvatarLoaded,
    LabelAvatarEntry,
    LabelAddonTitle,
    LabelAddonAuthor,
    LabelAddonDescription,
    LabelTargetSurvivor,

    // Parts & bodygroups
    PartModeAlwaysVisible,
    PartModeHidden,
    PartModeBodygroupToggle,
    LabelFirstPersonArms,
    LabelIncludeInFirstPerson,
    LabelBodygroupGroup,
    LabelBodygroupOption,
    LabelIncludeBlankState,

    // Retarget & height options
    OptMatchReferenceHeight,
    OptUniformMedianHeight,
    OptHeightScale,
    OptGroundOffsetInches,
    OptArmFoldAngle,
    OptEnableProportionTrick,
    OptEnableJiggleBones,
    OptJiggleConeAngle,
    OptJiggleStiffness,
    OptJiggleDamping,
    OptMaxJiggleBones,
    OptSkirtThighBlend,
    OptUnlitSelfIllum,
    OptEnableAnimeLightwarp,
    OptEnableAlphaTestCutout,
    OptEnableOutline,
    OptGenerateFirstPersonArms,
    OptGenerateVguiIcons,
    OptMaxTextureSize,
    OptCompressTextures,

    // Viewport controls
    ViewportModeThirdPerson,
    ViewportModeFirstPerson,
    ViewportLightingIndoor,
    ViewportLightingOutdoor,
    ViewportShowSkeleton,
    ViewportShowCollisionCage,
    ViewportShowJiggleCones,
    ViewportPlayAnimation,
    ViewportPauseAnimation,
    ViewportFacialFlexes,
    ViewportResetCamera,

    // Voice presets (None + 8 curated presets)
    VoicePresetNoneName,
    VoicePresetNoneDesc,
    VoicePresetSoftLoliName,
    VoicePresetSoftLoliDesc,
    VoicePresetGenkiGirlName,
    VoicePresetGenkiGirlDesc,
    VoicePresetCoolGirlName,
    VoicePresetCoolGirlDesc,
    VoicePresetMatureSisterName,
    VoicePresetMatureSisterDesc,
    VoicePresetBrightBoyName,
    VoicePresetBrightBoyDesc,
    VoicePresetFreshYouthName,
    VoicePresetFreshYouthDesc,
    VoicePresetCalmMaleName,
    VoicePresetCalmMaleDesc,
    VoicePresetNeutralVoiceName,
    VoicePresetNeutralVoiceDesc,
    VoiceBtnPreview,
    VoiceBtnStopPreview,
    VoiceBtnDownloadCache,
    VoiceBtnExportStandaloneVpk,
    VoiceOptEmbedInCharacterVpk,
    VoiceStatusCached,
    VoiceStatusNotDownloaded,
    VoiceStatusDownloading,
    VoiceStatusReady,

    // Environment Doctor (checks, statuses, actions, details)
    EnvStatusPass,
    EnvStatusWarn,
    EnvStatusFail,
    EnvHeadlinePass,
    EnvHeadlineWarning,
    EnvHeadlineError,
    EnvCheckSteamL4d2Title,
    EnvCheckSteamL4d2Desc,
    EnvCheckCompilerTitle,
    EnvCheckCompilerDesc,
    EnvCheckUnityEditorTitle,
    EnvCheckUnityEditorDesc,
    EnvCheckVrcSdkTitle,
    EnvCheckUnityLockfileTitle,
    EnvCheckAddonsWritableTitle,
    EnvCheckAddonsWritableDesc,
    EnvCheckGpuD3d11Title,
    EnvCheckGpuD3d11Desc,
    EnvCheckProfileCacheTitle,
    EnvCheckProfileCacheDesc,
    EnvActionLocateUnity,
    EnvActionLocateL4d2,
    EnvActionLocateUnityProject,
    EnvActionOpenUnityGuide,
    EnvActionOpenAddonsFolder,
    EnvActionRetryCheck,
    EnvUnityReadySummary,
    EnvUnityReadyWithVerSummary,
    EnvUnityReadyDetail,
    EnvUnityNon2022Summary,
    EnvUnityNon2022Detail,
    EnvUnityMissingSummary,
    EnvUnityMissingDetail,
    EnvVrcSdkWaitingSummary,
    EnvVrcSdkWaitingDetail,
    EnvVrcSdkFoundSummary,
    EnvVrcSdkFoundDetail,
    EnvVrcSdkMissingSummary,
    EnvVrcSdkMissingDetail,
    EnvLockfileReadySummary,
    EnvLockfileReadyDetail,
    EnvLockfileConnectedSummary,
    EnvLockfileConnectedPidSummary,
    EnvLockfileConnectedDetail,
    EnvLockfileBusySummary,
    EnvLockfileBusyDetail,
    EnvLockfileIdleDetail,
    EnvL4d2FoundSummary,
    EnvL4d2FoundDetail,
    EnvL4d2MissingSummary,
    EnvL4d2MissingDetail,
    EnvAddonsWaitingSummary,
    EnvAddonsWaitingDetail,
    EnvAddonsWritableSummary,
    EnvAddonsWritableDetail,
    EnvAddonsUnwritableSummary,
    EnvAddonsUnwritableDetail,
    EnvCompilerNekoSummary,
    EnvCompilerNekoDetail,
    EnvCompilerStudioSummary,
    EnvCompilerStudioDetail,
    EnvCompilerMissingSummary,
    EnvCompilerMissingDetail,

    // Diagnostics & Addon conflict scanner templates
    DiagSeverityInfo,
    DiagSeverityWarning,
    DiagSeverityError,
    DiagHeadlinePass,
    DiagHeadlineWarning,
    DiagHeadlineError,
    DiagSummaryTemplate,
    DiagNoActionNeeded,
    DiagActionFocus3p,
    DiagActionFocus1pRifle,
    DiagActionFocus1pPistol,
    DiagActionFocus1pMelee,
    DiagActionFocusFace,
    DiagActionOpenAddons,
    DiagActionRebakeUnity,
    DiagTriangleCountWarning,
    DiagTriangleCountCause,
    DiagTriangleCountFix,
    DiagBoneCountCollapseInfo,
    DiagBoneLimitExceededTitle,
    DiagBoneLimitExceededDesc,
    DiagBoneLimitExceededCause,
    DiagBoneLimitExceededFix,
    DiagBoneLimitNearTitle,
    DiagBoneLimitNearDesc,
    DiagBoneLimitNearCause,
    DiagBoneLimitNearFix,
    DiagBoneLimitOkTitle,
    DiagBoneLimitOkDesc,
    DiagBoneLimitOkCause,
    DiagBoneLimitOkFix,
    DiagMissingHumanoidBonesError,
    DiagMissingHumanoidBonesTitle,
    DiagMissingHumanoidBonesCause,
    DiagMissingHumanoidBonesFix,
    DiagZeroWeightVertsTitle,
    DiagZeroWeightVertsDesc,
    DiagZeroWeightVertsCause,
    DiagZeroWeightVertsFix,
    DiagDegenerateTrisTitle,
    DiagDegenerateTrisDesc,
    DiagDegenerateTrisCause,
    DiagDegenerateTrisFix,
    DiagSkinningOkTitle,
    DiagSkinningOkDesc,
    DiagSkinningOkCause,
    DiagSkinningOkFix,
    DiagScaleAbnormalTitle,
    DiagScaleAbnormalDesc,
    DiagScaleAbnormalCause,
    DiagScaleAbnormalFix,
    DiagFacialOkTitle,
    DiagFacialOkDesc,
    DiagFacialOkCause,
    DiagFacialMissingTitle,
    DiagFacialMissingDesc,
    DiagFacialMissingCause,
    DiagFacialMissingFix,
    DiagFpDisabledTitle,
    DiagFpDisabledDesc,
    DiagFpDisabledCause,
    DiagFpDisabledFix,
    DiagFpEmptyTitle,
    DiagFpEmptyDesc,
    DiagFpEmptyCause,
    DiagFpEmptyFix,
    DiagFpOpenCuffTitle,
    DiagFpOpenCuffDesc,
    DiagFpOpenCuffCause,
    DiagFpOpenCuffFix,
    DiagFpViewClearTitle,
    DiagFpViewClearDesc,
    DiagFpViewClearCause,
    DiagMissingTexturesWarning,
    DiagMatMissingTexTitle,
    DiagMatMissingTexCause,
    DiagMatMissingTexFix,
    DiagMatBlackAlphaTitle,
    DiagMatBlackAlphaDesc,
    DiagMatBlackAlphaCause,
    DiagMatBlackAlphaFix,
    DiagMatOversizedTitle,
    DiagMatOversizedDesc,
    DiagMatOversizedCause,
    DiagMatOversizedFix,
    DiagMatTranslucentTitle,
    DiagMatTranslucentDesc,
    DiagMatTranslucentCause,
    DiagMatTranslucentFix,
    DiagStaleBridgeTitle,
    DiagStaleBridgeDesc,
    DiagStaleBridgeCause,
    DiagStaleBridgeFix,
    DiagMaterialsOkTitle,
    DiagMaterialsOkDesc,
    DiagMaterialsOkCause,
    DiagBodygroupLimitWarning,
    DiagPhysBoneSummaryInfo,
    DiagJiggleNoneTitle,
    DiagJiggleNoneDesc,
    DiagJiggleNoneCause,
    DiagJiggleNoneFix,
    DiagJiggleRestOobTitle,
    DiagJiggleRestOobDesc,
    DiagJiggleRestOobCause,
    DiagJiggleRestOobFix,
    DiagJiggleClippingTitle,
    DiagJiggleClippingDesc,
    DiagJiggleClippingCause,
    DiagJiggleClippingFix,
    DiagJiggleOkTitle,
    DiagJiggleOkDesc,
    DiagJiggleOkCause,
    DiagConflictDetectedWarning,
    DiagNoConflictsInfo,
    DiagScanComplete,
    DiagAddonsUnavailableTitle,
    DiagAddonsUnavailableDesc,
    DiagAddonsUnavailableCause,
    DiagAddonsUnavailableFix,
    DiagAddonNoConflictTitle,
    DiagAddonNoConflictCause,
    DiagAddonModelConflictTitle,
    DiagAddonModelConflictCause,
    DiagAddonModelConflictFix,
    DiagAddonAnimConflictTitle,
    DiagAddonAnimConflictDesc,
    DiagAddonAnimConflictCause,
    DiagAddonAnimConflictFix,
    DiagAddonFpArmsConflictTitle,
    DiagAddonFpArmsConflictDesc,
    DiagAddonFpArmsConflictCause,
    DiagAddonFpArmsConflictFix,

    // Animation categories
    AnimCatIdle,
    AnimCatMovement,
    AnimCatCombat,
    AnimCatInjured,
    AnimCatIncap,
    AnimCatGestures,
    AnimCatMelee,
    AnimCatCarry,
    AnimCatOther,

    // Source Engine animation catalog categories
    AnimCatAll,
    AnimCatCurated,
    AnimCatRiflePrimary,
    AnimCatPistolSecondary,
    AnimCatShotgunHeavy,
    AnimCatMeleeSwing,
    AnimCatMedicalItem,
    AnimCatMovementCrouchJump,
    AnimCatIncapHangPinned,
    AnimCatGestureOverlay,
    AnimCatOtherSequences,

    // Source Engine curated inspection presets
    AnimPresetBindPose,
    AnimPresetIdleRifle,
    AnimPresetRunRifle,
    AnimPresetCrouchRifle,
    AnimPresetIdlePistol,
    AnimPresetIdleShotgun,
    AnimPresetMeleeAxe,
    AnimPresetHealSelf,
    AnimPresetHealFriend,
    AnimPresetIncap,
    AnimPresetHang,
    AnimPresetPinned,

    // Builtin preview poses
    PoseBindPose,
    PosePistol,
    PoseRifle,
    PoseShotgun,
    PoseMelee,
    PoseMedkit,
    PoseCrouchRifle,
    PoseRunRifle,
    PoseWalkPistol,

    // VGUI Portrait Studio
    PortraitSourceAuto3d,
    PortraitSourceCaptured3d,
    PortraitSourceLocalImage,
    PortraitBgSurvivalColdSteel,
    PortraitBgWarmAmberBacklight,
    PortraitBgDeepTealNightFog,
    PortraitBgCrimsonAlert,
    PortraitBgSolidColor,
    PortraitBgTransparent,
    PortraitFrameStandardBust,
    PortraitFrameHeadCloseUp,
    PortraitFrameThreeQuarter,
    PortraitFrameCurrentViewport,
    PortraitBtnCapture3d,
    PortraitBtnChooseImage,
    PortraitOptUseCustomIncap,
    PortraitOptApplyIncapTint,
    PortraitLabelZoom,
    PortraitLabelPanX,
    PortraitLabelPanY,

    // Updater (GitHub Releases only)
    UpdaterChecking,
    UpdaterUpToDate,
    UpdaterAvailableTemplate,
    UpdaterDownloading,
    UpdaterVerifyingSha256,
    UpdaterReadyToRestart,
    UpdaterFailed,

    // CLI messages
    CliUsageHeader,
    CliEnvHeader,
    CliInspectHeader,
    CliConvertStarting,
    CliConvertSucceeded,
    CliConvertFailed,
    CliInvalidLanguage,
    CliInvalidSurvivor,
    CliInvalidVoicePreset,
    CliUsageTitle,
    CliUsageEnvLine,
    CliUsageInspectLine,
    CliUsageConvertLine,
    CliUsageGlobalLangHint,
    CliUsageConvertHelpHint,
    CliEnvUsage,
    CliInspectUsage,
    CliConvertUsage,
    CliErrorPrefix,
    CliUnknownCommand,
    CliUnknownOption,
    CliMissingOptionValue,
    CliMissingInputPath,
    CliMissingOutputPath,
    CliMissingOutputDirPath,
    CliInvalidNumber,
    CliInvalidHeightMode,
    CliInvalidPortraitBg,
    CliBadgeOk,
    CliBadgeWarn,
    CliBadgeFail,
    CliValueNotFound,
    CliValueNone,
    CliValueYes,
    CliValueNo,
    CliLabelResult,
    CliLabelSuccess,
    CliLabelFailed,
    CliEnvSteamRoot,
    CliEnvSteamLibraries,
    CliEnvL4d2Root,
    CliEnvL4d2Addons,
    CliEnvStudioMdl,
    CliEnvVpkExe,
    CliEnvNekoMdl,
    CliEnvCompileReady,
    CliEnvDoctorChecksHeader,
    CliEnvPathLabel,
    CliEnvDetailLabel,
    CliInspectAvatar,
    CliInspectFormat,
    CliInspectSource,
    CliInspectSelectedEntry,
    CliInspectBones,
    CliInspectBonesSummary,
    CliInspectGeometry,
    CliInspectGeometrySummary,
    CliInspectMaterials,
    CliInspectMaterialsSummary,
    CliInspectPackageEntries,
    CliInspectMeshParts,
    CliInspectMaterialsList,
    CliInspectSceneDiagnostics,
    CliInspectPreflightHeader,
    CliInspectPreflightCounts,
    CliInspectFixLabel,
    CliInspectAddonConflictsHeader,
    CliConvertSurvivor,
    CliConvertCompiler,
    CliConvertVoicePreset,
    CliConvertVoiceSummary,
    CliConvertBonesSummary,
    CliConvertGeometrySummary,
    CliConvertTextures,
    CliConvertTexturesSummary,
    CliConvertAutoAlign,
    CliConvertAutoAlignSummary,
    CliConvertOutputVpk,
    CliConvertOutputDir,
    CliConvertBasePrefix,
    CliConvertWorkDir,
    CliConvertInstalledTo,
    CliConvertWarningsHeader,
    CliConvertSharedWarningsHeader,
    CliConvertErrorsHeader,
    CliConvertCompilerLogHeader,
    CliConvertBatchResultSummary,
    CliConvertSkippedCompile,

    // Retargeting pipeline warnings & summary
    RetargetBodygroupLimitExceeded,
    RetargetConfiguredPartNotFound,
    RetargetBonesCollapsed,
    RetargetJiggleBonesCapped,
    RetargetSummaryTemplate,
    RetargetFirstPersonEnabled,
    RetargetFirstPersonDisabled,

    // Facial flex expression presets
    FlexPresetNone,
    FlexPresetSpeakAa,
    FlexPresetSpeakOh,
    FlexPresetSmile,
    FlexPresetBlink,
    FlexPresetPain,

    // 1P viewmodel weapons & actions
    VmWeaponDesertEagle,
    VmWeaponPistols,
    VmWeaponRifle,
    VmWeaponMedkit,
    VmWeaponSniper,
    VmActionIdle,
    VmActionDeploy,
    VmActionReload,

    // 3P holstered attachment slots
    AttachmentSlotPistol,
    AttachmentSlotPrimaryRifle,
    AttachmentSlotMedkit,
    AttachmentSlotPills,
    AttachmentSlotMolotov,

    // Converter pipeline stages, progress, warnings & errors
    ConvStageImport,
    ConvStageRetarget,
    ConvStageTextures,
    ConvStageVgui,
    ConvStageExport,
    ConvStageCompile,
    ConvStageVoice,
    ConvStagePack,
    ConvStageDone,
    ConvMsgLoadingAvatar,
    ConvMsgRetargeting,
    ConvMsgEncodingMaterials,
    ConvMsgEncodingSharedMaterials,
    ConvMsgEncodingSharedVgui,
    ConvMsgSyncingCachedMaterials,
    ConvMsgWritingSmdQc,
    ConvMsgCompilingSurvivor,
    ConvMsgCompilingViewmodel,
    ConvMsgSkippingCompile,
    ConvMsgBundlingVoicePack,
    ConvMsgPackingVpk,
    ConvMsgCreatedVpk,
    ConvMsgVmtHotReloaded,
    ConvMsgCompiledLivePreview,
    ConvMsgCompilingRosterItem,
    ConvMsgBatchSucceeded,
    ConvMsgBatchPartial,
    ConvMsgRosterSucceeded,
    ConvMsgRosterPartial,
    ConvErrL4d2NotFound,
    ConvErrAddonsDirNotFound,
    ConvErrOutputDirEmpty,
    ConvErrRosterEmpty,
    ConvErrCanceled,
    ConvErrBatchCanceled,
    ConvErrLivePreviewCanceled,
    ConvErrNoValidCompiler,
    ConvErrCustomCompilerMissing,
    ConvErrNekoMdlMissing,
    ConvErrStudioMdlMissing,
    ConvErrNeitherCompilerFound,
    ConvErrPropCompileFailed,
    ConvErrShimCompileFailed,
    ConvErrMainCompileFailed,
    ConvWarnVmCompileFailed,
    ConvErrUnknownFailure,
    ConvErrFailedTemplate,
    ConvErrBatchFailedTemplate,
    ConvErrLivePreviewFailedTemplate,
    ConvWarnTextureDecodeFailed,
    ConvWarnPortraitDecodeFailed,
    ConvWarnIncapPortraitDecodeFailed,
    ConvWarnVoicePackMissingCache,
    ConvWarnVoicePackInvalidCache,
    ConvWarnVoicePackBuildFailed,
    ConvErrVoicePackNotFound,
    ConvErrVpkInstallLocked,
    ConvErrVpkInstallPermission,

    // Stage 4C Studio Workbench UI labels
    UiHeaderOpenUnityProject,
    UiHeaderRosterMatrix,
    UiHeaderCheckUpdates,
    UiHeaderUpdateNow,
    UiLabelHeightMode,
    UiHeightModeMatchSurvivor,
    UiHeightModeUniformMedian,
    UiHeightModeCustomScale,
    UiLabelOutlineWidth,
    UiOptExport1pVArms,
    UiOptCullHiddenBody,
    UiVoiceBtnAudition,
    UiVoiceStatusBundledIntoVpk,
    UiVoiceStatusPlaying,
    UiVoiceStatusError,
    UiSectionAddonMetadata,
    UiLabelAddonVersion,
    UiViewportMode3pOrbit,
    UiViewportMode1pWeapon,
    UiViewportWeaponLabel,
    UiViewportActionLabel,
    UiViewportLightingStudioIndoor,
    UiViewportLightingOutdoor,
    UiViewportToggleCage72,
    UiViewportToggleSkeleton,
    UiViewportToggleAttachments,
    UiViewportToggleJiggleCones,
    UiViewportToggleWireframe,
    UiViewportResetView,
    UiViewportFocusHead,
    UiViewportAnimCategory,
    UiViewportAnimSearchPlaceholder,
    UiViewportAnimSequence,
    UiViewportAnimSpeed,
    UiViewportBodygroups,
    UiViewportFacialFlexesVta,
    UiViewportEmptyHint,
    UiViewport1pMissingEyebrow,
    UiViewport1pMissingTitle,
    UiViewport1pMissingBody,
    UiViewport1pMissingLocateBtn,
    UiViewport1pMissingBack3pBtn,
    UiViewport1pMissingInvalidDirPrefix,
    UiTabVguiPortraits,
    UiTabDiagnosticsConflicts,
    UiTabEnvironment,
    UiTabBuildLog,
    UiPortraitBackdropPreset,
    UiPortraitCustomColor,
    UiPortraitResetFraming,
    UiPortraitRestoreAuto3d,
    UiPortraitReplaceHudPanel,
    UiPortraitFollowMain,
    UiPortraitReplaceIncap,
    UiPortraitClearOverride,
    UiPortraitSlotHudPanel,
    UiPortraitSlotIncap,
    UiPortraitSlotLobby,
    UiPortraitSlotAddonThumbnail,
    UiDiagPreflightSummary,
    UiDiagEmptyHint,
    UiDiagScanConflictsBtn,
    UiEnvPathUnity,
    UiEnvPathL4d2,
    UiEnvPathNekomdl,
    UiEnvPathBrowse,
    UiEnvPathAutoDetected,
    UiLogCopyBtn,
    UiLogClearBtn,
    UiLogEmptyHint,
    UiFooterExportRoster,
    UiFooterReady,
    UiFooterWorking,
    UiFooterEnvErrors,
    UiFooterEnvWarnings,
    UiRosterSaveToSlot,
    UiRosterActivePreset,
    UiRosterUnsavedHint,
    UiRosterIncludeInBatch,
    UiRosterEmptySlot,
    // Custom voice folder & tri-state voice selector (v1.0.0)
    UiVoiceModeOriginal,
    UiVoiceModePreset,
    UiVoiceModeCustomFolder,
    UiVoiceCustomChooseFolder,
    UiVoiceCustomOpenFolder,
    UiVoiceCustomClearFolder,
    UiVoiceCustomNoFolderSelected,
    UiVoiceCustomScanning,
    UiVoiceCustomScanSummary,
    UiVoiceCustomEmptyWarning,
    UiVoiceCustomFallbackHint,
    UiVoiceCustomBtnAudition,
    UiVoiceCustomStatusBundled,
    ConvMsgBundlingCustomVoiceFolder,
    ConvErrCustomVoiceFolderFailed,
    CliErrVoiceConflict,
    CliConvertCustomVoiceDir,
    // Baton M4a Plan A five-mode professional workbench UI
    UiModeAssembly,
    UiModePreview3d,
    UiModePortrait,
    UiModeVoice,
    UiModeExport,
    UiHeaderAvatarPlaceholder,
    UiHeaderSilentBaking,
    UiHeaderExportVpk,
    UiPresetSectionTitle,
    UiPresetBtnNew,
    UiPresetBtnDuplicate,
    UiPresetBtnRename,
    UiPresetBtnDelete,
    UiPresetBtnConfirm,
    UiPresetBtnCancel,
    UiRosterSectionTitle,
    UiRosterUnbound,
    UiPersona3p,
    UiPersona1p,
    UiPersonaLobby,
    UiPersonaIncap,
    UiChipBonesFmt,
    UiChipL4nFmt,
    UiChipTrisFmt,
    UiAssemblyPartsTitle,
    UiAssemblySearchPlaceholder,
    UiAssemblyShowAll,
    UiAssemblyModeVisible,
    UiAssemblyModeHidden,
    UiAssemblyModeL4n,
    UiAssemblyL4nGroup,
    UiAssemblyL4nOption,
    UiAssemblyL4nBlank,
    UiAssembly1pBadge,
    UiAssemblyRetargetTuning,
    UiAssemblyGroundOffset,
    UiAssemblyArmFold,
    UiAssemblyWeaponOffset,
    UiAssemblyPhysBoneTitle,
    UiAssemblyPhysAllOn,
    UiAssemblyPhysReset,
    UiAssemblyPhysAllOff,
    UiAssemblyPhysStiffness,
    UiAssemblyPhysDamping,
    UiAssemblyPhysEmpty,
    UiAssemblyMatExportTitle,
    UiAssemblyUnlitSelfIllum,
    UiAssemblyGenerateVgui,
    UiAssemblyCompiler,
    UiCompilerAuto,
    UiCompilerNekomdl,
    UiCompilerStudiomdl,
    UiPreviewPersonaTitle,
    UiPreview1pFov,
    UiPreviewCameraFull,
    UiPreviewCameraHead,
    UiPreviewCameraThreeQuarter,
    UiPreviewCameraBack,
    UiPreviewScenarioTitle,
    UiScenarioAll,
    UiScenarioStanding,
    UiScenarioAiming,
    UiScenarioItemUse,
    UiScenarioIncap,
    UiScenarioPinnedLedge,
    UiScenarioMelee,
    UiScenarioMovement,
    UiPreviewAnimTitle,
    UiPreviewAnimCountFmt,
    UiPreviewBindPose,
    UiPreviewBlendMoveYaw,
    UiPreviewBlendBodyPitch,
    UiPreviewBlendBodyYaw,
    UiPreviewWeaponTitle,
    UiPreviewAutoWeapon,
    UiPreviewLoadThirdPartyWeapon,
    UiPreviewWeaponNone,
    UiPreviewWeaponCatAll,
    UiPreviewRefreshCatalog,
    UiPreviewOverlaysTitle,
    // Baton M4b Full-Height Portrait / Voice / Export workspaces
    UiPortraitSlotSelect,
    UiPortraitSectionCapture,
    UiPortraitSectionBackdrop,
    UiVoiceSectionPresets,
    UiVoiceSectionCustom,
    UiVoiceCustomTranscodeReady,
    UiExportSectionActions,
    UiExportAllEightBtn,
    UiExportAutoInstallToggle,
    UiEnvCustomPathsTitle,
    UiExportConflictsClean,
    // UX Polish: Mode 1 3-layer IA section headers & 4-language hover tooltips
    UiAssemblyStyleMaterialsTitle,
    UiAssemblyPhysicsFpTitle,
    UiAssemblyPhysAdvancedFmt,
    UiTipHeightMatchTarget,
    UiTipHeightUniformMedian,
    UiTipHeightKeepOriginal,
    UiTipHeightScale,
    UiTipAnimeLightwarp,
    UiTipOutline,
    UiTipOutlineWidth,
    UiTipAlphaTestCutout,
    UiTipUnlitSelfIllum,
    UiTipJiggleBones,
    UiTipJiggleConeAngle,
    UiTipExport1pArms,
    UiTipPhysAdvanced,
    UiTipPhysStiffness,
    UiTipPhysDamping,
    UiTipPartShow,
    UiTipPartHide,
    UiTipPartL4n,
    UiTipPart1pToggle,
    UiTipProportionTrick,
    UiTipGroundOffset,
    UiTipArmFold,
    UiTipWeaponOffset,
    UiTipPersonaSwitch,
    UiTipPreview1pFov,
    UiTipPreviewAutoWeapon,
    UiTipPreviewBlendMoveYaw,
    UiTipPreviewBlendBodyPitch,
    UiTipPreviewBlendBodyYaw,
    UiTipOverlayCage72,
    UiTipOverlaySkeleton,
    UiTipOverlayAttachments,
    UiTipOverlayJiggleCones,
    UiTipOverlayWireframe,
    UiTipGenerateVgui,
    UiTipPortraitZoom,
    UiTipPortraitPan,
    UiTipPortraitIncapTint,
    UiTipVoiceModeOriginal,
    UiTipVoiceModePreset,
    UiTipVoiceModeCustom,
    UiTipVoiceEmbedVpk,
    UiTipExportSingle,
    UiTipExportAllEight,
    UiTipExportRoster,
    UiTipExportAutoInstall,
    UiTipCompilerSelect,
}

impl TrKey {
    /// Complete list of all translation keys for exhaustive testing.
    pub const ALL: &'static [TrKey] = catalog::ALL_KEYS;
}

/// Looks up the static translation string for a `TrKey` in the given `ResolvedLanguage`.
pub const fn tr(lang: ResolvedLanguage, key: TrKey) -> &'static str {
    catalog::lookup(lang, key)
}

/// Convenience helper that resolves `UiLanguage` before translating.
pub fn tr_ui(lang: UiLanguage, key: TrKey) -> &'static str {
    tr(lang.resolve(), key)
}

/// Replaces named `{placeholder}` tokens in a translated template string.
pub fn tr_fmt(lang: ResolvedLanguage, key: TrKey, args: &[(&str, &str)]) -> String {
    let mut out = tr(lang, key).to_owned();
    for (name, val) in args {
        let token = format!("{{{name}}}");
        out = out.replace(&token, val);
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn contains_cjk_or_fullwidth(s: &str) -> bool {
        s.chars().any(|c| {
            matches!(
                c as u32,
                0x3000..=0x303F // CJK punctuation
                | 0x3040..=0x30FF // Hiragana & Katakana
                | 0x3400..=0x4DBF // CJK Extension A
                | 0x4E00..=0x9FFF // CJK Unified Ideographs
                | 0xF900..=0xFAFF // CJK Compatibility Ideographs
                | 0xFF00..=0xFFEF // Fullwidth forms
            )
        })
    }

    #[test]
    fn all_keys_non_empty_in_all_four_languages() {
        assert!(
            TrKey::ALL.len() >= 100,
            "expected comprehensive translation catalog"
        );
        for &key in TrKey::ALL {
            for lang in ResolvedLanguage::ALL {
                let text = tr(lang, key);
                assert!(
                    !text.trim().is_empty(),
                    "empty translation for {:?} in {:?}",
                    key,
                    lang
                );
            }
        }
    }

    #[test]
    fn english_catalog_contains_zero_cjk_characters() {
        for &key in TrKey::ALL {
            let text = tr(ResolvedLanguage::En, key);
            assert!(
                !contains_cjk_or_fullwidth(text),
                "English translation for {:?} contains CJK/fullwidth characters: {:?}",
                key,
                text
            );
        }
    }

    #[test]
    fn chinese_catalog_forbids_em_dash_semicolon_and_ai_jargon() {
        const FORBIDDEN_PATTERNS: &[&str] = &[
            "——",
            "；",
            "核查",
            "核对",
            "核對",
            "核验",
            "核驗",
            "核实",
            "核實",
            "闭环",
            "閉環",
            "痛点",
            "痛點",
            "抓手",
            "链路",
            "鏈路",
        ];

        for &key in TrKey::ALL {
            for lang in [ResolvedLanguage::ZhCn, ResolvedLanguage::ZhTw] {
                let text = tr(lang, key);
                for &pattern in FORBIDDEN_PATTERNS {
                    assert!(
                        !text.contains(pattern),
                        "{key:?} ({lang:?}) contains forbidden pattern {pattern:?}: {text:?}"
                    );
                }
            }
        }
    }

    #[test]
    fn desktop_ui_keys_exclude_legacy_manikin_and_manual_bake_terms() {
        for &key in TrKey::ALL {
            let debug_name = format!("{key:?}");
            if !debug_name.starts_with("Ui") {
                continue;
            }
            for lang in ResolvedLanguage::ALL {
                let text = tr(lang, key);
                let lower = text.to_ascii_lowercase();
                assert!(
                    !lower.contains(".manikin"),
                    "Desktop UI key {key:?} ({lang:?}) still references .manikin: {text:?}"
                );
                assert!(
                    !text.contains("烘焙") && !lower.contains("bake"),
                    "Desktop UI key {key:?} ({lang:?}) still exposes manual bake wording: {text:?}"
                );
            }
        }
    }

    #[test]
    fn parse_language_tags_and_windows_lang_ids() {
        assert_eq!(UiLanguage::from_tag("auto"), Some(UiLanguage::Auto));
        assert_eq!(UiLanguage::from_tag("en"), Some(UiLanguage::En));
        assert_eq!(UiLanguage::from_tag("en_US.UTF-8"), Some(UiLanguage::En));
        assert_eq!(UiLanguage::from_tag("zh-CN"), Some(UiLanguage::ZhCn));
        assert_eq!(UiLanguage::from_tag("zh_Hans_SG"), Some(UiLanguage::ZhCn));
        assert_eq!(UiLanguage::from_tag("zh-TW"), Some(UiLanguage::ZhTw));
        assert_eq!(UiLanguage::from_tag("zh-HK"), Some(UiLanguage::ZhTw));
        assert_eq!(UiLanguage::from_tag("zh-Hant"), Some(UiLanguage::ZhTw));
        assert_eq!(UiLanguage::from_tag("ja"), Some(UiLanguage::Ja));
        assert_eq!(UiLanguage::from_tag("ja-JP"), Some(UiLanguage::Ja));
        assert_eq!(UiLanguage::from_tag("fr-FR"), None);

        // Windows LANGID mapping
        assert_eq!(
            ResolvedLanguage::from_windows_lang_id(0x0409),
            ResolvedLanguage::En
        );
        assert_eq!(
            ResolvedLanguage::from_windows_lang_id(0x0804),
            ResolvedLanguage::ZhCn
        );
        assert_eq!(
            ResolvedLanguage::from_windows_lang_id(0x1004),
            ResolvedLanguage::ZhCn
        );
        assert_eq!(
            ResolvedLanguage::from_windows_lang_id(0x0404),
            ResolvedLanguage::ZhTw
        );
        assert_eq!(
            ResolvedLanguage::from_windows_lang_id(0x0C04),
            ResolvedLanguage::ZhTw
        );
        assert_eq!(
            ResolvedLanguage::from_windows_lang_id(0x0411),
            ResolvedLanguage::Ja
        );

        assert_eq!(
            resolve_preferred_language_tags(["fr-FR", "zh-TW", "en-US"]),
            ResolvedLanguage::ZhTw
        );
        assert_eq!(
            resolve_preferred_language_tags(["de-DE"]),
            ResolvedLanguage::En
        );
    }

    #[test]
    fn format_template_replaces_placeholders() {
        let msg = tr_fmt(
            ResolvedLanguage::En,
            TrKey::UpdaterAvailableTemplate,
            &[("version", "1.0.1")],
        );
        assert!(msg.contains("1.0.1"));
        assert!(!msg.contains("{version}"));
    }
}
