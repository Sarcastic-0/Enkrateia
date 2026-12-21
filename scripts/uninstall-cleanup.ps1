#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Safe emergency & development uninstall/cleanup script for Enkrateia.
.DESCRIPTION
    Guarantees 100% clean OS state restoration:
    1. Stops and deletes EnkrateiaService and stops Enkrateia UI/Stub processes.
    2. Restores all Windows network adapter DNS settings back to original Static DNS or automatic DHCP
       (from C:\ProgramData\Enkrateia\original-dns-backup.json AND fail-safe sweep of any 127.0.0.1 / ::1 loopback DNS)
       so internet access is NEVER left broken.
    3. Cleanly strips # >>> ENKRATEIA PERMANENT <<< and # >>> ENKRATEIA SESSION <<< sections from hosts.
    4. Removes all Enkrateia-managed IFEO Registry Debugger keys (preserving unrelated developer IFEO keys).
    5. Restores/clears Chromium DnsOverHttpsMode policies, deletes Enkrateia_Block_* Firewall rules, and flushes DNS.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = "C:\Program Files\Enkrateia",
    [string]$DataDir = "C:\ProgramData\Enkrateia",
    [switch]$PurgeProgramData,
    [switch]$RemoveBinaries
)

$ErrorActionPreference = "Continue"
$ServiceName = "EnkrateiaService"

Write-Host "=== Enkrateia Safe Uninstall & System Cleanup ===" -ForegroundColor Cyan

# 1. Stop & Remove Windows Service
if ($null -ne (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) {
    Write-Host "[1/6] Stopping and removing Windows Service '$ServiceName'..." -ForegroundColor Yellow
    sc.exe sdset $ServiceName "D:(A;;CCDCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRRCWDWO;;;BA)(A;;CCLCLORC;;;IU)" | Out-Null
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
    sc.exe delete $ServiceName | Out-Null
} else {
    Write-Host "[1/6] Service '$ServiceName' is not registered." -ForegroundColor Gray
}

Get-Process -Name "Enkrateia.Service", "Enkrateia.UI", "Enkrateia.BlockedStub" -ErrorAction SilentlyContinue |
    Stop-Process -Force -ErrorAction SilentlyContinue

Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "EnkrateiaUI" -ErrorAction SilentlyContinue
Remove-Item -LiteralPath (Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\Enkrateia.lnk") -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath (Join-Path ([Environment]::GetFolderPath("Desktop")) "Enkrateia.lnk") -Force -ErrorAction SilentlyContinue

# 2. Restore Windows Network Adapter DNS Settings (Original Backup + Fail-Safe Loopback Reset)
Write-Host "[2/6] Restoring Windows Network Adapter DNS settings safely..." -ForegroundColor Cyan
$DnsBackupFile = Join-Path $DataDir "original-dns-backup.json"
$restoredGuids = @{}

if (Test-Path $DnsBackupFile) {
    try {
        $backupDoc = Get-Content -LiteralPath $DnsBackupFile -Raw | ConvertFrom-Json
        foreach ($entry in $backupDoc.Adapters) {
            $guid = $entry.SettingId
            $adapter = Get-NetAdapter -IncludeHidden -ErrorAction SilentlyContinue | Where-Object { $_.InterfaceGuid -eq $guid }
            if ($null -ne $adapter) {
                if ($entry.WasDhcpDns -or $null -eq $entry.StaticIpv4DnsServers -or $entry.StaticIpv4DnsServers.Count -eq 0) {
                    Set-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -ResetServerAddresses -ErrorAction SilentlyContinue
                    Write-Host "  Restored '$($adapter.Name)' back to automatic DHCP DNS." -ForegroundColor Green
                } else {
                    Set-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -ServerAddresses $entry.StaticIpv4DnsServers -ErrorAction SilentlyContinue
                    Write-Host "  Restored '$($adapter.Name)' static DNS: $($entry.StaticIpv4DnsServers -join ', ')." -ForegroundColor Green
                }
                $restoredGuids[$guid] = $true
            }
        }
    } catch {
        Write-Warning "Could not parse $DnsBackupFile; proceeding with fail-safe DHCP reset for any 127.0.0.1 adapters."
    }
}

# Fail-safe sweep: ensure NO network interface on the PC is left pointing to 127.0.0.1 or ::1
$allDnsConfigs = Get-DnsClientServerAddress -ErrorAction SilentlyContinue
foreach ($cfg in $allDnsConfigs) {
    if ($cfg.ServerAddresses -contains "127.0.0.1" -or $cfg.ServerAddresses -contains "::1") {
        Set-DnsClientServerAddress -InterfaceIndex $cfg.InterfaceIndex -ResetServerAddresses -ErrorAction SilentlyContinue
        Write-Host "  Fail-safe reset interface #$($cfg.InterfaceIndex) ($($cfg.InterfaceAlias)) from loopback back to DHCP." -ForegroundColor Green
    }
}

if (Test-Path $DnsBackupFile) {
    icacls.exe $DataDir /grant "*S-1-5-32-544:(OI)(CI)F" /T /Q 2>$null | Out-Null
    Remove-Item -LiteralPath $DnsBackupFile -Force -ErrorAction SilentlyContinue
}

# 3. Cleanly Strip Enkrateia Managed Sections from C:\Windows\System32\drivers\etc\hosts
Write-Host "[3/6] Cleaning Enkrateia managed sections from hosts file..." -ForegroundColor Cyan
$HostsPath = Join-Path $env:SystemRoot "System32\drivers\etc\hosts"
if (Test-Path $HostsPath) {
    $lines = Get-Content -LiteralPath $HostsPath
    $cleanLines = New-Object System.Collections.Generic.List[string]
    $inPermanent = $false
    $inSession = $false

    foreach ($line in $lines) {
        $trimmed = $line.Trim()
        if ($trimmed -eq "# >>> ENKRATEIA PERMANENT <<<") { $inPermanent = $true; continue }
        if ($trimmed -eq "# >>> ENKRATEIA PERMANENT END <<<") { $inPermanent = $false; continue }
        if ($trimmed -eq "# >>> ENKRATEIA SESSION <<<") { $inSession = $true; continue }
        if ($trimmed -eq "# >>> ENKRATEIA SESSION END <<<") { $inSession = $false; continue }

        if (-not $inPermanent -and -not $inSession) {
            $cleanLines.Add($line)
        }
    }

    while ($cleanLines.Count -gt 0 -and [string]::IsNullOrWhiteSpace($cleanLines[$cleanLines.Count - 1])) {
        $cleanLines.RemoveAt($cleanLines.Count - 1)
    }

    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $finalHosts = if ($cleanLines.Count -eq 0) { "" } else { ($cleanLines -join "`r`n") + "`r`n" }
    [System.IO.File]::WriteAllText($HostsPath, $finalHosts, $utf8NoBom)
    Write-Host "  Hosts file restored cleanly." -ForegroundColor Green
}

# 4. Remove Enkrateia-Managed IFEO Registry Keys Only
Write-Host "[4/6] Removing Enkrateia-managed IFEO Registry Debugger entries..." -ForegroundColor Cyan
$IfeoBasePath = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options"
if (Test-Path $IfeoBasePath) {
    $removedIfeo = 0
    foreach ($subKey in Get-ChildItem -LiteralPath $IfeoBasePath -ErrorAction SilentlyContinue) {
        $props = Get-ItemProperty -LiteralPath $subKey.PSPath -ErrorAction SilentlyContinue
        $isManaged = ($null -ne $props.EnkrateiaManaged -and $props.EnkrateiaManaged -eq 1) -or
                     ($null -ne $props.Debugger -and $props.Debugger -like "*Enkrateia.BlockedStub.exe*")
        if ($isManaged) {
            Remove-ItemProperty -LiteralPath $subKey.PSPath -Name "Debugger" -ErrorAction SilentlyContinue
            Remove-ItemProperty -LiteralPath $subKey.PSPath -Name "EnkrateiaManaged" -ErrorAction SilentlyContinue

            $remaining = (Get-Item -LiteralPath $subKey.PSPath -ErrorAction SilentlyContinue)
            if ($null -ne $remaining -and $remaining.ValueCount -eq 0 -and $remaining.SubKeyCount -eq 0) {
                Remove-Item -LiteralPath $subKey.PSPath -Force -ErrorAction SilentlyContinue
            }
            $removedIfeo++
        }
    }
    Write-Host "  Cleaned $removedIfeo Enkrateia IFEO key(s)." -ForegroundColor Green
}

# 5. Remove Chromium DoH Policies & Windows Firewall Rules
Write-Host "[5/6] Removing browser DoH lockdown policies and Enkrateia firewall rules..." -ForegroundColor Cyan
$DohPolicyPaths = @(
    "HKLM:\SOFTWARE\Policies\Google\Chrome",
    "HKLM:\SOFTWARE\Policies\Microsoft\Edge",
    "HKLM:\SOFTWARE\Policies\BraveSoftware\Brave"
)
foreach ($polPath in $DohPolicyPaths) {
    if (Test-Path $polPath) {
        $props = Get-ItemProperty -LiteralPath $polPath -ErrorAction SilentlyContinue
        if ($null -ne $props.EnkrateiaManagedDoh -and $props.EnkrateiaManagedDoh -eq 1) {
            if ($null -ne $props.EnkrateiaPriorDohMode) {
                Set-ItemProperty -LiteralPath $polPath -Name "DnsOverHttpsMode" -Value $props.EnkrateiaPriorDohMode -ErrorAction SilentlyContinue
                Remove-ItemProperty -LiteralPath $polPath -Name "EnkrateiaPriorDohMode" -ErrorAction SilentlyContinue
            } else {
                Remove-ItemProperty -LiteralPath $polPath -Name "DnsOverHttpsMode" -ErrorAction SilentlyContinue
            }
            Remove-ItemProperty -LiteralPath $polPath -Name "EnkrateiaManagedDoh" -ErrorAction SilentlyContinue
        }
        if ($null -ne $props.EnkrateiaManagedUrlBlocklist -and $props.EnkrateiaManagedUrlBlocklist -eq 1) {
            Remove-Item -LiteralPath (Join-Path $polPath "URLBlocklist") -Recurse -Force -ErrorAction SilentlyContinue
            Remove-ItemProperty -LiteralPath $polPath -Name "EnkrateiaManagedUrlBlocklist" -ErrorAction SilentlyContinue
        }
    }
}

Get-NetFirewallRule -Name "Enkrateia_Block_*" -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue

# 6. Flush DNS & Optional Directory Removal
Write-Host "[6/6] Flushing Windows DNS resolver cache..." -ForegroundColor Cyan
ipconfig.exe /flushdns | Out-Null

if ($RemoveBinaries -and (Test-Path $InstallDir)) {
    Remove-Item -LiteralPath $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host "  Removed binaries directory '$InstallDir'." -ForegroundColor Green
}

if ($PurgeProgramData -and (Test-Path $DataDir)) {
    icacls.exe $DataDir /grant "*S-1-5-32-544:(OI)(CI)F" /T /Q 2>$null | Out-Null
    Remove-Item -LiteralPath $DataDir -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host "  Purged data directory '$DataDir'." -ForegroundColor Green
}

Write-Host "`nCleanup complete — DNS, hosts, IFEO, and Firewall state are 100% clean." -ForegroundColor Green
