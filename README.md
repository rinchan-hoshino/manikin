# Manikin

Standalone desktop workbench and CLI for converting VRChat avatars directly from Unity projects (via the official **Unity + VRCSDK3 Avatars** preprocessing pipeline) or pre-baked `.manikin.zip` bundles into **Left 4 Dead 2** survivor `.vpk` add-ons—without Blender, Python, Crowbar, or VTFEdit.

## Features

- **Zero-Toolchain Unity VRCSDK Preprocessing**: Auto-installs a single-file `UnityBridge/ManikinBakedExporter.cs` exporter into your Unity 2022.3 VRChat project, supports both open-editor IPC and headless batch baking, and caches baked bundles in `Library/ManikinCache/`.
- **True Compiled-MDL Live Preview**: Native Windows WPF + Direct3D 11 viewport that compiles real `.mdl`/`.vvd`/`.dx90.vtx`/`.vmt`/`.vtf` assets via bundled `tools/nekomdl.exe` (or L4D2 Authoring Tools `studiomdl.exe`) and previews 3P sequences (~1,000+ official L4D2 animations), `$JiggleBone` physics, facial VTA flexes, `$bodygroup` toggles (L4N), and authentic 51° FOV 1P `v_arms` + held weapons.
- **Built-in Environment Doctor & Pre-Flight Inspector**: Automatically detects Unity 2022.3, VRCSDK3, Steam/L4D2, `addons/` write permissions, `nekomdl.exe`, bone/skinning limits, 1P viewmodel occlusion, material/texture integrity, `$jigglebone` safety, and L4D2 `addons/` survivor slot conflicts before you even launch the game.
- **Multi-Preset 8-Survivor Roster**: Organize named 8-survivor rosters, export single `.vpk`, 8-pack, or batch-install directly into `left4dead2/addons/`.

## Repository Layout

- `UnityBridge/` — Single-file Unity Editor exporter (`ManikinBakedExporter.cs`) embedded into `Manikin.Core`.
- `src/Manikin.Core/` — Cross-platform `.NET 10` avatar import, skeleton retargeting, SMD/QC/VTF/VMT/VPK emission, Source engine readers, environment doctor, and pre-flight diagnostics.
- `src/Manikin.Cli/` — Headless CLI (`manikin`) for avatar inspection and batch conversion.
- `src/Manikin.App/` — Native Windows x64 WPF + Direct3D 11 visual workbench (`Manikin.exe`).
- `tools/` — Bundled `nekomdl.exe` Source model compiler.
- `scripts/` — Packaging scripts (`build-dist.sh`).
- `tests/Manikin.Tests/` — xUnit regression and integration test suite.

See [FEATURE_MAP.md](FEATURE_MAP.md) for the complete architecture map.

## Quick Start (Users)

1. Install **Unity 2022.3.x** (e.g. `2022.3.22f1`) with a VRChat Avatar project containing **VRCSDK3 Avatars** (`com.vrchat.avatars`).
2. Launch `Manikin.exe` on Windows x64. Check the top **Environment Doctor** status card to confirm Unity, L4D2, and `nekomdl.exe` are detected.
3. Click **选择 Unity 工程** (or drag-and-drop your Unity project folder / `.manikin.zip` bundle into the window), pick an avatar from the scene dropdown, adjust 3P/1P parts and physics, inspect the **自检与日志台** (Pre-Flight Inspector), and click **导出 VPK** or **安装到 L4D2 addons**.

## Build & Test (Developers)

Requirements: `.NET 10 SDK`.

```bash
# Run full test suite (open-source build, internal updater excluded by default)
dotnet test Manikin.sln

# Build clean open-source Windows x64 distribution (dist/Manikin.zip)
bash scripts/build-dist.sh
```

## CLI Usage

```bash
manikin inspect <unity-project-dir|bundle.manikin.zip> [--entry <name|id>]
manikin convert <unity-project-dir|bundle.manikin.zip> [--entry <name|id>] --survivor zoey --out <output.vpk>
manikin convert <unity-project-dir|bundle.manikin.zip> --survivor all --out <output-dir>
```

## License

MIT License. Copyright (c) 2026 K-Lab Contributors.
