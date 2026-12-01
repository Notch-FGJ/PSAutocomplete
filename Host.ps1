# Isolated PowerShell 7 host for the PSAutocomplete POC.
# Launched via Start-Poc.ps1 with `pwsh -NoLogo -NoProfile -NoExit -File Host.ps1`.
param([switch]$VtInput)
$ErrorActionPreference = 'Stop'

# UTF-8 I/O for the isolated demo shell. Production import leaves console encodings alone.
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
[Console]::InputEncoding = $utf8NoBom
[Console]::OutputEncoding = $utf8NoBom
$OutputEncoding = $utf8NoBom

$manifest = Join-Path $PSScriptRoot 'bin/Release/PSAutocomplete/PSAutocomplete.psd1'
if (-not (Test-Path -LiteralPath $manifest)) { throw "Module not built: $manifest. Run Start-Poc.ps1 first." }
Import-Module $manifest
if ($VtInput) { Set-PSAutocompleteOption @{ InputMode = 'VT' } }

# The isolated demo opts in. Production imports never claim the fallback by default.
Set-PSAutocompleteOption @{ AutoLoadNativeCompleters = $true }

# Distinctive minimal Catppuccin Mocha prompt so the POC shell is easy to tell apart.
function global:prompt {
    $cwd = (Get-Location).Path
    $leaf = Split-Path -Leaf $cwd
    if (-not $leaf) { $leaf = $cwd }
    "`e[38;2;203;166;247m[POC]`e[0m `e[38;2;137;180;250m$leaf`e[0m `e[38;2;148;226;213m❯`e[0m "
}

Write-Host "`e[38;2;180;190;254mPSAutocomplete POC ready`e[0m `e[38;2;166;173;200m(native engine + lazy CLI adapters)`e[0m"
Write-Host "`e[38;2;108;112;134mKeys: type for live grid · ↓/Tab select & live-fill · ↑ recall on empty · Ctrl+R search · Tab/Enter confirm · Esc undo · exit to quit`e[0m"
