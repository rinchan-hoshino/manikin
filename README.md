# Manikin

**Pure-Rust standalone Windows desktop workbench and CLI (`v1.0.0`)** for converting VRChat avatars directly from Unity projects (via the official **Unity + VRCSDK3 Avatars** preprocessing pipeline) or pre-baked `.manikin.zip` bundles into **Left 4 Dead 2** survivor `.vpk` add-ons—with true compiled-MDL 3D live preview and zero external Blender, Python, Crowbar, VTFEdit, or `.NET` dependencies.

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

## Highlights

- **Pure-Rust Native Workbench (`~14.7 MB` `Manikin.zip`)**: Self-contained `Manikin.exe` + `manikin-cli.exe` + `UnityBridge/ManikinBakedExporter.cs` + bundled `tools/nekomdl.exe` (`x86_64-pc-windows-msvc`), built on `eframe 0.29` + `wgpu 22` (DirectX 12 with automatic WARP software fallback on Windows; Metal on macOS) with Win11 Per-Monitor HiDPI, dark title bar, CJK IME, drag-and-drop, and a zero-copy `wgpu` 3D viewport.
- **Plan A Five-Mode Studio Workbench**:
  1. **Assembly** (3-layer IA): Layer 1 Core Appearance (Body & Height 3-way segmented mode + scale, Style & Materials, Physics & First-Person with collapsible per-chain PhysBone drawer), Layer 2 Outfits & L4N `$bodygroup` switching + per-part 1P toggle, and Layer 3 collapsible Advanced Skeleton Tuning.
  2. **Preview3D**: Real compiled `.mdl`/`.vvd`/`.dx90.vtx`/`.vmt`/`.vtf` preview with ~1,000+ official L4D2 animations, 8 scenario chips, `$JiggleBone` physics simulation, facial VTA flexes, 3P/1P camera presets, authentic `51°` Hor+ 1P `v_arms` + 5 L4D2 weapons (`Desert Eagle`, `Pistols`, `Rifle`, `Medkit`, `Sniper`), and a dedicated bottom playback strip.
  3. **Portrait**: Automatic 512×512 3D bust capture + live 2×2 4-slot VGUI Portrait Workshop (`128×128` HUD Panel, `256×128` Incap with default monochrome desaturation, `256×256` Lobby/Select, `256×256` Addon Thumbnail) with independent local image overrides.
  4. **Voice (Tri-State)**:
     - **Original** — keep the game's default survivor voice.
     - **Preset** — 8 neural English voice presets × 8 L4D2 survivors (64 packs + 64 preview WAVs) with offline cache/bundle support, live Win32 WAV audition, Valve `VDAT` lip-sync preservation, and `sound/sound.cache` v5 generation.
     - **CustomFolder** — point to any local folder of `.wav`/`.flac`/`.ogg`/`.mp3` clips; Manikin auto-matches L4D2 survivor voice paths and transcodes in pure Rust (`symphonia`) to 44.1 kHz PCM16 Mono WAV.
  5. **Export**: Single survivor, all-8 pack, or named 8-survivor roster batch export with one-click install to `left4dead2/addons/`, compiler selection (`nekomdl` / `studiomdl`), 6-check **Environment Doctor**, 6-rule **Pre-Flight Diagnostics**, `addonlist.txt`-aware conflict scanner, and live Build Log.
- **4-Language Native Localization**: Automatic OS locale detection plus instant switching across **English (`en`)**, **Simplified Chinese (`zh-CN`)**, **Traditional Chinese (`zh-TW`)**, and **Japanese (`ja`)**, backed by native system fonts (`Segoe UI`, `Microsoft YaHei`, `Microsoft JhengHei`, `Yu Gothic`).

## Quick Start (Users)

### Requirements

- **OS**: Windows 10/11 x64 (DirectX 12 GPU or automatic WARP fallback).
- **Left 4 Dead 2**: Installed via Steam (required for installing `.vpk` add-ons and loading authentic 1P weapon models in Preview3D).
- **Unity 2022.3.x** (optional if using pre-baked `.manikin.zip` bundles): Required when opening Unity VRChat avatar projects with **VRCSDK3 Avatars** (`com.vrchat.avatars`).

### Steps

1. Download and extract `Manikin.zip` (`~14.7 MB`) from [GitHub Releases](https://github.com/rinchan-hoshino/manikin/releases).
2. Launch `Manikin.exe` and open the **Export** mode to confirm Unity, L4D2, and `tools/nekomdl.exe` are detected by the **Environment Doctor**.
3. Click **Open Unity Project** or **Open Bundle** (or drag-and-drop a `.manikin.zip` bundle), pick an avatar and target survivor, tune **Assembly / Preview3D / Portrait / Voice**, verify **Pre-Flight & Conflicts**, and click **Export VPK** or **Install to L4D2 Addons**.

## Unity Bridge (`UnityBridge/ManikinBakedExporter.cs`)

Manikin ships with a single-file, zero-dependency Unity Editor exporter (`UnityBridge/ManikinBakedExporter.cs`, Bridge v23) embedded inside `manikin-core`:

- **Automatic mode (recommended)**: When you open a Unity project in `Manikin.exe` or `manikin-cli`, Manikin automatically installs/updates `Assets/Editor/ManikinBakedExporter.cs` and communicates via open-editor IPC or headless `-batchmode -quit` baking with persistent `Library/ManikinCache/` caching.
- **Standalone / manual export**: Copy `UnityBridge/ManikinBakedExporter.cs` into your Unity 2022.3 VRChat project's `Assets/Editor/` folder to bake `.manikin.zip` bundles directly from the Unity Editor (running `IVRCSDKPreprocessAvatarCallback` hooks with per-hook isolation, lilToon/Poiyomi GPU+CPU texture baking, `intact1p` bare-arm snapshots, and `VRCPhysBone`/constraint extraction).

## CLI Usage

```bash
# Check Unity, L4D2, addons/ writeability, and nekomdl.exe
manikin-cli env [--lang auto|en|zh-CN|zh-TW|ja] [--json]

# Inspect avatars, mesh parts, diagnostics, and L4D2 addon conflicts
manikin-cli inspect <unity-project-dir|bundle.manikin.zip> [--entry <name|id>] [--json]

# Convert a single survivor with a neural voice preset
manikin-cli convert <unity-project-dir|bundle.manikin.zip> \
  --survivor rochelle --voice-preset mature_sister --out rochelle.vpk

# Convert with a custom local voice folder and install directly into L4D2 addons/
manikin-cli convert <unity-project-dir|bundle.manikin.zip> \
  --survivor zoey --custom-voice-dir ./my-voice-clips --install --out zoey.vpk

# Batch-export an 8-survivor pack
manikin-cli convert <unity-project-dir|bundle.manikin.zip> --survivor all --out ./out-dir
```

## Build & Test (Developers)

### Requirements

- **Rust** toolchain (`rustup`, `cargo`, edition 2021).
- For building the Windows x64 distribution (`dist/Manikin.zip`):
  - On Windows: native `x86_64-pc-windows-msvc` toolchain.
  - On macOS/Linux: `rustup target add x86_64-pc-windows-msvc` + [`cargo-xwin`](https://github.com/rust-cross/cargo-xwin).

### Commands

```bash
# Install local Conventional Commits git hook
bash scripts/install-git-hooks.sh

# Run full Rust workspace test suite
cargo test --workspace

# Build Windows x64 distribution (dist/Manikin.zip + dist/SHA256SUMS.txt)
bash scripts/build-dist.sh
```

### Auto-Update Feed Configuration (`MANIKIN_UPDATE_MANIFEST_URL`)

Open-source builds contain zero hardcoded private domains and default to the **GitHub Releases API** (`https://api.github.com/repos/rinchan-hoshino/manikin/releases/latest`, channel `github`).

To build a custom distribution that checks a static JSON manifest instead, pass compile-time environment variables before running `scripts/build-dist.sh`:

```bash
MANIKIN_UPDATE_MANIFEST_URL="https://example.com/manikin/latest.json" \
MANIKIN_UPDATE_CHANNEL="mirror" \
bash scripts/build-dist.sh
```

Both variables are embedded via `option_env!` at compile time. All downloads are verified with SHA-256 checksums and exact byte-length checks before atomic binary replacement.

## Repository Layout

```text
manikin/
├── Cargo.toml                  # Rust workspace (v1.0.0)
├── FEATURE_MAP.md              # Full architecture and module map
├── UnityBridge/
│   └── ManikinBakedExporter.cs # Single-file Unity 2022.3 VRCSDK3 exporter (Bridge v23)
├── crates/
│   ├── manikin-i18n/           # Exhaustive 4-language (en, zh-CN, zh-TW, ja) catalog
│   ├── manikin-core/           # Retargeting, Source MDL/VPK/VTF/VMT/VDAT engine, diagnostics, updater
│   ├── manikin-cli/            # Headless CLI (manikin-cli)
│   └── manikin-app/            # eframe 0.29 + wgpu 22 Plan A five-mode desktop studio (Manikin)
├── tools/
│   └── nekomdl.exe             # External third-party Source MDL compiler (see THIRD_PARTY_NOTICES.md)
└── scripts/                    # Packaging, release, and git-hook scripts
```

See [FEATURE_MAP.md](FEATURE_MAP.md) for the complete architecture map.

## Documentation & Policies

- [CHANGELOG.md](CHANGELOG.md) — Release history
- [CONTRIBUTING.md](CONTRIBUTING.md) — Development workflow and PR guidelines
- [SECURITY.md](SECURITY.md) — Vulnerability reporting policy
- [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) — Third-party binaries (`tools/nekomdl.exe`) and Rust dependency licenses

## License

Manikin's source code is licensed under the [MIT License](LICENSE). Copyright (c) 2026 K-Lab Contributors.

Note that `tools/nekomdl.exe` is an external third-party binary and is not covered by Manikin's MIT License; see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for details.
