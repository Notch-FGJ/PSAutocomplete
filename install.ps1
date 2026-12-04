<#
.SYNOPSIS
    Install PSAutocomplete from GitHub Releases into the current user's PowerShell Modules directory.
.DESCRIPTION
    Downloads the verified release archive and .sha256 checksum for Windows PowerShell 7.6+,
    validates SHA-256 and the module manifest before installing into a versioned PSModulePath
    directory, and optionally adds `Import-Module PSAutocomplete` to $PROFILE.
.EXAMPLE
    irm https://raw.githubusercontent.com/Notch-FGJ/PSAutocomplete/main/install.ps1 | iex
.EXAMPLE
    ./install.ps1 -AddToProfile
.EXAMPLE
    ./install.ps1 -Version 0.1.0 -NoImport
#>
[CmdletBinding()]
param(
    [string]$Version = 'latest',
    [string]$InstallRoot,
    [switch]$AddToProfile,
    [switch]$NoImport
)

$ErrorActionPreference = 'Stop'

# Compatible with Windows PowerShell 5.1 parser so unsupported shells get a clear message.
$isWindowsHost = ($env:OS -eq 'Windows_NT') -or ($PSVersionTable.Platform -eq 'Win32NT')
if (-not $isWindowsHost) {
    throw 'PSAutocomplete currently supports Windows only.'
}
if ($PSVersionTable.PSEdition -ne 'Core' -or $PSVersionTable.PSVersion -lt [version]'7.6.0') {
    throw "PSAutocomplete requires PowerShell 7.6+ (.NET 10+). Current shell: $($PSVersionTable.PSEdition) $($PSVersionTable.PSVersion). Run this script inside pwsh 7.6+."
}

$repo = 'Notch-FGJ/PSAutocomplete'
$headers = @{
    'User-Agent' = 'PSAutocomplete-Installer'
    'Accept'     = 'application/vnd.github+json'
}

if ($Version -eq 'latest') {
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$repo/releases/latest" -Headers $headers
    $resolvedVersion = [string]$release.tag_name
} else {
    $resolvedVersion = $Version.Trim() -replace '^v', ''
}

if ($resolvedVersion -cnotmatch '^\d+\.\d+\.\d+$') {
    throw "Expected a numeric x.y.z version tag, got '$resolvedVersion'."
}

if ([string]::IsNullOrWhiteSpace($InstallRoot)) {
    $myDocsModules = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'PowerShell\Modules'
    $modulePaths = @($env:PSModulePath -split [IO.Path]::PathSeparator | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($modulePaths -contains $myDocsModules) {
        $InstallRoot = $myDocsModules
    } else {
        $userCandidate = $modulePaths | Where-Object { $_ -like "$HOME*" -and $_ -match 'PowerShell[\\/]Modules$' } | Select-Object -First 1
        $InstallRoot = if ($userCandidate) { $userCandidate } else { $myDocsModules }
    }
}

$moduleRoot = Join-Path $InstallRoot 'PSAutocomplete'
$flatManifest = Join-Path $moduleRoot 'PSAutocomplete.psd1'
if (Test-Path -LiteralPath $flatManifest) {
    throw "Found an unversioned module layout at '$moduleRoot'. Remove or move '$moduleRoot' before installing a versioned release."
}

$targetDir = Join-Path $moduleRoot $resolvedVersion
$archiveName = "PSAutocomplete-$resolvedVersion-win.zip"
$baseUrl = "https://github.com/$repo/releases/download/$resolvedVersion"

$tmpDir = Join-Path ([IO.Path]::GetTempPath()) ("psautocomplete-install-" + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $tmpDir -Force

try {
    $zipPath = Join-Path $tmpDir $archiveName
    $shaPath = Join-Path $tmpDir "$archiveName.sha256"

    Write-Host "Downloading PSAutocomplete $resolvedVersion..." -ForegroundColor Cyan
    Invoke-WebRequest -Uri "$baseUrl/$archiveName" -OutFile $zipPath -Headers @{ 'User-Agent' = 'PSAutocomplete-Installer' }
    Invoke-WebRequest -Uri "$baseUrl/$archiveName.sha256" -OutFile $shaPath -Headers @{ 'User-Agent' = 'PSAutocomplete-Installer' }

    $shaLine = (Get-Content -LiteralPath $shaPath -Raw).Trim()
    if ($shaLine -notmatch '^(?<hash>[0-9a-fA-F]{64})\s+(?<file>.+)$') {
        throw "Unexpected .sha256 file format: '$shaLine'."
    }
    if ($Matches.file.Trim() -cne $archiveName) {
        throw "Checksum filename mismatch: expected '$archiveName', got '$($Matches.file.Trim())'."
    }
    $actualHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash
    if ($actualHash -ine $Matches.hash) {
        throw "SHA-256 mismatch for $archiveName. Expected $($Matches.hash), got $actualHash."
    }
    Write-Host "SHA-256 verified: $($actualHash.ToLowerInvariant())" -ForegroundColor DarkGray

    $stageDir = Join-Path $tmpDir 'stage'
    Expand-Archive -LiteralPath $zipPath -DestinationPath $stageDir -Force

    $stagedModule = Join-Path $stageDir 'PSAutocomplete'
    $stagedManifest = Join-Path $stagedModule 'PSAutocomplete.psd1'
    if (-not (Test-Path -LiteralPath $stagedManifest)) {
        throw "Release archive does not contain PSAutocomplete/PSAutocomplete.psd1."
    }
    $manifestInfo = Test-ModuleManifest -Path $stagedManifest
    if ($manifestInfo.Version.ToString() -cne $resolvedVersion) {
        throw "Manifest version $($manifestInfo.Version) differs from requested version $resolvedVersion."
    }

    $null = New-Item -ItemType Directory -Path $moduleRoot -Force
    if (Test-Path -LiteralPath $targetDir) {
        try {
            Remove-Item -LiteralPath $targetDir -Recurse -Force
        } catch {
            throw "Cannot overwrite '$targetDir' because a file (likely PSAutocomplete.dll) is loaded in an active pwsh session. Close other pwsh windows or restart pwsh and re-run."
        }
    }

    Move-Item -LiteralPath $stagedModule -Destination $targetDir
    Write-Host "Installed PSAutocomplete $resolvedVersion to: $targetDir" -ForegroundColor Green
} finally {
    if (Test-Path -LiteralPath $tmpDir) {
        Remove-Item -LiteralPath $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($AddToProfile) {
    $profilePath = $PROFILE
    $profileDir = Split-Path -Parent $profilePath
    if ($profileDir -and -not (Test-Path -LiteralPath $profileDir)) {
        $null = New-Item -ItemType Directory -Path $profileDir -Force
    }
    $existing = if (Test-Path -LiteralPath $profilePath) { Get-Content -LiteralPath $profilePath -Raw } else { '' }
    if ($existing -notmatch '(?im)^\s*Import-Module\b[^\r\n]*\bPSAutocomplete\b') {
        $prefix = if ($existing.Length -gt 0 -and -not $existing.EndsWith("`n")) { [Environment]::NewLine } else { '' }
        $snippet = "${prefix}# PSAutocomplete$([Environment]::NewLine)Import-Module PSAutocomplete$([Environment]::NewLine)"
        [IO.File]::AppendAllText($profilePath, $snippet, [Text.UTF8Encoding]::new($false))
        Write-Host "Added 'Import-Module PSAutocomplete' to $profilePath" -ForegroundColor Green
    } else {
        Write-Host "Profile already imports PSAutocomplete: $profilePath" -ForegroundColor DarkGray
    }
}

if (-not $NoImport) {
    $loaded = Get-Module -Name PSAutocomplete
    if ($loaded) {
        Write-Host "PSAutocomplete $($loaded.Version) is already loaded in this session. Open a new pwsh window to load $resolvedVersion." -ForegroundColor Yellow
    } else {
        Import-Module -Name (Join-Path $targetDir 'PSAutocomplete.psd1')
        Write-Host "PSAutocomplete $resolvedVersion is now active. Run 'Disable-PSAutocomplete' anytime to restore your previous ReadLine." -ForegroundColor Cyan
    }
}
