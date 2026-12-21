#!/usr/bin/env bash
set -euo pipefail

if [[ "${EUID}" -ne 0 ]]; then
  echo "Please run as root: sudo bash /opt/enkrateia/scripts/linux/update-enkrateia.sh [--local-tarball <path>]"
  exit 1
fi

INSTALL_DIR="/opt/enkrateia"
LOCAL_TARBALL=""
REPO="Sarcastic-0/Enkrateia"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --local-tarball) LOCAL_TARBALL="$2"; shift 2 ;;
    --repo) REPO="$2"; shift 2 ;;
    *) shift ;;
  esac
done

echo "=== Enkrateia Linux In-Place Updater (Preserves /var/lib/enkrateia/) ==="
STAGING="$(mktemp -d /tmp/enkrateia-update.XXXXXX)"
cleanup() { rm -rf "${STAGING}"; }
trap cleanup EXIT

TAR_PATH="${STAGING}/enkrateia-linux.tar.gz"
EXTRACT_DIR="${STAGING}/extracted"
mkdir -p "${EXTRACT_DIR}"

if [[ -n "${LOCAL_TARBALL}" && -f "${LOCAL_TARBALL}" ]]; then
  echo "[1/4] Using pre-downloaded release archive: ${LOCAL_TARBALL}"
  cp -f "${LOCAL_TARBALL}" "${TAR_PATH}"
else
  echo "[1/4] Querying latest GitHub Release from ${REPO}..."
  ASSET_URL="$(curl -fsSL -H "User-Agent: Enkrateia-Linux-Updater" "https://api.github.com/repos/${REPO}/releases/latest" \
    | grep -oE 'https://[^"]+linux-x64\.tar\.gz' | head -n 1)"
  if [[ -z "${ASSET_URL}" ]]; then
    echo "Error: Could not locate a linux-x64.tar.gz asset on latest release."
    exit 1
  fi
  echo "  Downloading ${ASSET_URL}..."
  curl -fsSL "${ASSET_URL}" -o "${TAR_PATH}"
fi

tar -xzf "${TAR_PATH}" -C "${EXTRACT_DIR}"
if [[ ! -f "${EXTRACT_DIR}/Enkrateia.Daemon" || ! -f "${EXTRACT_DIR}/Enkrateia.UI.Linux" ]]; then
  echo "Error: Archive missing Enkrateia.Daemon or Enkrateia.UI.Linux. Aborting safely."
  exit 1
fi

echo "[2/4] Stopping enkrateia.service & UI cleanly..."
systemctl stop enkrateia.service 2>/dev/null || true
pkill -f "Enkrateia.UI.Linux" 2>/dev/null || true
sleep 1

echo "[3/4] Replacing binaries in ${INSTALL_DIR} (/var/lib/enkrateia/ untouched)..."
mkdir -p "${INSTALL_DIR}"
cp -a "${EXTRACT_DIR}/." "${INSTALL_DIR}/"
chmod +x "${INSTALL_DIR}/Enkrateia.Daemon" "${INSTALL_DIR}/Enkrateia.UI.Linux" 2>/dev/null || true

echo "[4/4] Restarting enkrateia.service..."
systemctl start enkrateia.service 2>/dev/null || true
echo "In-place Linux update complete! All rules, SQLite DB, and 24/7 permanent blocklists were preserved."
