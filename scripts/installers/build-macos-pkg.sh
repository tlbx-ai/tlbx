#!/usr/bin/env bash
# Builds a native macOS installer package (tlbx-mac-<arch>.pkg) using pkgbuild + productbuild.
# Usage:
#   ./scripts/installers/build-macos-pkg.sh <version> <arch> <payload_dir> <output_pkg> [installer_signing_identity]
set -euo pipefail

VERSION="${1:?version required}"
ARCH="${2:?arch required (arm64 or x64)}"
PAYLOAD_DIR="${3:?payload_dir required}"
OUTPUT_PKG="${4:?output_pkg required}"
SIGN_IDENTITY="${5:-}"

WORK_DIR="$(mktemp -d)"
trap 'rm -rf "$WORK_DIR"' EXIT

PKG_ROOT="$WORK_DIR/root"
PKG_SCRIPTS="$WORK_DIR/scripts"
STAGE_TARGET="$PKG_ROOT/Library/Application Support/tlbx/installer-payload"
COMPONENT_PKG="$WORK_DIR/tlbx-component.pkg"

mkdir -p "$STAGE_TARGET" "$PKG_SCRIPTS" "$(dirname "$OUTPUT_PKG")"
cp -R "$PAYLOAD_DIR/." "$STAGE_TARGET/"
chmod +x "$STAGE_TARGET/tlbx" "$STAGE_TARGET/tlbx-server" "$STAGE_TARGET/tlbx-pty" "$STAGE_TARGET/tlbx-agent" 2>/dev/null || true

cat > "$PKG_SCRIPTS/postinstall" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail

PAYLOAD="/Library/Application Support/tlbx/installer-payload"
if [ ! -x "$PAYLOAD/tlbx" ]; then
    echo "tlbx installer payload missing at $PAYLOAD" >&2
    exit 1
fi

"$PAYLOAD/tlbx" setup --from-dir "$PAYLOAD" --no-browser

# Clean up installer payload staging directory
rm -rf "$PAYLOAD"

# Best-effort open tlbx UI in the logged-in console user's browser
CONSOLE_USER="$(stat -f%Su /dev/console 2>/dev/null || true)"
if [ -n "$CONSOLE_USER" ] && [ "$CONSOLE_USER" != "root" ]; then
    su -l "$CONSOLE_USER" -c 'open "http://127.0.0.1:2000"' >/dev/null 2>&1 || true
fi
exit 0
EOF
chmod +x "$PKG_SCRIPTS/postinstall"

# Sanitize version for macOS CFBundleVersion / pkgbuild (numeric dot-separated)
PKG_VERSION="$(echo "$VERSION" | sed -E 's/^v//; s/-.*$//')"
[ -n "$PKG_VERSION" ] || PKG_VERSION="1.0.0"

pkgbuild \
    --root "$PKG_ROOT" \
    --scripts "$PKG_SCRIPTS" \
    --identifier "ai.tlbx.installer" \
    --version "$PKG_VERSION" \
    --install-location "/" \
    "$COMPONENT_PKG"

DIST_XML="$WORK_DIR/distribution.xml"
HOST_ARCH="arm64"
[ "$ARCH" = "x64" ] && HOST_ARCH="x86_64"

cat > "$DIST_XML" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<installer-gui-script minSpecVersion="2">
    <title>tlbx $VERSION</title>
    <options customize="never" require-scripts="false" hostArchitectures="$HOST_ARCH"/>
    <domains enable_localSystem="true"/>
    <choices-outline>
        <line choice="default">
            <line choice="ai.tlbx.installer"/>
        </line>
    </choices-outline>
    <choice id="default"/>
    <choice id="ai.tlbx.installer" visible="false">
        <pkg-ref id="ai.tlbx.installer"/>
    </choice>
    <pkg-ref id="ai.tlbx.installer" version="$PKG_VERSION" onConclusion="none">tlbx-component.pkg</pkg-ref>
</installer-gui-script>
EOF

if [ -n "$SIGN_IDENTITY" ]; then
    productbuild \
        --distribution "$DIST_XML" \
        --package-path "$WORK_DIR" \
        --sign "$SIGN_IDENTITY" \
        "$OUTPUT_PKG"
else
    productbuild \
        --distribution "$DIST_XML" \
        --package-path "$WORK_DIR" \
        "$OUTPUT_PKG"
fi

echo "Built macOS installer package: $OUTPUT_PKG"
