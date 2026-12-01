@{
    RootModule = 'PSAutocomplete.psm1'
    ModuleVersion = '0.3.0'
    GUID = '8b8cc5ee-0867-4d1d-a7df-53db7f459128'
    Author = 'PSAutocomplete contributors'
    Description = 'In-process PowerShell completion and multiline editing for Windows consoles.'
    PowerShellVersion = '7.6'
    CompatiblePSEditions = @('Core')
    FunctionsToExport = @('Enable-PSAutocomplete','Disable-PSAutocomplete','Get-PSAutocompleteOption','Set-PSAutocompleteOption',
                          'Register-PSAutocompleteSpec','Get-PSAutocompleteSpec','Unregister-PSAutocompleteSpec','Get-PSAutocompleteNativeAdapter')
    CmdletsToExport = @()
    AliasesToExport = @()
    VariablesToExport = @()
}
