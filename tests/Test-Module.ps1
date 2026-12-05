# After a Release build. Run every hook change in a throwaway, profile-free session.
[CmdletBinding()]
param([switch]$ChildRun)
$ErrorActionPreference = 'Stop'
if (-not $ChildRun) {
    & (Join-Path $PSHOME 'pwsh.exe') -NoLogo -NoProfile -NonInteractive -File $PSCommandPath -ChildRun
    if ($LASTEXITCODE -ne 0) { throw 'Module integration tests failed.' }; return
}
function Check([bool]$Pass, [string]$Message) { if (-not $Pass) { throw $Message } }
function Hook { (Get-Item -LiteralPath Function:PSConsoleHostReadLine -ErrorAction Ignore).ScriptBlock }
function Same($a,$b) { [object]::ReferenceEquals($a,$b) }
$root = Split-Path -Parent $PSScriptRoot
$manifest = Join-Path $root 'bin/Release/PSAutocomplete/PSAutocomplete.psd1'
$null = Test-ModuleManifest -Path $manifest
$env:PSModulePath = (Join-Path $root 'bin/Release') + [IO.Path]::PathSeparator + $env:PSModulePath
$json = [IO.Path]::GetTempFileName(); $data = [IO.Path]::GetTempFileName()
# Reserve unique fixture paths; Delete in finally only files created by this process.
$jsonFile = "$json.json"; $dataFile = "$data.psd1"
try {
    Import-Module PSReadLine
    $original = Hook; $prompt = (Get-Item Function:prompt).ScriptBlock; $enc = [Console]::OutputEncoding.CodePage
    $global:LASTEXITCODE = 67
    Import-Module PSAutocomplete; $ours=Hook
    $owned = & (Get-Module PSAutocomplete) { $script:session.ReaderHook }
    Check ((-not (Same $original $ours)) -and (Same $ours $owned) -and $null -eq $ours.Module) 'Name import did not acquire its caller-scope hook'
    Enable-PSAutocomplete; Enable-PSAutocomplete; Disable-PSAutocomplete; Disable-PSAutocomplete
    Check (Same (Hook) $original) 'Disable did not restore the original bound PSReadLine block'
    Enable-PSAutocomplete; Import-Module PSAutocomplete -Force; Remove-Module PSAutocomplete
    Check (Same (Hook) $original) 'Force reimport stacked a hook or lost the previous binding'
    Check ((Same $prompt (Get-Item Function:prompt).ScriptBlock) -and [Console]::OutputEncoding.CodePage -eq $enc -and $global:LASTEXITCODE -eq 67) 'Import or unload changed host state'
    'PASS module name import, enable/disable/reimport/remove, exact PSReadLine fallback, host state'

    Remove-Item -LiteralPath Function:PSConsoleHostReadLine
    Import-Module PSAutocomplete; Disable-PSAutocomplete
    Check (-not (Test-Path -LiteralPath Function:PSConsoleHostReadLine)) 'Missing original hook was not restored to absent'
    Enable-PSAutocomplete; function global:PSConsoleHostReadLine { 'external reader' }; $other=Hook
    Disable-PSAutocomplete; Enable-PSAutocomplete; Remove-Module PSAutocomplete
    Check (Same $other (Hook)) 'A later hook was overwritten or not restored on explicit reacquisition'
    Set-Item -LiteralPath Function:global:PSConsoleHostReadLine -Value $original
    'PASS missing, replaced, and reacquired reader'

    Import-Module PSAutocomplete
    [IO.File]::WriteAllText($jsonFile,'{"Theme":"Terminal16","GlyphMode":"Ascii","KeyMap":{"Ctrl+G":"History"}}')
    [IO.File]::WriteAllText($dataFile,"@{ LayoutMode='StackedSections'; MaxColumns=2; Colors=@{Command='#123456'}; SkipCommands=@('^skip') }")
    Set-PSAutocompleteOption -Path $jsonFile; Set-PSAutocompleteOption -Path $dataFile
    $o = Get-PSAutocompleteOption
    Check ($o.Theme -eq 'Terminal16' -and $o.LayoutMode -eq 'StackedSections' -and $o.KeyMap['Ctrl+G'] -eq 'History' -and $o.Colors.Command -eq '#123456' -and $o.SkipCommands.Count -eq 1) 'File config did not merge by field'
    $o.KeyMap.Clear(); Check ((Get-PSAutocompleteOption).KeyMap.Count -eq 1) 'Get exposed live mutable options'
    $before = (Get-PSAutocompleteOption | ConvertTo-Json -Depth 10 -Compress)
    foreach ($bad in @(@{Theme='missing'},@{Unknown=1},@{MaxRows=0;Theme='TokyoNight'},@{KeyMap=@{A='History'}},@{Colors=@{Text='red'}},@{SkipCommands=@('[')},@{HistoryPath='ConsoleHost_history.txt'},@{InlinePrediction='Invalid'},@{TabBehavior='Invalid'})) {
        $rejected=$false; try { Set-PSAutocompleteOption $bad } catch { $rejected=$true }
        Check ($rejected -and $before -ceq (Get-PSAutocompleteOption | ConvertTo-Json -Depth 10 -Compress)) 'Invalid patch changed active configuration'
    }
    Set-PSAutocompleteOption @{ InheritPSReadLineHistory=$false; SmartMultilineEnter=$false; InlinePrediction='None'; AutoAppendSpace=$true; TabBehavior='Cycle'; KeyMap=@{'Ctrl+A'='SelectAll'; 'Ctrl+L'='ClearScreen'; 'PageUp'='PageUp'; 'PageDown'='PageDown'; 'Alt+L'='AcceptSuggestion'; 'Ctrl+F'='AcceptSuggestionWord'} }
    $ux = Get-PSAutocompleteOption
    Check ((-not $ux.InheritPSReadLineHistory) -and (-not $ux.SmartMultilineEnter) -and $ux.InlinePrediction -eq 'None' -and $ux.AutoAppendSpace -and $ux.TabBehavior -eq 'Cycle' -and $ux.KeyMap['Ctrl+A'] -eq 'SelectAll') 'New UX options or KeyMap actions did not apply'
    Set-PSAutocompleteOption @{ LayoutMode=$null; InheritPSReadLineHistory=$null; SmartMultilineEnter=$null; InlinePrediction=$null; AutoAppendSpace=$null; TabBehavior=$null }
    $resetUx = Get-PSAutocompleteOption
    Check ($resetUx.LayoutMode -eq 'SinglePaneSwitch' -and $resetUx.InheritPSReadLineHistory -and $resetUx.SmartMultilineEnter -and $resetUx.InlinePrediction -eq 'History' -and (-not $resetUx.AutoAppendSpace) -and $resetUx.TabBehavior -eq 'Confirm') 'Field reset failed for UX options'
    $ps=[powershell]::Create(); try {
        $otherTheme=$ps.AddScript('param($p) Import-Module $p; (Get-PSAutocompleteOption).Theme; Remove-Module PSAutocomplete').AddArgument($manifest).Invoke()
        Check (-not $ps.HadErrors -and $otherTheme[0] -eq 'CatppuccinMocha' -and (Get-PSAutocompleteOption).Theme -eq 'Terminal16') 'Runspaces shared options'
    } finally { $ps.Dispose() }
    Set-PSAutocompleteOption -Reset; Check ((Get-PSAutocompleteOption).KeyMap.Count -eq 0) 'Full reset failed'
    Set-PSAutocompleteOption -Path (Join-Path $root 'examples/compact.psd1')
    $example = Get-PSAutocompleteOption
    Check ($example.LayoutMode -eq 'StackedSections' -and $example.KeyMap['Ctrl+G'] -eq 'History') 'Documented example did not apply'
    'PASS PSD1/JSON options, atomic failures, snapshots, reset, isolated runspaces'

    $specFile = Join-Path $root 'examples/teamctl.json'
    Register-PSAutocompleteSpec -Path $specFile
    $names=@(Get-PSAutocompleteSpec | Where-Object Enabled | ForEach-Object Name)
    Check (($names -join ',') -eq 'agy,git,teamctl') 'Active spec list'
    $custom=@{version=1;name='git';subcommands=@(@{name='company';argument='path';showPathsOnEmpty=$false})}
    $rejected=$false; try { Register-PSAutocompleteSpec -Spec $custom } catch { $rejected=$true }; Check $rejected 'Unforced built-in override'
    Register-PSAutocompleteSpec -Spec $custom -Force
    Check ((Get-PSAutocompleteSpec | Where-Object Name -eq git).Source -eq 'Session') 'Session override missing'
    foreach($bad in @(@{version=1;name='git';script='no'},@{version=2;name='git'},@{version=1;name='git';argument='native';showPathsOnEmpty=$false},@{version=1;name='git';options=@(@{name='--x';value='script'})})) {
        $rejected=$false; try { Register-PSAutocompleteSpec -Spec $bad -Force } catch { $rejected=$true }; Check $rejected 'Invalid replacement accepted'
    }
    $ps=[powershell]::Create(); try {
        $names=$ps.AddScript('param($p) Import-Module $p; Get-PSAutocompleteSpec | ForEach-Object Source').AddArgument($manifest).Invoke()
        Check (-not $ps.HadErrors -and ($names -join ',') -eq 'BuiltIn,BuiltIn') 'Spec registry leaked to another runspace'
    } finally { $ps.Dispose() }
    Set-PSAutocompleteOption @{BuiltInSpecs=@('agy')}; Unregister-PSAutocompleteSpec git
    Check (-not (Get-PSAutocompleteSpec | Where-Object Name -eq git).Enabled) 'Removal did not restore configured built-in policy'
    $rejected=$false; try { Set-PSAutocompleteOption @{BuiltInSpecs=@('unknown'); NativeCompletion=$false} } catch { $rejected=$true }
    Check ($rejected -and (Get-PSAutocompleteOption).NativeCompletion) 'Invalid source config was not atomic'
    Set-PSAutocompleteOption @{SpecCompletion=$false}; Check (@(Get-PSAutocompleteSpec | Where-Object Enabled).Count -eq 0) 'Spec master switch ignored'
    Set-PSAutocompleteOption -Reset; Check ((Get-PSAutocompleteSpec | Where-Object Name -eq teamctl).Enabled) 'Option reset lost user spec'
    Unregister-PSAutocompleteSpec teamctl
    Check ((Get-PSAutocompleteSpec | Where-Object Name -eq git).Source -eq 'BuiltIn') 'Removed override did not uncover built-in'
    'PASS session JSON/hashtable registration, shadow/remove, atomic validation, source flags and isolated catalogs'
} finally {
    if (Get-Module PSAutocomplete) { Remove-Module PSAutocomplete }
    foreach ($path in $json,$data,$jsonFile,$dataFile) { [IO.File]::Delete($path) }
}
