#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
HOOK_PATH="$REPO_ROOT/.git/hooks/pre-push"

if [[ ! -d "$REPO_ROOT/.git/hooks" ]]; then
  echo "[install-git-hooks] ERROR: Not a git repository at $REPO_ROOT" >&2
  exit 1
fi

cat > "$HOOK_PATH" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(git rev-parse --show-toplevel)"
PROPS_VERSION="$(sed -n 's|.*<Version>\([^<]*\)</Version>.*|\1|p' "$REPO_ROOT/Directory.Build.props" | head -n 1 | tr -d '[:space:]')"

while read -r local_ref local_sha remote_ref remote_sha; do
  if [[ "$local_ref" =~ ^refs/tags/v([0-9]+\.[0-9]+\.[0-9]+)$ ]]; then
    TAG_VER="${BASH_REMATCH[1]}"
    if [[ "$TAG_VER" != "$PROPS_VERSION" ]]; then
      echo "[pre-push] ERROR: Tag v${TAG_VER} does not match Directory.Build.props <Version>${PROPS_VERSION}</Version>." >&2
      exit 1
    fi

    if [[ "${MANIKIN_AUTO_PUBLISH_ON_TAG:-0}" == "1" ]]; then
      echo "[pre-push] Triggering local release publish for v${TAG_VER}..."
      bash "$REPO_ROOT/scripts/publish-release.sh"
    else
      echo "[pre-push] Tag v${TAG_VER} verified against Directory.Build.props."
      echo "[pre-push] Run './scripts/publish-release.sh' after push to publish GitHub Release assets."
    fi
  fi
done
EOF

chmod +x "$HOOK_PATH"
echo "[install-git-hooks] Installed pre-push release tag hook at $HOOK_PATH"
