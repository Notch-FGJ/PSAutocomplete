@{
    RootModule = 'PSAutocomplete.psm1'
    ModuleVersion = '0.1.0'
    GUID = '8b8cc5ee-0867-4d1d-a7df-53db7f459128'
    Author = 'Notch-FGJ'
    Copyright = '(c) 2026 Notch-FGJ. All rights reserved.'
    Description = 'In-process PowerShell real-time completion and multiline editing for Windows consoles.'
    PowerShellVersion = '7.6'
    CompatiblePSEditions = @('Core')
    FunctionsToExport = @(
        'Enable-PSAutocomplete'
        'Disable-PSAutocomplete'
        'Get-PSAutocompleteOption'
        'Set-PSAutocompleteOption'
        'Register-PSAutocompleteSpec'
        'Get-PSAutocompleteSpec'
        'Unregister-PSAutocompleteSpec'
        'Get-PSAutocompleteNativeAdapter'
    )
    CmdletsToExport = @()
    AliasesToExport = @()
    VariablesToExport = @()
    PrivateData = @{
        PSData = @{
            Tags = @('PowerShell', 'Autocomplete', 'Completion', 'ReadLine', 'Terminal', 'Console', 'Windows')
            LicenseUri = 'https://github.com/Notch-FGJ/PSAutocomplete/blob/main/LICENSE'
            ProjectUri = 'https://github.com/Notch-FGJ/PSAutocomplete'
            ReleaseNotes = 'Initial 0.1.0 release: in-process multi-column completion grid, two-tier fast/native completion, declarative CLI specs, on-demand native CLI adapters, multiline & grapheme-aware editing, and configurable themes/layouts/keybindings.'
        }
    }
}
