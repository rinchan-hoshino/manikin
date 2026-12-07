#!/usr/bin/env bash
set -euo pipefail

export PATH="$HOME/.dotnet:/usr/local/share/dotnet:/opt/homebrew/bin:$PATH"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

SKIP_TESTS=0
DRY_RUN=0
NOTES_FILE=""

while [[ $# -gt 0 ]]; do
  case "$1" in
    --skip-tests) SKIP_TESTS=1; shift ;;
    --dry-run) DRY_RUN=1; shift ;;
    --notes-file) NOTES_FILE="${2:-}"; shift 2 ;;
    *)
      echo "[publish-release] Unknown argument: $1" >&2
      echo "Usage: $0 [--skip-tests] [--dry-run] [--notes-file <path>]" >&2
      exit 2
      ;;
  esac
done

# 1. Extract <Version> from Directory.Build.props
VERSION="$(sed -n 's|.*<Version>\([^<]*\)</Version>.*|\1|p' "$REPO_ROOT/Directory.Build.props" | head -n 1 | tr -d '[:space:]')"
if [[ -z "$VERSION" ]]; then
  echo "[publish-release] ERROR: Could not parse <Version> from Directory.Build.props" >&2
  exit 1
fi
TAG="v${VERSION}"

# 2. Run full test suite locally before packaging (zero GitHub Actions)
if [[ "$SKIP_TESTS" -eq 0 ]]; then
  echo "[publish-release] Running dotnet test Manikin.sln..."
  dotnet test "$REPO_ROOT/Manikin.sln" -c Release --nologo
fi

# 3. Build unified release archive dist/Manikin.zip + dist/SHA256SUMS.txt
bash "$SCRIPT_DIR/build-dist.sh"

OUT_ZIP="$REPO_ROOT/dist/Manikin.zip"
SUMS_TXT="$REPO_ROOT/dist/SHA256SUMS.txt"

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

echo "[publish-release] Prepared ${TAG}: Manikin.zip (${SIZE} bytes, sha256=${SHA256})"

if [[ "$DRY_RUN" -eq 1 ]]; then
  echo "[publish-release] --dry-run enabled; skipping gh release upload and optional legacy hook."
  exit 0
fi

# 4. Publish to public GitHub Releases via gh CLI
if ! command -v gh >/dev/null 2>&1; then
  echo "[publish-release] ERROR: 'gh' CLI not found. Install GitHub CLI and authenticate with 'gh auth login'." >&2
  exit 1
fi

cd "$REPO_ROOT"
if gh release view "$TAG" >/dev/null 2>&1; then
  echo "[publish-release] Release ${TAG} already exists; uploading assets with --clobber..."
  gh release upload "$TAG" "$OUT_ZIP" "$SUMS_TXT" --clobber
else
  echo "[publish-release] Creating GitHub Release ${TAG}..."
  if [[ -n "$NOTES_FILE" && -f "$NOTES_FILE" ]]; then
    gh release create "$TAG" "$OUT_ZIP" "$SUMS_TXT" \
      --title "Manikin ${TAG}" \
      --notes-file "$NOTES_FILE"
  else
    gh release create "$TAG" "$OUT_ZIP" "$SUMS_TXT" \
      --title "Manikin ${TAG}" \
      --generate-notes
  fi
fi

# 5. Optional local-only legacy mirror hook during transition (never hardcoded in repo)
if [[ -n "${MANIKIN_LEGACY_PUBLISH_HOOK:-}" ]]; then
  if [[ -x "$MANIKIN_LEGACY_PUBLISH_HOOK" ]]; then
    echo "[publish-release] Invoking external legacy publish hook..."
    MANIKIN_RELEASE_VERSION="$VERSION" \
    MANIKIN_RELEASE_TAG="$TAG" \
    MANIKIN_RELEASE_ZIP="$OUT_ZIP" \
    MANIKIN_RELEASE_SUMS="$SUMS_TXT" \
    MANIKIN_RELEASE_SHA256="$SHA256" \
    MANIKIN_RELEASE_SIZE="$SIZE" \
      "$MANIKIN_LEGACY_PUBLISH_HOOK"
  else
    echo "[publish-release] WARNING: MANIKIN_LEGACY_PUBLISH_HOOK is set but not executable: $MANIKIN_LEGACY_PUBLISH_HOOK" >&2
  fi
fi

echo "[publish-release] Published Manikin ${TAG} to GitHub Releases."
