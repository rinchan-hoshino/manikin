#!/usr/bin/env bash
set -euo pipefail

export PATH="$HOME/.dotnet:/usr/local/share/dotnet:/opt/homebrew/bin:$PATH"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

PUBLISH_DIR="$REPO_ROOT/dist/_publish_win_x64"
STAGE_DIR="$REPO_ROOT/dist/_stage"
OUT_ZIP="$REPO_ROOT/dist/Manikin.zip"
SUMS_TXT="$REPO_ROOT/dist/SHA256SUMS.txt"

rm -rf "$PUBLISH_DIR" "$STAGE_DIR" "$OUT_ZIP" "$SUMS_TXT"
mkdir -p "$REPO_ROOT/dist"

echo "[build-dist] Publishing unified Manikin.App (Release, win-x64, single-file)..."
PUBLISH_ARGS=(
  "$REPO_ROOT/src/Manikin.App/Manikin.App.csproj"
  -c Release
  -r win-x64
  -o "$PUBLISH_DIR"
  -p:DebugType=none
  -p:DebugSymbols=false
  --nologo
)
FEED_PROPS=()
HAS_CUSTOM_FEED=0
if [[ -n "${MANIKIN_UPDATE_FEED_URL:-}" ]]; then
  FEED_PROPS+=("-p:ManikinUpdateFeedUrl=${MANIKIN_UPDATE_FEED_URL}")
  HAS_CUSTOM_FEED=1
fi
if [[ -n "${MANIKIN_ALLOWED_DOWNLOAD_ORIGIN:-}" ]]; then
  FEED_PROPS+=("-p:ManikinAllowedDownloadOrigin=${MANIKIN_ALLOWED_DOWNLOAD_ORIGIN}")
  HAS_CUSTOM_FEED=1
fi
if [[ "$HAS_CUSTOM_FEED" -eq 1 ]]; then
  echo "[build-dist] Custom update feed configured; forcing non-incremental rebuild..."
  dotnet build "$REPO_ROOT/src/Manikin.App/Manikin.App.csproj" \
    -c Release \
    -r win-x64 \
    --no-incremental \
    --nologo \
    ${FEED_PROPS[@]+"${FEED_PROPS[@]}"}
fi
dotnet publish "${PUBLISH_ARGS[@]}" ${FEED_PROPS[@]+"${FEED_PROPS[@]}"}

MAIN_EXE="$PUBLISH_DIR/Manikin.exe"
NEKO_EXE="$PUBLISH_DIR/tools/nekomdl.exe"

if [[ ! -f "$MAIN_EXE" ]]; then
  echo "[build-dist] ERROR: Missing published Manikin.exe at $MAIN_EXE" >&2
  exit 1
fi
if [[ ! -f "$NEKO_EXE" ]]; then
  echo "[build-dist] ERROR: Missing bundled tools/nekomdl.exe at $NEKO_EXE" >&2
  exit 1
fi

mkdir -p "$STAGE_DIR/Manikin/tools"
cp "$MAIN_EXE" "$STAGE_DIR/Manikin/Manikin.exe"
cp "$NEKO_EXE" "$STAGE_DIR/Manikin/tools/nekomdl.exe"

(
  cd "$STAGE_DIR"
  zip -q -9 "$OUT_ZIP" Manikin/Manikin.exe Manikin/tools/nekomdl.exe
)

rm -rf "$PUBLISH_DIR" "$STAGE_DIR"

echo "[build-dist] Verifying archive contents:"
unzip -l "$OUT_ZIP"

# Verify archive contains ONLY Manikin/Manikin.exe and Manikin/tools/nekomdl.exe
ENTRIES="$(unzip -Z1 "$OUT_ZIP" | sort)"
EXPECTED="$(printf 'Manikin/Manikin.exe\nManikin/tools/nekomdl.exe')"
if [[ "$ENTRIES" != "$EXPECTED" ]]; then
  echo "[build-dist] ERROR: Unexpected entries in $OUT_ZIP:" >&2
  echo "$ENTRIES" >&2
  exit 1
fi

if command -v shasum >/dev/null 2>&1; then
  SHA256="$(shasum -a 256 "$OUT_ZIP" | awk '{print tolower($1)}')"
else
  SHA256="$(sha256sum "$OUT_ZIP" | awk '{print tolower($1)}')"
fi

if stat -f%z "$OUT_ZIP" >/dev/null 2>&1; then
  SIZE="$(stat -f%z "$OUT_ZIP")"
else
  SIZE="$(stat -c%s "$OUT_ZIP")"
fi

printf '%s  Manikin.zip\n' "$SHA256" > "$SUMS_TXT"

echo "[build-dist] OK: $OUT_ZIP (${SIZE} bytes, sha256=${SHA256})"
echo "[build-dist] OK: $SUMS_TXT"
