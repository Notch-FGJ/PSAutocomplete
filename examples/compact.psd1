# Session-only example. Load with Set-PSAutocompleteOption -Path ./examples/compact.psd1.
@{
    LayoutMode = 'StackedSections'
    Theme = 'TokyoNight'
    MaxColumns = 3
    MaxRows = 6
    ShowTooltips = $false
    KeyMap = @{ 'Ctrl+G' = 'History' }
    # Regexes apply to the whole command before storing it. Use literal test markers.
    SkipCommands = @('(?m)^# skip-history(?:\s|$)')
    MemoryOnlyCommands = @('(?m)^# memory-history(?:\s|$)')
}
