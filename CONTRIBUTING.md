# Contributing to Manikin

Thank you for your interest in contributing to Manikin!

## Development Setup

### Prerequisites
- [Rust](https://rustup.rs/) (stable toolchain, edition 2021)
- Optional (for cross-compiling Windows x64 binaries on macOS/Linux):
  - `rustup target add x86_64-pc-windows-msvc`
  - [`cargo-xwin`](https://github.com/rust-cross/cargo-xwin)

### Local Git Hooks

This repository enforces **pure-English Conventional Commits** (`feat`, `fix`, `docs`, `style`, `refactor`, `perf`, `test`, `build`, `ci`, `chore`, `revert`) with no CJK characters or AI co-author trailers in commit messages. Install the local `commit-msg` hook before committing:

```bash
bash scripts/install-git-hooks.sh
```

### Running Tests

Run the full workspace test suite before opening a pull request:

```bash
cargo test --workspace
```

Optional environment variables for local asset integration tests (skipped automatically when unset):
- `MANIKIN_TEST_VOICE_ASSETS_DIR` — path to a directory containing preview WAV fixtures (e.g. `soft_loli__zoey__preview.wav`).
- `MANIKIN_TEST_VOICE_PACK_ZIP` — path to a local `soft_loli__teenangst.zip` voice pack archive for full VDAT + `sound.cache` verification.

## Architecture & Guidelines

- Read [FEATURE_MAP.md](FEATURE_MAP.md) to understand the crate boundaries (`manikin-i18n`, `manikin-core`, `manikin-cli`, `manikin-app`) and locked architectural decisions.
- All user-facing strings must be added to `crates/manikin-i18n` with complete translations for all 4 supported languages (`en`, `zh-CN`, `zh-TW`, `ja`). Automated i18n tests will fail if any key is missing or contains CJK leakage in English.
- Keep commits focused and avoid introducing hardcoded personal file paths, private endpoints, or secrets.
- Do not relax or remove existing test assertions to work around failures.

## Pull Request Checklist

1. `cargo test --workspace` passes with zero warnings and zero failures.
2. Any new UI/CLI strings are localized across all 4 languages in `manikin-i18n`.
3. Commit messages follow pure-English Conventional Commits.
4. Documentation (`README.md`, `FEATURE_MAP.md`, or `CHANGELOG.md`) is updated if user-facing behavior or architecture changed.
