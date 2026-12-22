//! 8-survivor Roster Matrix state & named preset management for the Manikin desktop workbench.
//!
//! Tracks all 8 Left 4 Dead 2 survivors (`zoey`, `rochelle`, `nick`, `ellis`, `coach`, `bill`,
//! `francis`, `louis`) with per-slot enabled/bound flags, avatar source & entry overrides,
//! per-slot `VoicePresetId`, custom addon title overrides, and unsaved-change dirty indicators.

use manikin_core::models::{SurvivorId, VoicePresetId};
use manikin_core::profile::{SavedConvertPreset, SurvivorSlotBinding, WorkspaceProfile};
use std::path::Path;

/// Canonical 8-survivor roster matrix order.
pub const ROSTER_ORDER: [SurvivorId; 8] = [
    SurvivorId::Zoey,
    SurvivorId::Rochelle,
    SurvivorId::Nick,
    SurvivorId::Ellis,
    SurvivorId::Coach,
    SurvivorId::Bill,
    SurvivorId::Francis,
    SurvivorId::Louis,
];

/// Summary of one named roster preset for UI preset selector dropdowns.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct NamedPresetSummary {
    pub id: String,
    pub name: String,
    pub bound_count: usize,
    pub is_active: bool,
}

impl NamedPresetSummary {
    pub fn display_label(&self) -> String {
        format!("{} ({}/8)", self.name, self.bound_count)
    }
}

/// UI-ready state for a single survivor slot in the 8-survivor Roster Matrix.
#[derive(Debug, Clone)]
pub struct RosterSlotState {
    pub survivor: SurvivorId,
    pub short_name: &'static str,
    pub codename: &'static str,
    pub is_bound: bool,
    pub is_enabled_for_batch: bool,
    pub is_selected: bool,
    pub has_unsaved_changes: bool,
    pub bound_avatar_name: String,
    pub source_path: String,
    pub avatar_entry_id: Option<String>,
    pub voice_preset_id: VoicePresetId,
    pub title_override: String,
}

impl RosterSlotState {
    pub fn empty(survivor: SurvivorId) -> Self {
        Self {
            survivor,
            short_name: survivor.display_name(),
            codename: survivor.codename(),
            is_bound: false,
            is_enabled_for_batch: true,
            is_selected: false,
            has_unsaved_changes: false,
            bound_avatar_name: String::new(),
            source_path: String::new(),
            avatar_entry_id: None,
            voice_preset_id: VoicePresetId::None,
            title_override: String::new(),
        }
    }

    /// Shortened subtitle for compact roster tile rendering.
    pub fn compact_avatar_label(&self) -> Option<String> {
        if !self.is_bound || self.bound_avatar_name.trim().is_empty() {
            return None;
        }
        let trimmed = self.bound_avatar_name.trim();
        let mut chars = trimmed.chars();
        let head: String = chars.by_ref().take(14).collect();
        if chars.next().is_some() {
            Some(format!("{head}…"))
        } else {
            Some(head)
        }
    }
}

/// Complete 8-survivor Roster Matrix view model synchronized with [`WorkspaceProfile`].
#[derive(Debug, Clone)]
pub struct RosterMatrixState {
    pub slots: [RosterSlotState; 8],
    pub presets: Vec<NamedPresetSummary>,
    pub active_preset_id: String,
    pub active_preset_name: String,
}

impl Default for RosterMatrixState {
    fn default() -> Self {
        Self::new()
    }
}

impl RosterMatrixState {
    pub fn new() -> Self {
        Self {
            slots: ROSTER_ORDER.map(RosterSlotState::empty),
            presets: Vec::new(),
            active_preset_id: String::new(),
            active_preset_name: WorkspaceProfile::DEFAULT_PRESET_NAME.to_owned(),
        }
    }

    /// Synchronizes all 8 slots and named preset summaries from `profile`.
    pub fn sync_from_profile(
        &mut self,
        profile: &mut WorkspaceProfile,
        active_survivor: SurvivorId,
        active_slot_dirty: bool,
    ) {
        let active_id = profile.ensure_presets_initialized().id.clone();
        self.active_preset_id = active_id.clone();

        self.presets.clear();
        for p in &profile.presets {
            let bound_count = p
                .bindings
                .values()
                .filter(|b| !b.source_path.trim().is_empty())
                .count();
            if p.id.eq_ignore_ascii_case(&active_id) {
                self.active_preset_name = p.name.clone();
            }
            self.presets.push(NamedPresetSummary {
                id: p.id.clone(),
                name: p.name.clone(),
                bound_count,
                is_active: p.id.eq_ignore_ascii_case(&active_id),
            });
        }

        let active_bindings = profile.get_active_preset().bindings.clone();
        for slot in &mut self.slots {
            slot.is_selected = slot.survivor == active_survivor;
            if let Some(binding) = active_bindings
                .get(&slot.survivor)
                .filter(|b| !b.source_path.trim().is_empty())
            {
                slot.is_bound = true;
                slot.bound_avatar_name = if !binding.avatar_display_name.trim().is_empty() {
                    binding.avatar_display_name.clone()
                } else {
                    Path::new(&binding.source_path)
                        .file_stem()
                        .and_then(|s| s.to_str())
                        .unwrap_or("Avatar")
                        .to_owned()
                };
                slot.source_path = binding.source_path.clone();
                slot.avatar_entry_id = binding.avatar_entry_id.clone();
                slot.voice_preset_id = if binding.voice_preset_id != VoicePresetId::None {
                    binding.voice_preset_id
                } else {
                    binding.options_preset.voice_preset_id
                };
                slot.title_override = binding.options_preset.addon_title.clone();
                slot.has_unsaved_changes = slot.is_selected && active_slot_dirty;
            } else {
                slot.is_bound = false;
                slot.bound_avatar_name.clear();
                slot.source_path.clear();
                slot.avatar_entry_id = None;
                slot.voice_preset_id = VoicePresetId::None;
                slot.title_override.clear();
                slot.has_unsaved_changes = false;
            }
        }
    }

    pub fn bound_count(&self) -> usize {
        self.slots.iter().filter(|s| s.is_bound).count()
    }

    pub fn enabled_bound_count(&self) -> usize {
        self.slots
            .iter()
            .filter(|s| s.is_bound && s.is_enabled_for_batch)
            .count()
    }

    pub fn slot(&self, survivor: SurvivorId) -> &RosterSlotState {
        let idx = ROSTER_ORDER
            .iter()
            .position(|&s| s == survivor)
            .unwrap_or(0);
        &self.slots[idx]
    }

    pub fn slot_mut(&mut self, survivor: SurvivorId) -> &mut RosterSlotState {
        let idx = ROSTER_ORDER
            .iter()
            .position(|&s| s == survivor)
            .unwrap_or(0);
        &mut self.slots[idx]
    }

    pub fn set_slot_batch_enabled(&mut self, survivor: SurvivorId, enabled: bool) {
        self.slot_mut(survivor).is_enabled_for_batch = enabled;
    }

    /// Updates a bound slot's voice preset override in both `profile` and this UI matrix.
    pub fn set_slot_voice_override(
        &mut self,
        profile: &mut WorkspaceProfile,
        survivor: SurvivorId,
        preset: VoicePresetId,
    ) -> bool {
        let active = profile.get_active_preset();
        if let Some(binding) = active.bindings.get_mut(&survivor) {
            binding.voice_preset_id = preset;
            binding.options_preset.voice_preset_id = preset;
            binding.custom_voice_dir = None;
            binding.options_preset.custom_voice_dir = None;
            profile.sync_legacy_bindings_from_active();
            self.slot_mut(survivor).voice_preset_id = preset;
            true
        } else {
            false
        }
    }

    /// Updates a bound slot's custom voice folder override in both `profile` and this UI matrix.
    pub fn set_slot_custom_voice_dir(
        &mut self,
        profile: &mut WorkspaceProfile,
        survivor: SurvivorId,
        custom_dir: Option<String>,
    ) -> bool {
        let normalized = custom_dir
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(ToOwned::to_owned);
        let active = profile.get_active_preset();
        if let Some(binding) = active.bindings.get_mut(&survivor) {
            binding.custom_voice_dir = normalized.clone();
            binding.options_preset.custom_voice_dir = normalized.clone();
            if normalized.is_some() {
                binding.voice_preset_id = VoicePresetId::None;
                binding.options_preset.voice_preset_id = VoicePresetId::None;
                self.slot_mut(survivor).voice_preset_id = VoicePresetId::None;
            }
            profile.sync_legacy_bindings_from_active();
            true
        } else {
            false
        }
    }

    /// Updates a bound slot's addon title override in both `profile` and this UI matrix.
    pub fn set_slot_title_override(
        &mut self,
        profile: &mut WorkspaceProfile,
        survivor: SurvivorId,
        title: impl Into<String>,
    ) -> bool {
        let title = title.into();
        let active = profile.get_active_preset();
        if let Some(binding) = active.bindings.get_mut(&survivor) {
            binding.options_preset.addon_title = title.clone();
            if !title.trim().is_empty() {
                binding.avatar_display_name = title.trim().to_owned();
            }
            profile.sync_legacy_bindings_from_active();
            let slot = self.slot_mut(survivor);
            slot.title_override = title;
            true
        } else {
            false
        }
    }

    /// Returns ordered, cloned [`SurvivorSlotBinding`]s for all bound slots enabled for batch export.
    pub fn ordered_enabled_bindings(
        &self,
        profile: &mut WorkspaceProfile,
    ) -> Vec<SurvivorSlotBinding> {
        let bindings = &profile.get_active_preset().bindings;
        let mut out = Vec::with_capacity(8);
        for slot in &self.slots {
            if !slot.is_enabled_for_batch {
                continue;
            }
            if let Some(b) = bindings
                .get(&slot.survivor)
                .filter(|b| !b.source_path.trim().is_empty())
            {
                out.push(b.clone());
            }
        }
        out
    }

    /// Checks whether a bound slot differs from `current_snapshot` when matched to the active scene.
    pub fn is_binding_dirty(
        binding: &SurvivorSlotBinding,
        current_source: Option<&str>,
        current_entry_id: Option<&str>,
        current_snapshot: &SavedConvertPreset,
    ) -> bool {
        let cur_key = WorkspaceProfile::make_avatar_key(current_source, current_entry_id);
        let bind_key = WorkspaceProfile::make_avatar_key(
            Some(&binding.source_path),
            binding.avatar_entry_id.as_deref(),
        );
        if !cur_key.eq_ignore_ascii_case(&bind_key) {
            return true;
        }
        !current_snapshot.content_equals(&binding.options_preset)
    }
}
