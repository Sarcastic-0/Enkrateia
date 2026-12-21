#Requires -RunAsAdministrator
<#
.SYNOPSIS
    IDLE-only in-place updater for Enkrateia from a GitHub Release ZIP.
.DESCRIPTION
    Downloads the specified Enkrateia release ZIP (or latest GitHub Release from -RepoUrl),
    stops EnkrateiaService & Enkrateia.UI, replaces ONLY binaries inside C:\Program Files\Enkrateia\,
    restarts EnkrateiaService & Enkrateia.UI, and 100% preserves C:\ProgramData\Enkrateia\
    (enkrateia.db, blocklists\permanent\, config\, and original-dns-backup.json).
#>
[CmdletBinding()]
param(
    [string]$LocalZipPath,
    [string]$ReleaseZipUrl,
    [string]$RepoUrl,
    [string]$InstallDir = "C:\Program Files\Enkrateia"
)

$ErrorActionPreference = "Stop"
$ServiceName = "EnkrateiaService"

Write-Host "=== Enkrateia In-Place Updater (Preserves C:\ProgramData\Enkrateia\) ===" -ForegroundColor Cyan

if ([string]::IsNullOrWhiteSpace($LocalZipPath) -and [string]::IsNullOrWhiteSpace($ReleaseZipUrl)) {
    if ([string]::IsNullOrWhiteSpace($RepoUrl)) {
        throw "Provide -LocalZipPath, -ReleaseZipUrl, or -RepoUrl."
    }

    $trimmed = $RepoUrl.Trim().TrimEnd('/') -replace '\.git$', ''
    $uri = [Uri]$trimmed
    $parts = $uri.AbsolutePath.Trim('/').Split('/')
    if ($parts.Length -ne 2) { throw "Invalid GitHub RepoUrl: $RepoUrl" }

    $apiUrl = "https://api.github.com/repos/$($parts[0])/$($parts[1])/releases/latest"
    Write-Host "[1/5] Querying latest release from $apiUrl..." -ForegroundColor Cyan
    $headers = @{ "User-Agent" = "Enkrateia-Updater" }
    $release = Invoke-RestMethod -Uri $apiUrl -Headers $headers
    $zipAsset = $release.assets | Where-Object { $_.name -like "*.zip" } | Select-Object -First 1
    if ($null -eq $zipAsset) { throw "No .zip release asset found in release $($release.tag_name)." }
    $ReleaseZipUrl = $zipAsset.browser_download_url
    Write-Host "  Found release $($release.tag_name): $ReleaseZipUrl" -ForegroundColor Green
}

$stagingDir = Join-Path $env:TEMP ("EnkrateiaUpdate_" + [Guid]::NewGuid().ToString("N"))
$zipFile = Join-Path $stagingDir "enkrateia-release.zip"
$extractDir = Join-Path $stagingDir "extracted"
New-Item -ItemType Directory -Path $extractDir -Force | Out-Null

try {
    if (-not [string]::IsNullOrWhiteSpace($LocalZipPath)) {
        if (-not (Test-Path -LiteralPath $LocalZipPath)) {
            throw "Local update archive not found: $LocalZipPath"
        }
        Write-Host "[2/5] Extracting pre-downloaded release archive..." -ForegroundColor Cyan
        Copy-Item -LiteralPath $LocalZipPath -Destination $zipFile -Force
    }
    else {
        Write-Host "[2/5] Downloading release archive..." -ForegroundColor Cyan
        Invoke-WebRequest -Uri $ReleaseZipUrl -OutFile $zipFile -UseBasicParsing
    }
    Expand-Archive -Path $zipFile -DestinationPath $extractDir -Force

    if (-not (Test-Path (Join-Path $extractDir "Enkrateia.Service.exe"))) {
        throw "Archive does not contain Enkrateia.Service.exe at root. Aborting without modifying installation."
    }

    Write-Host "[3/5] Stopping EnkrateiaService & UI cleanly (IDLE required)..." -ForegroundColor Yellow
    Stop-Service -Name $ServiceName -Force -ErrorAction Stop
    Start-Sleep -Seconds 2
    Get-Process -Name "Enkrateia.UI", "Enkrateia.BlockedStub" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

    Write-Host "[4/5] Replacing binaries in '$InstallDir' (C:\ProgramData\Enkrateia\ untouched)..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    Copy-Item -Path (Join-Path $extractDir "*") -Destination $InstallDir -Recurse -Force

    Write-Host "[5/5] Restarting $ServiceName & Enkrateia.UI..." -ForegroundColor Cyan
    Start-Service -Name $ServiceName
    Start-Sleep -Seconds 2
    $uiExe = Join-Path $InstallDir "Enkrateia.UI.exe"
    if (Test-Path $uiExe) {
        Start-Process -FilePath $uiExe -ArgumentList "--minimized"
    }

    Write-Host "`nIn-place update complete! All user rules, SQLite DB, and 24/7 permanent blocklists were preserved." -ForegroundColor Green
}
finally {
    if (Test-Path $stagingDir) {
        Remove-Item -LiteralPath $stagingDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
