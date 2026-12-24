<p align="center">
  <img src="assets/enkrateia-logo.png" alt="Enkrateia Logo" width="88" height="88" />
</p>

<h1 align="center">Enkrateia</h1>

<p align="center">
  <strong>Cross-platform (Windows &amp; Linux) tamper-resistant self-control, deep-focus, and dopamine-break enforcement system built on .NET 8.</strong>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-8.0%20LTS-512BD4?style=flat-square&logo=dotnet" alt=".NET 8" />
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20%7C%20Linux%20x64-0078D6?style=flat-square" alt="Windows & Linux" />
  <img src="https://img.shields.io/badge/License-MIT-10B981?style=flat-square" alt="MIT License" />
  <img src="https://img.shields.io/badge/Tests-142%2F142%20Passing-22C55E?style=flat-square" alt="142/142 Tests" />
  <img src="https://img.shields.io/badge/Version-v3.4.1-6366F1?style=flat-square" alt="v3.4.1" />
</p>

---

**Enkrateia** (*ἐγκράτεια* — self-mastery) is a personal, privileged background enforcement service (`LocalSystem` on Windows / `systemd` on Linux) paired with a frameless obsidian desktop UI (`WebView2` on Windows / `Photino.NET` WebKitGTK on Linux) designed to enforce disciplined **Study**, **Work**, and **Timed Gaming** sessions without relying on willpower alone.

---

## 1-Step Quick Install (Self-Contained — No .NET SDK Required!)

### Windows 10 / 11 (Run PowerShell as Administrator)
```powershell
$z="$env:TEMP\Enkrateia.zip"; $d="$env:TEMP\EnkrateiaInstall"; iwr "https://github.com/Sarcastic-0/Enkrateia/releases/latest/download/Enkrateia-v3.4.1-win-x64.zip" -OutFile $z; Expand-Archive $z $d -Force; powershell -ExecutionPolicy Bypass -File "$d\scripts\install-enkrateia.ps1"
```

### Linux x64 (Ubuntu / Debian / Kali / Arch / Fedora / openSUSE)
Auto-installs `webkit2gtk` + `libnotify`, deploys `/opt/enkrateia/`, locks `/var/lib/enkrateia/` (`0700`), enables `enkrateia.service` + XDG login autostart:
```bash
TMP=$(mktemp -d) && curl -fsSL "https://github.com/Sarcastic-0/Enkrateia/releases/latest/download/Enkrateia-v3.4.1-linux-x64.tar.gz" | tar -xz -C "$TMP" && sudo bash "$TMP/scripts/linux/install-enkrateia.sh"
```

*(Prefer building from source? See [Build & Install From Source](#quick-install--usage) below.)*

---

## Core Features

- **3-Mode System (`Study` / `Work` / `Timed Gaming`):**
  - **Study Mode:** Allows Study apps, hard-blocks Games & Social apps/domains, and schedules automatic Dopamine Breaks.
  - **Work Mode:** Allows Work & Study apps, blocks Games & distractions, and tracks **Work Time** separately from **Study Time**.
  - **Timed Gaming Mode:** Unlocks games for a strict pre-committed budget (while keeping the 24/7 Permanent Blocklist active), displays the 5-minute corner HUD warning, and enforces Hard Cut at `00:00`.
- **Wake-Up & Idle Intentionality Gate (Windows & Linux):** Dedicated **Wake-Up & Idle** control page with `1h / 3.5h / 5h / Custom (15m–12h)` inactivity presets, independent toggles for **PC Startup / Reboot**, **Wake from Sleep / Suspend**, and **Screen Inactivity**, plus an optional **Smart Media / Lecture Guard** (pauses idle detection while audio/video is playing via WASAPI on Windows or `pactl`/`wpctl` on Linux). Enforces a strict **Daily Skip Quota** (max **1 skip/day**, capped at `15m–60m`, **No Consecutive Skips** until a real Study/Work session completes + next day, protected by monotonic clock anti-tamper).
- **Cryptographic 10-Minute Rotating Lockout:** Uses CSPRNG passcodes, **AES-256-GCM** encrypted state, salted **SHA-256** verification, and **monotonic clock protection** (`Environment.TickCount64` + DPAPI-sealed checkpoints) so changing the Windows clock or rebooting mid-session cannot bypass or shorten active blocks.
- **Dynamic Service Hardening & Session-1 UI Watchdog:** Strips `BUILTIN\Administrators` Stop/Pause/Delete rights on `EnkrateiaService` during `STUDY_LOCKED` (auto-restored in `IDLE`/`DOPAMINE_BREAK`), protects `C:\ProgramData\Enkrateia\` with `SYSTEM`-only write ACLs, and relaunches the tray helper automatically if terminated.
- **Dual-Stack Local DNS Sinkhole (`127.0.0.1:53` & `[::1]:53`):** High-speed in-memory `FrozenSet<string>` sinkhole supporting 150,000+ permanent domains with 4096-byte EDNS0 buffers, TTL response cache, 64-concurrency cap, upstream failover (`1.1.1.1` / `8.8.8.8` / ISP backup), and essential allowlist precedence (`config/allowlist-domains.json`).
- **VPN-Proof Universal Browser URL Guard + 24/7 Tor Browser Shield:** Dynamically discovers all installed Windows browsers (`StartMenuInternet` + 25+ Chromium/Gecko profiles), inspects active address bars via Windows UI Automation plus a strict **Window-Title fallback** for portable/UIA-disabled browsers across Windows & Linux, and enforces a **24/7 Tor Browser Shield** (`tor.exe`, `obfs4proxy`, `Tor Browser\Browser\firefox.exe` / `tor-browser`) — **without ever blocking normal Mozilla Firefox or any VPN client/extension**.
- **Vanguard-Safe Passive Valorant Match Grace Period:** Exclusively for `VALORANT-Win64-Shipping.exe`, uses 100% passive `ShooterGame.log` tailing + `GetExtendedUdpTable` socket heuristics (**zero memory reads, zero DLL injection**). Active matches finish safely (preventing AFK penalties) while immediately terminating Valorant within 5 seconds of returning to the Lobby (45m hard cap). All other games receive the non-focus-stealing `WS_EX_NOACTIVATE` 5-minute floating HUD countdown + `05:00`/`01:00` Audio & Toast fallback → Hard Cut.
- **Usage & Activity Analytics:** Passive 1-second foreground screen-time tracker (pauses after 3m AFK) with Today / 7d / 30d KPIs (Study, Work, Gaming, Social), stacked daily trend chart, and automatic detection of newly installed games & apps.
- **Instant URL / Domain Blocklist Checker:** Search any raw URL or domain directly from the Dashboard or Permanent 24/7 tab for an instant O(1) verdict (`✓ Blocked` with exact matched rule, `✓ Allowlisted`, or `✕ Not Found`).
- **Scheduled Self-Cleanup, Anytime Self-Heal & 1-Click Updates:** Monthly (configurable) `IDLE`-only SQLite/WAL/log/DNS maintenance, an **Anytime** zero-bypass **Self-Heal & Diagnostics** tool, and a zero-config **1-Click GitHub Releases Updater** that replaces only `C:\Program Files\Enkrateia\` binaries while 100% preserving `C:\ProgramData\Enkrateia\`.

---

## Architecture (Linux-Ready Core)

```text
Enkrateia.sln
├── src/
│   ├── Enkrateia.Core/              # 100% OS-agnostic state machine, crypto lockout, parser, SQLite, updater
│   ├── Enkrateia.Platform.Windows/  # Dual-stack DNS sinkhole, hosts/IFEO/WMI, Firewall/DoH, Valorant detector, TamperGuard
│   ├── Enkrateia.Service/           # Privileged LocalSystem Windows Service (Single Source of Truth + Named Pipe IPC)
│   ├── Enkrateia.BlockedStub/       # Lightweight IFEO target displaying clean focus-mode block notice
│   ├── Enkrateia.UI/                # Frameless WebView2 obsidian UI + Tray + 5m HUD + BrowserUrlGuard + UsageTracker
│   ├── Enkrateia.Platform.Linux/    # /proc process watchdog, Steam/Lutris/Heroic/XDG scanner, /etc/hosts + SHA-256 guard, Unix socket IPC
│   ├── Enkrateia.Daemon/            # Privileged Linux systemd daemon over /run/enkrateia/enkrateia.sock
│   └── Enkrateia.UI.Linux/          # Lightweight Photino.NET (WebKitGTK) Linux UI sharing the exact same WebUI/
├── blocklists/permanent/            # Drop .txt / .csv / .list domain files here for 24/7 OS-level blocking
├── config/                          # valorant-patterns.json & allowlist-domains.json
├── scripts/                         # Windows (.ps1) & Linux (scripts/linux/*.sh) install/update/uninstall scripts
└── tests/Enkrateia.Tests/           # 142 xUnit unit & integration tests (incl. Vanguard anti-cheat source invariant)
```

---

## Quick Install & Usage

### Prerequisites
- Windows 10/11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (for building from source)
- Microsoft Edge WebView2 Runtime (pre-installed on Windows 11)

### Install (Run PowerShell as Administrator)
```powershell
git clone https://github.com/Sarcastic-0/Enkrateia.git
cd Enkrateia
powershell -ExecutionPolicy Bypass -File .\scripts\install-enkrateia.ps1
```

This publishes binaries to `C:\Program Files\Enkrateia\`, deploys `blocklists/permanent/` and `config/` to `C:\ProgramData\Enkrateia\` with `SYSTEM`-only write ACLs, registers & starts `EnkrateiaService`, and launches the dashboard.

### Adding 24/7 Permanent Blocklists
Drop any `.txt`, `.csv`, or `.list` domain files (plain domains or hosts-formatted `0.0.0.0 example.com`) into `blocklists/permanent/` (or `C:\ProgramData\Enkrateia\blocklists\permanent\` in `IDLE`), then click **Reload Lists** in **Categories & Lists → Permanent 24/7**.

### Clean Uninstall & Full OS Restoration (Windows — Run PowerShell as Administrator)
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\uninstall-cleanup.ps1
```
Safely stops/removes `EnkrateiaService`, restores Windows adapter IPv4 & IPv6 DNS settings from `original-dns-backup.json`, removes all `EnkrateiaManaged` IFEO registry keys, cleans managed `hosts` sections, removes browser DoH/URLBlocklist policies, and flushes DNS.

### Linux Installation (Ubuntu / Debian / Arch / Fedora / Kali x64)
```bash
git clone https://github.com/Sarcastic-0/Enkrateia.git
cd Enkrateia
sudo bash ./scripts/linux/install-enkrateia.sh
```
Installs binaries into `/opt/enkrateia/`, deploys `blocklists/permanent/` & `config/` into `/var/lib/enkrateia/` (`chmod 700` root-only), enables `enkrateia.service` (`systemd`), and creates `/usr/share/applications/enkrateia.desktop`.

To cleanly uninstall on Linux and restore `/etc/hosts` & DNS:
```bash
sudo bash ./scripts/linux/uninstall-cleanup.sh
```

### Build & Run Tests
```powershell
dotnet build Enkrateia.sln -c Release
dotnet test tests\Enkrateia.Tests\Enkrateia.Tests.csproj -c Release
```

---

## Recommended GitHub Topics
`dotnet8` `csharp` `windows-service` `linux` `systemd` `self-control` `productivity` `focus-timer` `dns-sinkhole` `webview2` `wpf` `digital-wellbeing` `pomodoro` `valorant`

## License
MIT — see [LICENSE](LICENSE).
