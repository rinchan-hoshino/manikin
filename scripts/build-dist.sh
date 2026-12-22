#!/usr/bin/env bash
set -euo pipefail

# Build & package Manikin Windows x64 distribution (`dist/Manikin.zip` + `dist/SHA256SUMS.txt`).
#
# Compile-time auto-update source selection (optional):
#   - Default open-source build (no env vars): uses GitHub Releases API (`channel="github"`).
#   - Static JSON manifest build: pass `MANIKIN_UPDATE_MANIFEST_URL="https://<host>/path/latest.json"`
#     and optional `MANIKIN_UPDATE_CHANNEL="<label>"` before invoking this script.
#     Both environment variables are forwarded to Cargo so `option_env!` embeds them at compile time.

export PATH="$HOME/.cargo/bin:/opt/homebrew/bin:/usr/local/bin:$PATH"

if [[ -n "${MANIKIN_UPDATE_MANIFEST_URL:-}" ]]; then
  export MANIKIN_UPDATE_MANIFEST_URL
  export MANIKIN_UPDATE_CHANNEL="${MANIKIN_UPDATE_CHANNEL:-mirror}"
  echo "[build-dist] Update source: static manifest (channel=${MANIKIN_UPDATE_CHANNEL})"
else
  unset MANIKIN_UPDATE_MANIFEST_URL || true
  if [[ -n "${MANIKIN_UPDATE_CHANNEL:-}" ]]; then
    export MANIKIN_UPDATE_CHANNEL
    echo "[build-dist] Update source: GitHub Releases (channel=${MANIKIN_UPDATE_CHANNEL})"
  else
    echo "[build-dist] Update source: GitHub Releases (default open-source build)"
  fi
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

TARGET="x86_64-pc-windows-msvc"
RELEASE_DIR="$REPO_ROOT/target/$TARGET/release"
STAGE_DIR="$REPO_ROOT/dist/_stage"
OUT_ZIP="$REPO_ROOT/dist/Manikin.zip"
SUMS_TXT="$REPO_ROOT/dist/SHA256SUMS.txt"

rm -rf "$STAGE_DIR" "$OUT_ZIP" "$SUMS_TXT"
mkdir -p "$REPO_ROOT/dist"

cd "$REPO_ROOT"

if [[ "${OS:-}" == "Windows_NT" ]] && command -v cargo >/dev/null 2>&1; then
  echo "[build-dist] Building native Rust Windows x64 release binaries with cargo..."
  cargo build --release --target "$TARGET" --bin Manikin --bin manikin-cli
elif command -v cargo-xwin >/dev/null 2>&1; then
  echo "[build-dist] Cross-compiling native Rust Windows x64 release binaries with cargo-xwin..."
  cargo xwin build --release --target "$TARGET" --bin Manikin --bin manikin-cli
else
  echo "[build-dist] ERROR: Neither native Windows cargo nor cargo-xwin was found on PATH." >&2
  exit 1
fi

MAIN_EXE="$RELEASE_DIR/Manikin.exe"
CLI_EXE="$RELEASE_DIR/manikin-cli.exe"
NEKO_EXE="$REPO_ROOT/tools/nekomdl.exe"
UNITY_BRIDGE_DIR="$REPO_ROOT/UnityBridge"

for required in "$MAIN_EXE" "$CLI_EXE" "$NEKO_EXE" "$UNITY_BRIDGE_DIR/ManikinBakedExporter.cs"; do
  if [[ ! -f "$required" ]]; then
    echo "[build-dist] ERROR: Missing required build artifact at $required" >&2
    exit 1
  fi
done

mkdir -p "$STAGE_DIR/Manikin/tools" "$STAGE_DIR/Manikin/UnityBridge"
cp "$MAIN_EXE" "$STAGE_DIR/Manikin/Manikin.exe"
cp "$CLI_EXE" "$STAGE_DIR/Manikin/manikin-cli.exe"
cp "$NEKO_EXE" "$STAGE_DIR/Manikin/tools/nekomdl.exe"
cp -R "$UNITY_BRIDGE_DIR/." "$STAGE_DIR/Manikin/UnityBridge/"
find "$STAGE_DIR/Manikin/UnityBridge" -name '.DS_Store' -delete

(
  cd "$STAGE_DIR"
  zip -q -r -9 "$OUT_ZIP" Manikin
)

rm -rf "$STAGE_DIR"

echo "[build-dist] Verifying archive contents:"
unzip -l "$OUT_ZIP"

ENTRIES="$(unzip -Z1 "$OUT_ZIP" | grep -v '/$' | sort)"
for required_entry in \
  "Manikin/Manikin.exe" \
  "Manikin/manikin-cli.exe" \
  "Manikin/tools/nekomdl.exe" \
  "Manikin/UnityBridge/ManikinBakedExporter.cs"; do
  if ! printf '%s\n' "$ENTRIES" | grep -qxF "$required_entry"; then
    echo "[build-dist] ERROR: Missing expected entry in $OUT_ZIP: $required_entry" >&2
    exit 1
  fi
done

if command -v shasum >/dev/null 2>&1; then
  SHA256="$(shasum -a 256 "$OUT_ZIP" | awk '{print tolower($1)}')"
else
  SHA256="$(sha256sum "$OUT_ZIP" | awk '{print tolower($1)}')"
fi

file_size() {
  if stat -f%z "$1" >/dev/null 2>&1; then
    stat -f%z "$1"
  else
    stat -c%s "$1"
  fi
}

ZIP_SIZE="$(file_size "$OUT_ZIP")"
MAIN_SIZE="$(file_size "$MAIN_EXE")"
CLI_SIZE="$(file_size "$CLI_EXE")"
NEKO_SIZE="$(file_size "$NEKO_EXE")"

printf '%s  Manikin.zip\n' "$SHA256" > "$SUMS_TXT"

echo "[build-dist] Binary sizes:"
echo "  Manikin.exe     : ${MAIN_SIZE} bytes"
echo "  manikin-cli.exe : ${CLI_SIZE} bytes"
echo "  nekomdl.exe     : ${NEKO_SIZE} bytes"
echo "[build-dist] OK: $OUT_ZIP (${ZIP_SIZE} bytes, sha256=${SHA256})"
echo "[build-dist] OK: $SUMS_TXT"
