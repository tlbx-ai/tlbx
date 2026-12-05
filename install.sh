#!/usr/bin/env bash
# tlbx macOS/Linux Installer Bootstrapper
# Usage: curl -fsSL https://get.tlbx.ai/install.sh | bash
# Dev:   curl -fsSL https://get.tlbx.ai/install.sh | bash -s -- --dev
set -euo pipefail

BUILDS_ORIGIN="https://builds.tlbx.ai"
CHANNEL="main"
PORT="2000"
USER_MODE=false
NO_BROWSER=false
UNINSTALL=false

while [[ $# -gt 0 ]]; do
    case "$1" in
        --dev) CHANNEL="dev"; shift ;;
        --port) PORT="${2:?--port requires a value}"; shift 2 ;;
        --user) USER_MODE=true; shift ;;
        --no-browser) NO_BROWSER=true; shift ;;
        --uninstall) UNINSTALL=true; shift ;;
        *) shift ;;
    esac
done

if [ "$UNINSTALL" = true ]; then
    for bin in "/usr/local/lib/tlbx/tlbx" "$HOME/.local/lib/tlbx/tlbx" "/usr/local/bin/tlbx" "$HOME/.local/bin/tlbx"; do
        if [ -x "$bin" ]; then
            exec "$bin" uninstall --yes
        fi
    done
    echo "tlbx is not installed."
    exit 0
fi

OS="$(uname -s)"
ARCH="$(uname -m)"
case "$OS" in
    Darwin) OS_ID="osx" ;;
    Linux)  OS_ID="linux" ;;
    *) echo "Unsupported OS: $OS" >&2; exit 1 ;;
esac
case "$ARCH" in
    arm64|aarch64) ARCH_ID="arm64" ;;
    x86_64|amd64)  ARCH_ID="x64" ;;
    *) echo "Unsupported architecture: $ARCH" >&2; exit 1 ;;
esac

RID="${OS_ID}-${ARCH_ID}"
ASSET_NAME="mt-${RID}.tar.gz"
CATALOG_URL="${BUILDS_ORIGIN}/v1/channels/${CHANNEL}/releases.json"

download_file() {
    if command -v curl >/dev/null 2>&1; then
        curl --fail --silent --show-error --location --retry 3 --retry-delay 1 -H "User-Agent: tlbx-Installer" "$1" -o "$2"
    elif command -v wget >/dev/null 2>&1; then
        wget -qO "$2" --user-agent="tlbx-Installer" "$1"
    else
        echo "Error: curl or wget is required." >&2
        exit 1
    fi
}

sha256_file() {
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum "$1" | awk '{print $1}'
    else
        shasum -a 256 "$1" | awk '{print $1}'
    fi
}

TEMP_DIR="$(mktemp -d)"
trap 'rm -rf "$TEMP_DIR"' EXIT

echo "tlbx installer ($RID, channel: $CHANNEL)"
CATALOG_JSON="$TEMP_DIR/releases.json"
download_file "$CATALOG_URL" "$CATALOG_JSON"

if command -v python3 >/dev/null 2>&1; then
    PARSED="$(python3 - "$CATALOG_JSON" "$ASSET_NAME" <<'PY'
import json, sys
releases = json.load(open(sys.argv[1]))
target = sys.argv[2]
for rel in releases:
    for a in rel.get("assets", []):
        if a.get("name") == target:
            digest = (a.get("digest") or "").removeprefix("sha256:")
            print(f"{rel.get('tag_name','')}\t{a.get('browser_download_url','')}\t{digest}")
            sys.exit(0)
sys.exit(1)
PY
)"
elif command -v jq >/dev/null 2>&1; then
    PARSED="$(jq -r --arg name "$ASSET_NAME" '
        first(.[] | . as $r | .assets[] | select(.name == $name) |
        "\($r.tag_name)\t\(.browser_download_url)\t\(.digest | sub("^sha256:"; ""))") // empty
    ' "$CATALOG_JSON")"
else
    echo "Error: python3 or jq is required to parse the release catalog." >&2
    exit 1
fi

IFS=$'\t' read -r TAG DOWNLOAD_URL EXPECTED_SHA <<<"$PARSED"
if [ -z "${DOWNLOAD_URL:-}" ] || [ -z "${EXPECTED_SHA:-}" ]; then
    echo "Error: No release found for $ASSET_NAME on channel '$CHANNEL'." >&2
    exit 1
fi

ARCHIVE_PATH="$TEMP_DIR/$ASSET_NAME"
EXTRACT_DIR="$TEMP_DIR/payload"
mkdir -p "$EXTRACT_DIR"

echo "Downloading tlbx $TAG ($ASSET_NAME)..."
download_file "$DOWNLOAD_URL" "$ARCHIVE_PATH"

ACTUAL_SHA="$(sha256_file "$ARCHIVE_PATH")"
if [ "$(echo "$ACTUAL_SHA" | tr 'A-Z' 'a-z')" != "$(echo "$EXPECTED_SHA" | tr 'A-Z' 'a-z')" ]; then
    echo "Error: SHA256 verification failed for $ASSET_NAME (expected $EXPECTED_SHA, got $ACTUAL_SHA)." >&2
    exit 1
fi

tar -xzf "$ARCHIVE_PATH" -C "$EXTRACT_DIR"
chmod +x "$EXTRACT_DIR/tlbx" "$EXTRACT_DIR/tlbx-server" "$EXTRACT_DIR/tlbx-pty" "$EXTRACT_DIR/tlbx-agent" 2>/dev/null || true

SETUP_ARGS=(setup --from-dir "$EXTRACT_DIR" --port "$PORT")
[ "$USER_MODE" = true ] && SETUP_ARGS+=(--user)
[ "$NO_BROWSER" = true ] && SETUP_ARGS+=(--no-browser)

"$EXTRACT_DIR/tlbx" "${SETUP_ARGS[@]}"
