#!/usr/bin/env bash
set -euo pipefail

# Packages a published NOXToolkit.Desktop Linux x64 folder into a 1-file .deb installer
# Usage: ./installer/package-linux-deb.sh <publish_dir> <version> <output_deb>

PUBLISH_DIR="$1"
VERSION="$2"
OUT_DEB="$3"

STAGE_DIR="$(mktemp -d)"
trap 'rm -rf "${STAGE_DIR}"' EXIT

mkdir -p "${STAGE_DIR}/DEBIAN" \
         "${STAGE_DIR}/opt/nox-toolkit" \
         "${STAGE_DIR}/usr/bin" \
         "${STAGE_DIR}/usr/share/applications"

cp -R "${PUBLISH_DIR}/." "${STAGE_DIR}/opt/nox-toolkit/"
chmod +x "${STAGE_DIR}/opt/nox-toolkit/NOXToolkit.Desktop"
ln -sf "/opt/nox-toolkit/NOXToolkit.Desktop" "${STAGE_DIR}/usr/bin/nox-toolkit"

cat > "${STAGE_DIR}/usr/share/applications/nox-toolkit.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=NOX Toolkit
Comment=System Performance, Network & Hardware Monitor
Exec=/opt/nox-toolkit/NOXToolkit.Desktop
Terminal=false
Categories=System;Utility;
EOF

cat > "${STAGE_DIR}/DEBIAN/control" <<EOF
Package: nox-toolkit
Version: ${VERSION}
Section: utils
Priority: optional
Architecture: amd64
Maintainer: NOXROV <https://github.com/asser00/NOX-Toolkit>
Description: NOX Toolkit — Open-Source System Performance, Hardware & Network Monitor
 Lightweight cross-platform desktop utility for live CPU/RAM/Swap/GPU telemetry,
 persistent SI network traffic history, and safe process management.
EOF

mkdir -p "$(dirname "${OUT_DEB}")"
dpkg-deb --build --root-owner-group "${STAGE_DIR}" "${OUT_DEB}"
echo "Created Linux installer DEB: ${OUT_DEB}"
