#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
HOOKS_DIR="$REPO_ROOT/.git/hooks"
PRE_PUSH_HOOK="$HOOKS_DIR/pre-push"
COMMIT_MSG_SRC="$SCRIPT_DIR/hooks/commit-msg"
COMMIT_MSG_HOOK="$HOOKS_DIR/commit-msg"

if [[ ! -d "$HOOKS_DIR" ]]; then
  echo "[install-git-hooks] ERROR: Not a git repository at $REPO_ROOT" >&2
  exit 1
fi

if [[ ! -f "$COMMIT_MSG_SRC" ]]; then
  echo "[install-git-hooks] ERROR: Missing commit-msg hook template at $COMMIT_MSG_SRC" >&2
  exit 1
fi

cat > "$PRE_PUSH_HOOK" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(git rev-parse --show-toplevel)"
CARGO_VERSION="$(awk '
  /^\[workspace\.package\]/ { in_sec=1; next }
  /^\[/ { in_sec=0 }
  in_sec && /^version[[:space:]]*=/ {
    gsub(/.*=[[:space:]]*"|".*/, "", $0)
    print $0
    exit
  }
' "$REPO_ROOT/Cargo.toml" | tr -d '[:space:]')"

while read -r local_ref local_sha remote_ref remote_sha; do
  if [[ "$local_ref" =~ ^refs/tags/v([0-9]+\.[0-9]+\.[0-9]+)$ ]]; then
    TAG_VER="${BASH_REMATCH[1]}"
    if [[ "$TAG_VER" != "$CARGO_VERSION" ]]; then
      echo "[pre-push] ERROR: Tag v${TAG_VER} does not match Cargo.toml [workspace.package] version = \"${CARGO_VERSION}\"." >&2
      exit 1
    fi

    if [[ "${MANIKIN_AUTO_PUBLISH_ON_TAG:-0}" == "1" ]]; then
      echo "[pre-push] Triggering local release publish for v${TAG_VER}..."
      bash "$REPO_ROOT/scripts/publish-release.sh"
    else
      echo "[pre-push] Tag v${TAG_VER} verified against Cargo.toml."
      echo "[pre-push] Run './scripts/publish-release.sh' after push to publish GitHub Release assets."
    fi
  fi
done
EOF

chmod +x "$PRE_PUSH_HOOK"
echo "[install-git-hooks] Installed pre-push release tag hook at $PRE_PUSH_HOOK"

cp "$COMMIT_MSG_SRC" "$COMMIT_MSG_HOOK"
chmod +x "$COMMIT_MSG_SRC" "$COMMIT_MSG_HOOK"
echo "[install-git-hooks] Installed Conventional Commits hook at $COMMIT_MSG_HOOK"
