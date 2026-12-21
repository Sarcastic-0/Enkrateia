#!/usr/bin/env bash
set -euo pipefail

if [[ "${EUID}" -ne 0 ]]; then
  echo "Please run as root: sudo bash scripts/linux/uninstall-cleanup.sh"
  exit 1
fi

echo "=== Enkrateia Linux Clean Uninstaller & OS Restoration ==="

echo "[1/4] Stopping and disabling enkrateia.service..."
systemctl disable --now enkrateia.service 2>/dev/null || true
rm -f /etc/systemd/system/enkrateia.service
systemctl daemon-reload

echo "[2/4] Cleaning managed Enkrateia sections from /etc/hosts..."
if [[ -f /etc/hosts ]]; then
  awk '
    /^# >>> ENKRATEIA PERMANENT <<</ { skip=1; next }
    /^# <<< ENKRATEIA PERMANENT >>>/ { skip=0; next }
    /^# >>> ENKRATEIA SESSION <<</   { skip=1; next }
    /^# <<< ENKRATEIA SESSION >>>/   { skip=0; next }
    !skip { print }
  ' /etc/hosts > /etc/hosts.enkrateia.tmp && mv /etc/hosts.enkrateia.tmp /etc/hosts
fi

echo "[3/4] Restoring systemd-resolved drop-in (if present) and flushing DNS..."
if [[ -f /etc/systemd/resolved.conf.d/enkrateia.conf ]]; then
  rm -f /etc/systemd/resolved.conf.d/enkrateia.conf
  systemctl restart systemd-resolved 2>/dev/null || true
fi
resolvectl flush-caches 2>/dev/null || true

echo "[4/4] Removing /opt/enkrateia and desktop launcher..."
rm -rf /opt/enkrateia /run/enkrateia /usr/share/applications/enkrateia.desktop /etc/xdg/autostart/enkrateia.desktop
pkill -f "Enkrateia.UI.Linux" 2>/dev/null || true

echo ""
echo "Clean uninstall complete! (/var/lib/enkrateia was preserved; remove manually if desired.)"
