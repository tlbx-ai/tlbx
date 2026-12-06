#!/usr/bin/env bash
# Build a native macOS .dmg installer containing tlbx.app (Menu Bar + Spotlight starter + first-run setup).
# Usage: ./scripts/installers/build-macos-dmg.sh <version> <payload-dir> <output-dmg> [arch]
set -euo pipefail

VERSION="${1:?version required}"
PAYLOAD_DIR="${2:?payload dir required}"
OUTPUT_DMG="${3:?output dmg path required}"
ARCH="${4:-arm64}"

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
ICON_PNG="$REPO_ROOT/src/Ai.Tlbx.Ade.Server/src/static/favicon/android-chrome-512x512.png"

WORK_DIR="$(mktemp -d)"
trap 'rm -rf "$WORK_DIR"' EXIT

DMG_STAGE="$WORK_DIR/dmg-stage"
APP_BUNDLE="$DMG_STAGE/tlbx.app"
mkdir -p "$APP_BUNDLE/Contents/MacOS" "$APP_BUNDLE/Contents/Resources/payload"

# 1. Compile tiny native Swift Menu Bar / Spotlight starter binary
SWIFT_TARGET="${ARCH}-apple-macos13.0"
swiftc -O -target "$SWIFT_TARGET" \
    -framework Cocoa \
    "$SCRIPT_DIR/TlbxMenuBarApp.swift" \
    -o "$APP_BUNDLE/Contents/MacOS/tlbx-app"

# 2. Generate AppIcon.icns from our 512x512 PNG
if [ -f "$ICON_PNG" ] && command -v iconutil >/dev/null 2>&1 && command -v sips >/dev/null 2>&1; then
    ICONSET="$WORK_DIR/AppIcon.iconset"
    mkdir -p "$ICONSET"
    for sz in 16 32 128 256 512; do
        sips -z "$sz" "$sz" "$ICON_PNG" --out "$ICONSET/icon_${sz}x${sz}.png" >/dev/null 2>&1 || true
        sz2=$((sz * 2))
        if [ "$sz2" -le 512 ]; then
            sips -z "$sz2" "$sz2" "$ICON_PNG" --out "$ICONSET/icon_${sz}x${sz}@2x.png" >/dev/null 2>&1 || true
        fi
    done
    iconutil -c icns "$ICONSET" -o "$APP_BUNDLE/Contents/Resources/AppIcon.icns" || true
fi

# 3. Copy signed tlbx payload into Contents/Resources/payload
cp -R "$PAYLOAD_DIR"/* "$APP_BUNDLE/Contents/Resources/payload/"
chmod +x "$APP_BUNDLE/Contents/Resources/payload/tlbx" 2>/dev/null || true

# 4. Write Info.plist
CLEAN_VER="${VERSION#v}"
NUMERIC_VER="${CLEAN_VER%%-*}"
cat > "$APP_BUNDLE/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleName</key>
    <string>tlbx</string>
    <key>CFBundleDisplayName</key>
    <string>tlbx</string>
    <key>CFBundleIdentifier</key>
    <string>ai.tlbx.app</string>
    <key>CFBundleVersion</key>
    <string>${NUMERIC_VER}</string>
    <key>CFBundleShortVersionString</key>
    <string>${CLEAN_VER}</string>
    <key>CFBundleExecutable</key>
    <string>tlbx-app</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleIconFile</key>
    <string>AppIcon</string>
    <key>LSMinimumSystemVersion</key>
    <string>13.0</string>
    <key>LSUIElement</key>
    <true/>
    <key>NSHighResolutionCapable</key>
    <true/>
</dict>
</plist>
EOF

# 5. Sign tlbx.app if Developer ID Application identity is available
if [ -n "${TLBX_MACOS_SIGNING_IDENTITY:-}" ]; then
    codesign --force --options runtime --timestamp \
        --sign "$TLBX_MACOS_SIGNING_IDENTITY" \
        "$APP_BUNDLE/Contents/MacOS/tlbx-app"
    codesign --force --options runtime --timestamp \
        --sign "$TLBX_MACOS_SIGNING_IDENTITY" \
        "$APP_BUNDLE"
    codesign --verify --strict --deep "$APP_BUNDLE"
fi

# 6. Create Applications symlink & compressed DMG
ln -s /Applications "$DMG_STAGE/Applications"
mkdir -p "$(dirname "$OUTPUT_DMG")"
rm -f "$OUTPUT_DMG"
STAGE_MB=$(du -sm "$DMG_STAGE" | awk '{print $1}')
DMG_SIZE_MB=$((STAGE_MB + 64))
hdiutil create \
    -volname "tlbx ${CLEAN_VER}" \
    -srcfolder "$DMG_STAGE" \
    -size "${DMG_SIZE_MB}m" \
    -ov \
    -format UDZO \
    "$OUTPUT_DMG" >/dev/null

# 7. Sign & notarize DMG if credentials are present
if [ -n "${TLBX_MACOS_SIGNING_IDENTITY:-}" ]; then
    codesign --force --timestamp --sign "$TLBX_MACOS_SIGNING_IDENTITY" "$OUTPUT_DMG"
    if [ -n "${APPLE_ID:-}" ] && [ -n "${APPLE_TEAM_ID:-}" ] && [ -n "${APPLE_APP_PASSWORD:-}" ]; then
        xcrun notarytool submit "$OUTPUT_DMG" \
            --apple-id "$APPLE_ID" \
            --team-id "$APPLE_TEAM_ID" \
            --password "$APPLE_APP_PASSWORD" \
            --wait
        xcrun stapler staple "$OUTPUT_DMG"
    fi
fi

echo "Built macOS DMG installer: $OUTPUT_DMG"
