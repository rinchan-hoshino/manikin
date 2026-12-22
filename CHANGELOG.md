# Changelog

All notable changes to Manikin are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.0] - 2026-12-22

### Added
- **Pure-Rust Workspace & Native Desktop Workbench**: Complete rewrite from legacy WPF/.NET into a 4-crate pure-Rust workspace (`manikin-i18n`, `manikin-core`, `manikin-cli`, `manikin-app`) built on `eframe 0.29` and `wgpu 22` (DirectX 12 with WARP fallback on Windows; Metal on macOS).
- **Plan A Five-Mode Studio UI**:
  - **Assembly** (3-layer IA: Core Appearance, Outfits & L4N `$bodygroup` + per-part 1P toggles, collapsible Advanced Skeleton Tuning).
  - **Preview3D** (compiled-MDL 1:1 preview, ~1,000+ L4D2 animations, 8 scenario chips, `$JiggleBone` physics, facial VTA flexes, 1P `v_arms` + 5 L4D2 weapons with Source Hor+ `51°` FOV, and dedicated bottom playback strip).
  - **Portrait** (automatic 512×512 3D bust capture + 2×2 4-slot VGUI Portrait Workshop with independent HUD panel and incap overrides and default incap monochrome desaturation).
  - **Voice** (tri-state `Original` / 8 neural multi-speaker English presets / `CustomFolder` pure-Rust `symphonia` transcoding to 44.1 kHz PCM16 Mono WAV with `VDAT` lip-sync preservation and `sound/sound.cache` v5).
  - **Export** (single survivor, all-8 pack, and named 8-survivor roster batch export with L4D2 `addons/` installer, 6-check Environment Doctor, 6-rule Pre-Flight Diagnostics, and `addonlist.txt`-aware conflict scanner).
- **4-Language Native Localization**: Compile-time exhaustive localization for `en`, `zh-CN`, `zh-TW`, and `ja` with hover tooltips across all five workbench modes.
- **Headless CLI (`manikin-cli`)**: `env`, `inspect`, and `convert` commands supporting `--lang`, `--json`, `--voice-preset`, `--custom-voice-dir`, `--portrait-bg`, `--skip-compile`, and `--install`.
- **Compile-Time Dual-Source Auto-Updater**: Defaults to GitHub Releases in open-source builds; supports optional `MANIKIN_UPDATE_MANIFEST_URL` + `MANIKIN_UPDATE_CHANNEL` static JSON manifests.
- **Open-Source Compliance & Documentation**: Added `LICENSE` (MIT), `THIRD_PARTY_NOTICES.md`, `CONTRIBUTING.md`, `SECURITY.md`, `CHANGELOG.md`, GitHub issue templates, and CI workflow.

### Changed
- **1P `v_arms` Retargeting & `$BoneMerge` Hardening**: Rebuilt first-person arms retargeting with conformal proximal capping, outward winding enforcement, smooth cosine forearm-to-hand twist distribution, and memoized DFS `$BoneMerge` evaluation.
- **Foot Bone Mapping & Flat-Sole Leg Retargeting**: Enforced top-down anatomical hierarchy filtering, cross-branch exclusion, and ground-plane flat-sole leg retargeting for chibi and high-heel avatars.
- **Unity Auto-Bake & Verbatim Path Handling**: Stripped Windows `\\?\` verbatim path prefixes and improved Unity batch failure log diagnostics.

### Removed
- Legacy WPF / `.NET` application and runtime dependencies.

## [0.15.9] - 2026-12-08

### Fixed
- Fixed lilToon GPU bake layers and excluded overlay filters during texture baking.
- Improved 1P bell sleeve compression.

## [0.15.8] - 2026-12-07

### Added
- Initial public release with Unity VRCSDK3 preprocessing (`UnityBridge`), `nekomdl.exe` compilation support, and GitHub Releases auto-updater.
