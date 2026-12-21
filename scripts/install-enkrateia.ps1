#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Builds, deploys, hardens, and starts Enkrateia (LocalSystem Service + WPF UI + 24/7 Permanent Blocklists).
.DESCRIPTION
    1. Publishes Enkrateia.Service, Enkrateia.BlockedStub, and Enkrateia.UI (.NET 8 Release) to C:\Program Files\Enkrateia.
    2. Syncs blocklists\permanent\ (including stevenblack-permanent.txt) and config\valorant-patterns.json to C:\ProgramData\Enkrateia.
    3. Locks down C:\ProgramData\Enkrateia with strict NTFS ACLs (writable ONLY by NT AUTHORITY\SYSTEM).
    4. Registers EnkrateiaService under LocalSystem (Auto start), configures immediate SCM auto-restart recovery, and hardens Service DACL.
    5. Registers Enkrateia.UI tray/HUD startup helper and starts EnkrateiaService.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = "C:\Program Files\Enkrateia",
    [string]$DataDir = "C:\ProgramData\Enkrateia",
    [switch]$SkipLaunchUi
)

$ErrorActionPreference = "Stop"
$ServiceName = "EnkrateiaService"
$RepoRoot = Split-Path -Parent $PSScriptRoot

Write-Host "=== Enkrateia Privileged Installer ===" -ForegroundColor Cyan

$IsPrebuiltBundle = (Test-Path (Join-Path $RepoRoot "Enkrateia.Service.exe")) -and (Test-Path (Join-Path $RepoRoot "Enkrateia.UI.exe"))

# 0. Auto-check WebView2 Runtime (and .NET 8 SDK if building from source), installing via winget if missing
$wv2Reg = Get-ItemProperty -Path "HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}" -ErrorAction SilentlyContinue
if ($null -eq $wv2Reg -and (Get-Command winget -ErrorAction SilentlyContinue)) {
    Write-Host "[0/6] Installing Microsoft Edge WebView2 Runtime via winget..." -ForegroundColor Cyan
    winget install --id Microsoft.EdgeWebView2Runtime --silent --accept-package-agreements --accept-source-agreements | Out-Null
}
if (-not $IsPrebuiltBundle -and -not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    if (Get-Command winget -ErrorAction SilentlyContinue) {
        Write-Host "[0/6] Installing .NET 8 SDK via winget..." -ForegroundColor Cyan
        winget install --id Microsoft.DotNet.SDK.8 --silent --accept-package-agreements --accept-source-agreements | Out-Null
        $env:PATH = [Environment]::GetEnvironmentVariable("PATH", "Machine") + ";" + [Environment]::GetEnvironmentVariable("PATH", "User")
    } else {
        throw ".NET 8 SDK not found. Install it or download the self-contained Windows release ZIP from GitHub Releases."
    }
}

# 1. Stop existing service/UI cleanly before overwriting binaries
$existingSvc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -ne $existingSvc) {
    Write-Host "[1/6] Stopping existing $ServiceName for upgrade..." -ForegroundColor Yellow
    sc.exe sdset $ServiceName "D:(A;;CCDCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRRCWDWO;;;BA)(A;;CCLCLORC;;;IU)" | Out-Null
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
}
Get-Process -Name "Enkrateia.UI", "Enkrateia.BlockedStub" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1

# 2. Deploy binaries (from pre-built self-contained bundle OR publish from source)
Write-Host "[2/6] Deploying Release binaries to '$InstallDir'..." -ForegroundColor Cyan
New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null

if ($IsPrebuiltBundle) {
    Copy-Item -Path (Join-Path $RepoRoot "*") -Destination $InstallDir -Recurse -Force
} else {
    $localNuget = Join-Path $RepoRoot ".nuget\packages"
    $publishExtraArgs = @()
    if (Test-Path $localNuget) {
        $env:NUGET_PACKAGES = $localNuget
    }

    dotnet publish (Join-Path $RepoRoot "src\Enkrateia.Service\Enkrateia.Service.csproj") -c Release -o $InstallDir --nologo @publishExtraArgs
    if ($LASTEXITCODE -ne 0) { throw "Failed to publish Enkrateia.Service." }

    dotnet publish (Join-Path $RepoRoot "src\Enkrateia.BlockedStub\Enkrateia.BlockedStub.csproj") -c Release -o $InstallDir --nologo @publishExtraArgs
    if ($LASTEXITCODE -ne 0) { throw "Failed to publish Enkrateia.BlockedStub." }

    dotnet publish (Join-Path $RepoRoot "src\Enkrateia.UI\Enkrateia.UI.csproj") -c Release -o $InstallDir --nologo @publishExtraArgs
    if ($LASTEXITCODE -ne 0) { throw "Failed to publish Enkrateia.UI." }
}

# 3. Sync Permanent 24/7 Blocklists and Valorant passive regex config to ProgramData
Write-Host "[3/6] Deploying blocklists\permanent\ and config\ to '$DataDir'..." -ForegroundColor Cyan
$DestPermanentDir = Join-Path $DataDir "blocklists\permanent"
$DestConfigDir = Join-Path $DataDir "config"

# Temporarily grant Admin write in case DataDir was already locked to SYSTEM-only from a previous install
if (Test-Path $DataDir) {
    icacls.exe $DataDir /grant "BUILTIN\Administrators:(OI)(CI)F" /T /Q | Out-Null
}

New-Item -ItemType Directory -Path $DestPermanentDir -Force | Out-Null
New-Item -ItemType Directory -Path $DestConfigDir -Force | Out-Null

$SourcePermanentDir = Join-Path $RepoRoot "blocklists\permanent"
if (Test-Path $SourcePermanentDir) {
    Copy-Item -Path (Join-Path $SourcePermanentDir "*") -Destination $DestPermanentDir -Recurse -Force
}

$SourceValorantConfig = Join-Path $RepoRoot "config\valorant-patterns.json"
if (Test-Path $SourceValorantConfig) {
    Copy-Item -Path $SourceValorantConfig -Destination (Join-Path $DestConfigDir "valorant-patterns.json") -Force
}

$SourceAllowlistConfig = Join-Path $RepoRoot "config\allowlist-domains.json"
if (Test-Path $SourceAllowlistConfig) {
    Copy-Item -Path $SourceAllowlistConfig -Destination (Join-Path $DestConfigDir "allowlist-domains.json") -Force
}

$SourceIco = Join-Path $RepoRoot "assets\enkrateia.ico"
if (Test-Path $SourceIco) {
    Copy-Item -Path $SourceIco -Destination (Join-Path $InstallDir "enkrateia.ico") -Force
}

$DestScriptsDir = Join-Path $InstallDir "scripts"
New-Item -ItemType Directory -Path $DestScriptsDir -Force | Out-Null
$SourceUpdateScript = Join-Path $RepoRoot "scripts\update-enkrateia.ps1"
if (Test-Path $SourceUpdateScript) {
    Copy-Item -Path $SourceUpdateScript -Destination (Join-Path $DestScriptsDir "update-enkrateia.ps1") -Force
}

# 4. Enforce strict NTFS SYSTEM-only write ACLs on C:\ProgramData\Enkrateia
Write-Host "[4/6] Applying strict SYSTEM-only write NTFS ACLs on '$DataDir'..." -ForegroundColor Cyan
icacls.exe $DataDir /inheritance:r | Out-Null
icacls.exe $DataDir /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)RX" "*S-1-5-32-545:(OI)(CI)RX" /T /Q | Out-Null

# 5. Register & Harden EnkrateiaService under NT AUTHORITY\SYSTEM
Write-Host "[5/6] Registering and hardening '$ServiceName' (LocalSystem + Auto-Restart Recovery)..." -ForegroundColor Cyan
$ServiceExePath = Join-Path $InstallDir "Enkrateia.Service.exe"

if ($null -eq (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) {
    sc.exe create $ServiceName binPath= "`"$ServiceExePath`"" start= auto obj= LocalSystem DisplayName= "Enkrateia Self-Control & Enforcement Service" | Out-Null
} else {
    sc.exe config $ServiceName binPath= "`"$ServiceExePath`"" start= auto obj= LocalSystem | Out-Null
}

sc.exe description $ServiceName "Privileged authority enforcing Enkrateia study sessions, dopamine breaks, 24/7 permanent domain sinkhole, and passive Valorant match grace." | Out-Null
Set-Service -Name $ServiceName -StartupType Automatic
sc.exe failure $ServiceName reset= 86400 actions= restart/1000/restart/2000/restart/5000 | Out-Null
sc.exe failureflag $ServiceName 1 | Out-Null

# Harden Service DACL: standard interactive users (IU) have read/status access only (cannot stop/pause/delete)
sc.exe sdset $ServiceName "D:(A;;CCDCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRRCWDWO;;;BA)(A;;CCLCLORC;;;IU)" | Out-Null

# Register desktop UI auto-start (minimized to tray) so BrowserUrlGuard & 5-minute HUD stay active 24/7
$UiExePath = Join-Path $InstallDir "Enkrateia.UI.exe"
$IconPath = Join-Path $InstallDir "enkrateia.ico"
Set-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "EnkrateiaUI" -Value "`"$UiExePath`" --minimized"

# Create Start Menu & Desktop shortcuts with the Enkrateia multi-resolution icon
try {
    $wsh = New-Object -ComObject WScript.Shell
    $shortcutPaths = @(
        (Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\Enkrateia.lnk"),
        (Join-Path ([Environment]::GetFolderPath("Desktop")) "Enkrateia.lnk")
    )
    foreach ($lnkPath in $shortcutPaths) {
        $shortcut = $wsh.CreateShortcut($lnkPath)
        $shortcut.TargetPath = $UiExePath
        $shortcut.WorkingDirectory = $InstallDir
        $shortcut.Description = "Enkrateia — Strict PC Self-Control & Focus Enforcement"
        if (Test-Path $IconPath) {
            $shortcut.IconLocation = "$IconPath,0"
        }
        $shortcut.Save()
    }
} catch {
    Write-Warning "Could not create Start Menu/Desktop shortcuts: $_"
}

# 6. Start Service & UI
Write-Host "[6/6] Starting $ServiceName..." -ForegroundColor Cyan
Start-Service -Name $ServiceName
Start-Sleep -Seconds 2
$svcStatus = Get-Service -Name $ServiceName
Write-Host "Service Status: $($svcStatus.Status)" -ForegroundColor Green

if (-not $SkipLaunchUi -and (Test-Path $UiExePath)) {
    Write-Host "Launching Enkrateia.UI dashboard..." -ForegroundColor Cyan
    Start-Process -FilePath $UiExePath
}

Write-Host "`nEnkrateia installation complete!" -ForegroundColor Green
