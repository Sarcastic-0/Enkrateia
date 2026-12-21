#!/usr/bin/env bash
set -euo pipefail

if [[ "${EUID}" -ne 0 ]]; then
  echo "Please run as root: sudo bash scripts/linux/install-enkrateia.sh"
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"
INSTALL_DIR="/opt/enkrateia"
DATA_DIR="/var/lib/enkrateia"
SERVICE_FILE="/etc/systemd/system/enkrateia.service"
DESKTOP_FILE="/usr/share/applications/enkrateia.desktop"

echo "=== Enkrateia Linux Installer (Ubuntu / Debian / Arch / Fedora / Kali x64) ==="

echo "[1/5] Stopping existing enkrateia.service (if running)..."
systemctl stop enkrateia.service 2>/dev/null || true

echo "[2/5] Installing binaries into ${INSTALL_DIR}..."
mkdir -p "${INSTALL_DIR}"
if [[ -f "${REPO_ROOT}/Enkrateia.Daemon" && -f "${REPO_ROOT}/Enkrateia.UI.Linux" ]]; then
  # Pre-built release tarball layout
  cp -a "${REPO_ROOT}/." "${INSTALL_DIR}/"
else
  # Source repository build
  dotnet publish "${REPO_ROOT}/src/Enkrateia.Daemon/Enkrateia.Daemon.csproj" -c Release -r linux-x64 --self-contained false -o "${INSTALL_DIR}"
  dotnet publish "${REPO_ROOT}/src/Enkrateia.UI.Linux/Enkrateia.UI.Linux.csproj" -c Release -r linux-x64 --self-contained false -o "${INSTALL_DIR}"
fi
chmod +x "${INSTALL_DIR}/Enkrateia.Daemon" "${INSTALL_DIR}/Enkrateia.UI.Linux" 2>/dev/null || true

echo "[3/5] Deploying permanent blocklists & config into ${DATA_DIR} (root-only 0700)..."
mkdir -p "${DATA_DIR}/blocklists/permanent" "${DATA_DIR}/config"
if [[ -d "${REPO_ROOT}/blocklists/permanent" ]]; then
  cp -an "${REPO_ROOT}/blocklists/permanent/." "${DATA_DIR}/blocklists/permanent/" 2>/dev/null || true
fi
if [[ -f "${REPO_ROOT}/config/allowlist-domains.json" ]]; then
  cp -an "${REPO_ROOT}/config/allowlist-domains.json" "${DATA_DIR}/config/allowlist-domains.json" 2>/dev/null || true
fi
chown -R root:root "${DATA_DIR}"
chmod 700 "${DATA_DIR}"

echo "[4/5] Installing hardened systemd unit (${SERVICE_FILE})..."
cat > "${SERVICE_FILE}" <<EOF
[Unit]
Description=Enkrateia Privileged Focus & Self-Control Daemon
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=root
ExecStart=${INSTALL_DIR}/Enkrateia.Daemon
WorkingDirectory=${INSTALL_DIR}
Restart=always
RestartSec=2
RuntimeDirectory=enkrateia
RuntimeDirectoryMode=0755

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable --now enkrateia.service

echo "[5/5] Creating desktop application launcher (${DESKTOP_FILE})..."
cat > "${DESKTOP_FILE}" <<EOF
[Desktop Entry]
Type=Application
Name=Enkrateia
Comment=Strict PC Self-Control & Focus Enforcer
Exec=${INSTALL_DIR}/Enkrateia.UI.Linux
Icon=${INSTALL_DIR}/WebUI/enkrateia-logo.png
Terminal=false
Categories=Utility;Education;
EOF

echo ""
echo "Enkrateia Linux installation complete!"
systemctl --no-pager status enkrateia.service | head -n 12 || true
