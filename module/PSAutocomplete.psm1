Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or [Environment]::Version.Major -lt 10) { throw 'PSAutocomplete requires Windows and pwsh running .NET 10 or later.' }
$dll = Join-Path $PSScriptRoot 'PSAutocomplete.dll'
$existingType = 'PSAutocomplete.EditorSession' -as [type]
if (-not $existingType) {
    $null = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($dll))
} else {
    # A CLR type cannot be replaced by Import-Module -Force. Reject a mismatched build before taking the hook.
    $stream = [IO.File]::OpenRead($dll)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $mvid = $metadata.GetGuid($metadata.GetModuleDefinition().Mvid)
            if ($mvid -ne $existingType.Assembly.ManifestModule.ModuleVersionId) { throw 'A different editor build is already loaded. Restart pwsh to use this module.' }
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
}
$script:fallback = { param($wordToComplete,$commandAst,$cursorPosition)
    $script:session.Adapters.Complete($wordToComplete,$commandAst,$cursorPosition,$ExecutionContext)
}
$script:session = [PSAutocomplete.EditorSession]::new($PSScriptRoot,$ExecutionContext,$script:fallback)
$script:hook = { [System.Diagnostics.DebuggerHidden()] param() $script:session.ReadLine() }
$script:previous = $null
$script:enabled = $false

function Get-CurrentReader { Get-Item -LiteralPath Function:PSConsoleHostReadLine -ErrorAction Ignore }
function Test-OwnReader {
    $f = Get-CurrentReader
    $null -ne $f -and [object]::ReferenceEquals($f.ScriptBlock, $script:hook)
}
function Enable-PSAutocomplete {
    [CmdletBinding()] param()
    if ($script:enabled -and (Test-OwnReader)) { return }
    $previous = Get-CurrentReader
    if ($previous -and ($previous.Options -band [Management.Automation.ScopedItemOptions]'ReadOnly, Constant')) {
        throw 'PSConsoleHostReadLine is protected; the module has not replaced it.'
    }
    # FunctionInfo is mutable in place: snapshot the bound ScriptBlock before Set-Item.
    $saved = if ($null -ne $previous) { $previous.ScriptBlock }
    $script:session.SetReaderEnabled($true)
    try { Set-Item -LiteralPath Function:global:PSConsoleHostReadLine -Value $script:hook }
    catch { $script:session.SetReaderEnabled($false); throw }
    $script:previous = $saved
    $script:enabled = $true
}
function Disable-PSAutocomplete {
    [CmdletBinding()] param()
    if (-not $script:enabled) { return }
    $script:session.SetReaderEnabled($false)
    # Never overwrite a replacement installed after this module acquired the hook.
    if (Test-OwnReader) {
        if ($null -ne $script:previous) {
            Set-Item -LiteralPath Function:global:PSConsoleHostReadLine -Value $script:previous
        } else { Remove-Item -LiteralPath Function:PSConsoleHostReadLine }
    }
    $script:previous = $null
    $script:enabled = $false
}
function Get-PSAutocompleteOption {
    [CmdletBinding()] param()
    ConvertFrom-Json -AsHashtable -InputObject $script:session.Configuration
}
function Set-PSAutocompleteOption {
    [CmdletBinding(DefaultParameterSetName='Option')]
    param(
        [Parameter(Mandatory,Position=0,ParameterSetName='Option')][hashtable]$Option,
        [Parameter(Mandatory,ParameterSetName='File')][string]$Path,
        [Parameter(Mandatory,ParameterSetName='Reset')][switch]$Reset
    )
    switch ($PSCmdlet.ParameterSetName) {
        'Reset' { $script:session.Reset(); return }
        'File' {
            $file = Get-Item -LiteralPath $Path
            if ($file -isnot [IO.FileInfo]) { throw 'Expected a JSON or PSD1 file.' }
            switch ($file.Extension) {
                '.psd1' { $Option = Import-PowerShellDataFile -LiteralPath $file.FullName }
                '.json' { $script:session.Configure([IO.File]::ReadAllText($file.FullName)); return }
                default { throw 'Expected a .json or .psd1 file.' }
            }
        }
    }
    $script:session.Configure((ConvertTo-Json -InputObject $Option -Depth 12 -Compress -WarningAction Stop))
}

function Get-PSAutocompleteNativeAdapter {
    [CmdletBinding()] param()
    $script:session.Adapters.List()
}

function Register-PSAutocompleteSpec {
    [CmdletBinding(DefaultParameterSetName='File')]
    param(
        [Parameter(Mandatory,Position=0,ParameterSetName='File')][string]$Path,
        [Parameter(Mandatory,ParameterSetName='Data')][hashtable]$Spec,
        [switch]$Force
    )
    if ($PSCmdlet.ParameterSetName -eq 'File') {
        $file = Get-Item -LiteralPath $Path
        if ($file -isnot [IO.FileInfo] -or $file.Extension -ne '.json' -or $file.Length -gt 1MB) { throw 'Expected a CLI spec .json file of at most 1 MiB.' }
        $json = [IO.File]::ReadAllText($file.FullName)
    } else { $json = ConvertTo-Json -InputObject $Spec -Depth 32 -Compress -WarningAction Stop }
    $script:session.RegisterSpec($json, $Force.IsPresent)
}
function Get-PSAutocompleteSpec {
    [CmdletBinding()] param()
    $script:session.GetSpecs()
}
function Unregister-PSAutocompleteSpec {
    [CmdletBinding()] param([Parameter(Mandatory,Position=0)][string]$Name)
    $script:session.UnregisterSpec($Name)
}

$ExecutionContext.SessionState.Module.OnRemove = { try { Disable-PSAutocomplete } finally { $script:session.Adapters.Dispose() } }
Export-ModuleMember -Function Enable-PSAutocomplete,Disable-PSAutocomplete,Get-PSAutocompleteOption,Set-PSAutocompleteOption,Register-PSAutocompleteSpec,Get-PSAutocompleteSpec,Unregister-PSAutocompleteSpec,Get-PSAutocompleteNativeAdapter
Enable-PSAutocomplete
