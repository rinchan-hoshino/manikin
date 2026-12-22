# Third-Party Notices

Manikin itself is licensed under the [MIT License](LICENSE). This file documents external third-party binaries and major open-source libraries used or bundled by Manikin.

## Bundled External Binary

### `tools/nekomdl.exe` (NekoMDL)

- **Component**: `tools/nekomdl.exe` (Windows x64 PE32+ Source Engine model compiler)
- **Upstream Author / Origin**: NekoMDL, a modified Source Engine `studiomdl` compiler developed by Starfelll (also known as `nekonacho` / `nachostars`), distributed primarily through the Steam Workshop.
- **License Status**: **External third-party binary — NOT covered by Manikin's MIT License.** No formal OSI open-source license text is bundled in this repository or published in an official GitHub source repository for NekoMDL.
- **Redistribution & Alternative**: Downstream redistributors should independently verify upstream redistribution terms for `nekomdl.exe`. Manikin also supports compiling models with Valve's official **Left 4 Dead 2 Authoring Tools** (`studiomdl.exe`) by selecting `studiomdl` in the Export panel or pointing Manikin to a local compiler executable.

## Key Open-Source Rust Dependencies

Manikin links against the following open-source crates (see `Cargo.toml` and `Cargo.lock` for exact versions and transitive dependencies):

| Crate | Purpose | License |
| :--- | :--- | :--- |
| `eframe` / `egui` | Native desktop UI framework and immediate-mode GUI | MIT OR Apache-2.0 |
| `wgpu` | Cross-platform GPU rendering (DirectX 12 / WARP / Metal) | MIT OR Apache-2.0 |
| `glam` | 3D linear algebra and skeletal math | MIT OR Apache-2.0 |
| `image` | Image decoding and encoding (PNG, JPEG, WebP, BMP, TGA) | MIT OR Apache-2.0 |
| `symphonia` | Pure-Rust audio decoding (WAV, FLAC, OGG/Vorbis, MP3) | MPL-2.0 |
| `serde` / `serde_json` | Serialization and JSON profile/manifest handling | MIT OR Apache-2.0 |
| `zip` | `.manikin.zip` and voice pack archive handling | MIT |
| `flate2` | DEFLATE compression/decompression | MIT OR Apache-2.0 |
| `crc32fast` | CRC-32 checksums for VPK and Source assets | MIT OR Apache-2.0 |
| `sha2` | SHA-256 content fingerprinting and release verification | MIT OR Apache-2.0 |
| `regex` | Pattern matching for Unity YAML and diagnostics | MIT OR Apache-2.0 |
| `byteorder` | Binary Source Engine format reading/writing | Unlicense OR MIT |
| `once_cell` | Lazy static initialization | MIT OR Apache-2.0 |
| `thiserror` | Structured error definitions | MIT OR Apache-2.0 |
| `bytemuck` | Zero-copy GPU vertex/uniform buffer casting | Zlib OR Apache-2.0 OR MIT |
| `rfd` | Native OS file and folder dialogs | MIT |
| `windows` (Windows target) | Win32 `PlaySoundW`, WinHTTP, and console interop | MIT OR Apache-2.0 |
