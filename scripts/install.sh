#!/usr/bin/env bash
set -euo pipefail

# 1-Click Installer for NOX Toolkit Desktop (macOS Apple Silicon/Intel & Linux x64)
# Usage: curl -fsSL https://raw.githubusercontent.com/asser00/NOX-Toolkit/main/scripts/install.sh | bash

REPO="asser00/NOX-Toolkit"
INSTALL_DIR="${HOME}/.local/share/nox-toolkit"
BIN_DIR="${HOME}/.local/bin"

OS="$(uname -s)"
ARCH="$(uname -m)"

case "${OS}:${ARCH}" in
  Darwin:arm64)  RID="osx-arm64" ;;
  Darwin:x86_64) RID="osx-x64" ;;
  Linux:x86_64)  RID="linux-x64" ;;
  *)
    echo "Unsupported platform: ${OS} ${ARCH}" >&2
    exit 1
    ;;
esac

ASSET_NAME="NOXToolkit-Desktop-${RID}.tar.gz"
echo "=== NOX Toolkit — 1-Click Installer (${RID}) ==="

API_JSON="$(curl -fsSL "https://api.github.com/repos/${REPO}/releases/latest")"
DOWNLOAD_URL="$(echo "${API_JSON}" | grep -oE "\"browser_download_url\": \"[^\"]*${ASSET_NAME}\"" | head -n 1 | cut -d '"' -f 4)"

if [[ -z "${DOWNLOAD_URL}" ]]; then
  echo "Could not find ${ASSET_NAME} in the latest GitHub Release." >&2
  echo "Visit https://github.com/${REPO}/releases to download manually." >&2
  exit 1
fi

TMP_ARCHIVE="$(mktemp "/tmp/${ASSET_NAME}.XXXXXX")"
trap 'rm -f "${TMP_ARCHIVE}"' EXIT

echo "Downloading ${ASSET_NAME}..."
curl -fL "${DOWNLOAD_URL}" -o "${TMP_ARCHIVE}"

mkdir -p "${INSTALL_DIR}" "${BIN_DIR}"
tar -xzf "${TMP_ARCHIVE}" -C "${INSTALL_DIR}"

BIN_TARGET="${INSTALL_DIR}/NOXToolkit.Desktop"
chmod +x "${BIN_TARGET}"
ln -sf "${BIN_TARGET}" "${BIN_DIR}/nox-toolkit"

if [[ "${OS}" == "Linux" ]]; then
  DESKTOP_DIR="${HOME}/.local/share/applications"
  mkdir -p "${DESKTOP_DIR}"
  cat > "${DESKTOP_DIR}/nox-toolkit.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=NOX Toolkit
Comment=System Performance, Network & Hardware Monitor
Exec=${BIN_TARGET}
Terminal=false
Categories=System;Utility;
EOF
  echo "Created Linux application launcher: ${DESKTOP_DIR}/nox-toolkit.desktop"
fi

echo ""
echo "Installed NOX Toolkit cleanly to: ${INSTALL_DIR}"
echo "Run anytime with: nox-toolkit  (ensure ${BIN_DIR} is in your PATH)"
