#!/usr/bin/env bash
set -euo pipefail

# Packages a published NOXToolkit.Desktop macOS folder into a drag-to-Applications .dmg
# Usage: ./installer/package-macos-dmg.sh <publish_dir> <rid> <version> <output_dmg>

PUBLISH_DIR="$1"
RID="$2"
VERSION="$3"
OUT_DMG="$4"

STAGE_DIR="$(mktemp -d)"
trap 'rm -rf "${STAGE_DIR}"' EXIT

APP_BUNDLE="${STAGE_DIR}/NOX Toolkit.app"
mkdir -p "${APP_BUNDLE}/Contents/MacOS" "${APP_BUNDLE}/Contents/Resources"

cp -R "${PUBLISH_DIR}/." "${APP_BUNDLE}/Contents/MacOS/"
chmod +x "${APP_BUNDLE}/Contents/MacOS/NOXToolkit.Desktop"

cat > "${APP_BUNDLE}/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key>
  <string>NOX Toolkit</string>
  <key>CFBundleDisplayName</key>
  <string>NOX Toolkit</string>
  <key>CFBundleIdentifier</key>
  <string>com.noxrov.noxtoolkit</string>
  <key>CFBundleVersion</key>
  <string>${VERSION}</string>
  <key>CFBundleShortVersionString</key>
  <string>${VERSION}</string>
  <key>CFBundleExecutable</key>
  <string>NOXToolkit.Desktop</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>LSMinimumSystemVersion</key>
  <string>12.0</string>
  <key>NSHighResolutionCapable</key>
  <true/>
</dict>
</plist>
EOF

ln -s /Applications "${STAGE_DIR}/Applications"
mkdir -p "$(dirname "${OUT_DMG}")"
rm -f "${OUT_DMG}"

STAGE_MB="$(du -sm "${STAGE_DIR}" | awk '{print $1}')"
DMG_SIZE_MB="$(( STAGE_MB + 80 ))"

hdiutil create \
  -volname "NOX Toolkit ${VERSION} (${RID})" \
  -srcfolder "${STAGE_DIR}" \
  -fs HFS+ \
  -size "${DMG_SIZE_MB}m" \
  -ov \
  -format UDZO \
  "${OUT_DMG}"
echo "Created macOS installer DMG: ${OUT_DMG} (stage ${STAGE_MB} MB, image ${DMG_SIZE_MB} MB)"
