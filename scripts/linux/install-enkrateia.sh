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

IS_PREBUILT=0
if [[ -f "${REPO_ROOT}/Enkrateia.Daemon" && -f "${REPO_ROOT}/Enkrateia.UI.Linux" ]]; then
  IS_PREBUILT=1
fi

echo "=== Enkrateia Linux Installer (Ubuntu / Debian / Kali / Arch / Fedora / openSUSE x64) ==="

echo "[1/6] Checking & installing required desktop runtime dependencies..."
install_deps() {
  if command -v apt-get >/dev/null 2>&1; then
    apt-get update -qq
    apt-get install -y -qq libnotify-bin ca-certificates curl libicu-dev >/dev/null 2>&1 || apt-get install -y -qq libnotify-bin ca-certificates curl >/dev/null 2>&1 || true
    apt-get install -y -qq libwebkit2gtk-4.1-0 >/dev/null 2>&1 || apt-get install -y -qq libwebkit2gtk-4.0-37 >/dev/null 2>&1 || true
    if [[ "${IS_PREBUILT}" -eq 0 ]] && ! command -v dotnet >/dev/null 2>&1; then
      apt-get install -y -qq dotnet-sdk-8.0 || true
    fi
  elif command -v pacman >/dev/null 2>&1; then
    pacman -Sy --noconfirm --needed webkit2gtk-4.1 libnotify ca-certificates curl >/dev/null 2>&1 || true
    if [[ "${IS_PREBUILT}" -eq 0 ]] && ! command -v dotnet >/dev/null 2>&1; then
      pacman -S --noconfirm --needed dotnet-sdk-8.0 || pacman -S --noconfirm --needed dotnet-sdk || true
    fi
  elif command -v dnf >/dev/null 2>&1; then
    dnf install -y -q webkit2gtk4.1 libnotify ca-certificates curl >/dev/null 2>&1 || true
    if [[ "${IS_PREBUILT}" -eq 0 ]] && ! command -v dotnet >/dev/null 2>&1; then
      dnf install -y -q dotnet-sdk-8.0 || true
    fi
  elif command -v zypper >/dev/null 2>&1; then
    zypper --non-interactive install -y libwebkit2gtk-4_1-0 libnotify-tools ca-certificates curl >/dev/null 2>&1 || true
    if [[ "${IS_PREBUILT}" -eq 0 ]] && ! command -v dotnet >/dev/null 2>&1; then
      zypper --non-interactive install -y dotnet-sdk-8.0 || true
    fi
  else
    echo "  Warning: Unsupported package manager. Ensure WebKitGTK 4.1 and libnotify are installed."
  fi
}
install_deps

echo "[2/6] Stopping existing enkrateia.service (if running)..."
systemctl stop enkrateia.service 2>/dev/null || true

echo "[3/6] Installing binaries into ${INSTALL_DIR}..."
mkdir -p "${INSTALL_DIR}"
if [[ "${IS_PREBUILT}" -eq 1 ]]; then
  cp -a "${REPO_ROOT}/." "${INSTALL_DIR}/"
else
  if ! command -v dotnet >/dev/null 2>&1; then
    echo "Error: dotnet SDK 8.0 is required to build from source (or download the pre-built self-contained release tarball)."
    exit 1
  fi
  dotnet publish "${REPO_ROOT}/src/Enkrateia.Daemon/Enkrateia.Daemon.csproj" -c Release -r linux-x64 --self-contained true -o "${INSTALL_DIR}"
  dotnet publish "${REPO_ROOT}/src/Enkrateia.UI.Linux/Enkrateia.UI.Linux.csproj" -c Release -r linux-x64 --self-contained true -o "${INSTALL_DIR}"
fi
chmod +x "${INSTALL_DIR}/Enkrateia.Daemon" "${INSTALL_DIR}/Enkrateia.UI.Linux" 2>/dev/null || true

echo "[4/6] Deploying permanent blocklists & config into ${DATA_DIR} (root-only 0700)..."
mkdir -p "${DATA_DIR}/blocklists/permanent" "${DATA_DIR}/config"
if [[ -d "${REPO_ROOT}/blocklists/permanent" ]]; then
  cp -an "${REPO_ROOT}/blocklists/permanent/." "${DATA_DIR}/blocklists/permanent/" 2>/dev/null || true
fi
if [[ -f "${REPO_ROOT}/config/allowlist-domains.json" ]]; then
  cp -an "${REPO_ROOT}/config/allowlist-domains.json" "${DATA_DIR}/config/allowlist-domains.json" 2>/dev/null || true
fi
chown -R root:root "${DATA_DIR}"
chmod 700 "${DATA_DIR}"

echo "[5/6] Configuring systemd service & safe DNS cache hygiene..."
if command -v systemctl >/dev/null 2>&1 && [[ -d /run/systemd/system ]]; then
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
else
  echo "  Note: systemd is not active in this environment (e.g., container/WSL without systemd). Start manually with: sudo ${INSTALL_DIR}/Enkrateia.Daemon"
fi

# Flush systemd-resolved safely if active (never overwrite /etc/resolv.conf directly)
if command -v resolvectl >/dev/null 2>&1 && systemctl is-active --quiet systemd-resolved 2>/dev/null; then
  resolvectl flush-caches 2>/dev/null || true
fi

echo "[6/6] Creating desktop application launcher & XDG login autostart..."
mkdir -p /usr/share/applications /etc/xdg/autostart "${INSTALL_DIR}/scripts/linux"
if [[ -f "${SCRIPT_DIR}/update-enkrateia.sh" ]]; then
  cp -f "${SCRIPT_DIR}/update-enkrateia.sh" "${INSTALL_DIR}/scripts/linux/update-enkrateia.sh"
  chmod +x "${INSTALL_DIR}/scripts/linux/update-enkrateia.sh"
fi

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

cat > /etc/xdg/autostart/enkrateia.desktop <<EOF
[Desktop Entry]
Type=Application
Name=Enkrateia
Comment=Enkrateia Focus & Wake-Up Intentionality Gate
Exec=${INSTALL_DIR}/Enkrateia.UI.Linux --autostart
Icon=${INSTALL_DIR}/WebUI/enkrateia-logo.png
Terminal=false
X-GNOME-Autostart-enabled=true
EOF

echo ""
echo "Enkrateia Linux installation complete!"
if command -v systemctl >/dev/null 2>&1 && [[ -d /run/systemd/system ]]; then
  systemctl --no-pager status enkrateia.service | head -n 12 || true
fi
