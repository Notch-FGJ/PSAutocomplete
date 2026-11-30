# Isolated PowerShell 7 host for the PSAutocomplete POC.
# Launched via Start-Poc.ps1 with `pwsh -NoLogo -NoProfile -NoExit -File Host.ps1`.
param([switch]$VtInput)
$ErrorActionPreference = 'Stop'

# Ensure UTF-8 I/O so native CLI completion generators (e.g. fd) and Unicode UI glyphs never garble under -NoProfile.
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
[Console]::InputEncoding = $utf8NoBom
[Console]::OutputEncoding = $utf8NoBom
$OutputEncoding = $utf8NoBom

$dllPath = Join-Path $PSScriptRoot 'src\PSAutocomplete\bin\Release\net10.0\PSAutocomplete.dll'
if (-not (Test-Path -LiteralPath $dllPath)) {
    throw "PSAutocomplete assembly not found: $dllPath. Run Start-Poc.ps1 first."
}

# Load from memory bytes so running POC sessions never lock PSAutocomplete.dll during rebuilds.
$null = [System.Reflection.Assembly]::Load([System.IO.File]::ReadAllBytes($dllPath))

# Register native argument completers for the experimental CLI set so
# CommandCompletion.CompleteInput picks them up automatically.
$nativeGenerators = @(
    @{ Cmd = 'uv'; Args = @('generate-shell-completion', 'powershell') },
    @{ Cmd = 'rg'; Args = @('--generate', 'complete-powershell') },
    @{ Cmd = 'fd'; Args = @('--gen-completions', 'powershell') }
)

$loadedCompleters = [System.Collections.Generic.List[string]]::new()
foreach ($item in $nativeGenerators) {
    if (Get-Command $item.Cmd -ErrorAction SilentlyContinue) {
        try {
            $scriptText = (& $item.Cmd @($item.Args) 2>$null) -join "`n"
            if (-not [string]::IsNullOrWhiteSpace($scriptText)) {
                Invoke-Expression $scriptText
                $loadedCompleters.Add($item.Cmd)
            }
        }
        catch {
            Write-Warning "Failed to register completer for $($item.Cmd): $($_.Exception.Message)"
        }
    }
}

if (Get-Command dotnet -ErrorAction SilentlyContinue) {
    Register-ArgumentCompleter -Native -CommandName dotnet -ScriptBlock {
        param($wordToComplete, $commandAst, $cursorPosition)
        $position = [Math]::Max(0, $cursorPosition - $commandAst.Extent.StartOffset)
        $text = $commandAst.Extent.Text.PadRight($position)
        dotnet complete --position $position $text 2>$null | ForEach-Object {
            [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)
        }
    }
    $loadedCompleters.Add('dotnet')
}

# Distinctive minimal Catppuccin Mocha prompt so the POC shell is easy to tell apart.
function global:prompt {
    $cwd = (Get-Location).Path
    $leaf = Split-Path -Leaf $cwd
    if (-not $leaf) { $leaf = $cwd }
    "`e[38;2;203;166;247m[POC]`e[0m `e[38;2;137;180;250m$leaf`e[0m `e[38;2;148;226;213m❯`e[0m "
}

# Replace the host line reader directly instead of hooking inside PSReadLine.
if ($VtInput) {
    function global:PSConsoleHostReadLine { [PSAutocomplete.Reader]::ReadLine($true) }
} else {
    function global:PSConsoleHostReadLine { [PSAutocomplete.Reader]::ReadLine() }
}

$extra = if ($loadedCompleters.Count -gt 0) { $loadedCompleters -join ', ' } else { 'none' }
Write-Host "`e[38;2;180;190;254mPSAutocomplete POC ready`e[0m `e[38;2;166;173;200m(native engine + $extra)`e[0m"
Write-Host "`e[38;2;108;112;134mKeys: type for live grid · ↓/Tab select & live-fill · ↑ recall on empty · Ctrl+R search · Tab/Enter confirm · Esc undo · exit to quit`e[0m"
