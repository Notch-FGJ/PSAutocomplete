[CmdletBinding()]
param([switch]$ChildRun, [switch]$ConsoleChild, [string]$CarapacePath, [string]$ResizeDrag, [ValidateSet('plain','wide','lost','panel')][string]$DragPrompt='plain')

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not ($ChildRun -or $ConsoleChild -or $ResizeDrag)) {
    & dotnet build (Join-Path $PSScriptRoot 'PSAutocomplete.Tests.csproj') -c Release --nologo --disable-build-servers
    if ($LASTEXITCODE -ne 0) { throw "Test build failed ($LASTEXITCODE)" }
    # Host.ps1 installs a global prompt and completers. Keep them out of the caller's shell.
    & (Join-Path $PSHOME 'pwsh.exe') -NoLogo -NoProfile -NonInteractive -File $PSCommandPath -ChildRun
    if ($LASTEXITCODE -ne 0) { throw "Phase 1A tests failed ($LASTEXITCODE)" }
    return
}

. (Join-Path $repoRoot 'Host.ps1')
$testDll = Join-Path $PSScriptRoot 'bin/Release/net10.0/PSAutocomplete.Tests.dll'
# Host loads the implementation from bytes; resolve the friend/test assembly in that same context.
$context = [Runtime.Loader.AssemblyLoadContext]::GetLoadContext([PSAutocomplete.Reader].Assembly)
$stream = [IO.File]::OpenRead($testDll)
try { $null = $context.LoadFromStream($stream) } finally { $stream.Dispose() }

if ($ResizeDrag) { [PSAutocomplete.Tests.Phase1B]::ReadDragFixture($ResizeDrag,$DragPrompt); return }
if ($ConsoleChild) {
    # Driven only by fixed inputs in the optional private ConPTY smoke test.
    $file = [IO.Path]::GetTempFileName()
    try {
        [Console]::WriteLine('P1A_FIRST_READY')
        if ([PSAutocomplete.Tests.Phase1A]::ReadPrivateLine($file) -cne '中中😀') { throw 'Incorrect Unicode line' }
        if ([Console]::ReadLine() -cne 'two') { throw 'OS input consumer lost type-ahead' }
        Register-ArgumentCompleter -Native -CommandName dotnet -ScriptBlock {
            $global:LASTEXITCODE = 23; [Console]::WriteLine('P1A_PROVIDER_ENTERED'); Start-Sleep -Seconds 8
            $global:providerFinished = $true; 'late'
        }
        $global:LASTEXITCODE = 47
        [Console]::WriteLine('P1A_SECOND_READY')
        if ([PSAutocomplete.Tests.Phase1A]::ReadPrivateLine($file) -cne '' -or $global:providerFinished -or $global:LASTEXITCODE -ne 47) { throw 'Ctrl+C did not cancel cleanly' }
        [Console]::WriteLine('P1A_THIRD_READY')
        if ([PSAutocomplete.Tests.Phase1A]::ReadPrivateLine($file) -cne 'ok') { throw 'Next reader lost input after Ctrl+C' }
        $saved = @(Get-Content -LiteralPath $file | ForEach-Object { ConvertFrom-Json -InputObject $_ })
        if ($saved.Count -ne 2 -or $saved[0] -cne '中中😀' -or $saved[1] -cne 'ok') { throw 'Unexpected history after cancellation' }
        [Console]::WriteLine('P1B_WIN_READY')
        $line = [PSAutocomplete.Tests.Phase1B]::ReadFixture($file, $false, "from`r`nclipboard")
        if ($line -cne "one 😀`nfrom`nclipboard") { throw "Win32 editing returned: [$line]" }
        $expected = "Write-Output first # comment`nWrite-Output second"
        [Console]::WriteLine('P1B_VT_READY')
        $line = [PSAutocomplete.Tests.Phase1B]::ReadFixture($file, $true, '')
        if ($line -cne $expected) { throw "Bracketed paste returned: [$line]" }
        if (([scriptblock]::Create($line).Invoke() -join ',') -cne 'first,second') { throw 'Pasted command changed meaning' }
        if ([Console]::ReadLine() -cne 'host-tail') { throw 'VT reader consumed or encoded input belonging to the host' }
        [Console]::WriteLine('P1B_RECALL_READY')
        $line = [PSAutocomplete.Tests.Phase1B]::ReadFixture($file, $true, '')
        if ($line -cne $expected) { throw 'VT history query/preview/confirm did not recall the multiline command' }
        foreach ($vt in $false, $true) {
            [Console]::WriteLine("P1B_ARROW_$vt")
            $line = [PSAutocomplete.Tests.Phase1B]::ReadFixture($file, $vt, '')
            if ($line -cne $expected) { throw "Empty-line arrow recall after clearing search (VT=$vt): [$line]" }
        }
        # The demo normally forces UTF-8. Exercise a legacy host in this disposable console instead.
        $savedOutput=[Console]::OutputEncoding; $inCp=[Console]::InputEncoding.CodePage; $pipeCp=$OutputEncoding.CodePage
        try {
            [Console]::OutputEncoding=[Text.Encoding]::GetEncoding(936)
            foreach ($mode in 'Win32','VT') {
                Set-PSAutocompleteOption @{ HistoryMode='Disabled'; InputMode=$mode; KeyMap=@{'Ctrl+G'='AcceptLine'} }
                [Console]::WriteLine("P2_MODULE_READY_$mode")
                $line = PSConsoleHostReadLine
                if ($line -cne '现在 module-line🙂' -or [Console]::ReadLine() -cne 'tail') { throw "Actual module hook lost Unicode text or type-ahead: $mode" }
                if ([Console]::OutputEncoding.CodePage -ne 936 -or [Console]::InputEncoding.CodePage -ne $inCp -or $OutputEncoding.CodePage -ne $pipeCp) { throw "Reader changed host encodings: $mode" }
                [Console]::WriteLine("P2_MODULE_DONE_$mode")
            }
        } finally { [Console]::OutputEncoding=$savedOutput }
        & {
            Set-Alias -Scope Local fd Write-Output
            Set-PSAutocompleteOption @{HistoryMode='Disabled'; InputMode='VT'; KeyMap=@{}; SpecCompletion=$false; HistoryCompletion=$false}
            [Console]::WriteLine('P4_ALIAS_READY')
            $line=PSConsoleHostReadLine
            if ($line -cne 'fd -NoEnumerate' -or (Get-PSAutocompleteNativeAdapter | Where-Object Name -eq fd).State -ne 'NotLoaded') {
                throw "Module read-line hook lost caller-local fd alias: [$line]"
            }
            [Console]::WriteLine('P4_ALIAS_DONE')
        }
        [Console]::WriteLine('P4_VT_TEXT_READY')
        $line=PSConsoleHostReadLine
        if ($line -cne '[int]$x' -or [Console]::ReadLine() -cne 'bracket-tail') { throw "VT bracketed text or cooked tail changed: [$line]" }
        Set-PSAutocompleteOption @{SpecCompletion=$true; HistoryCompletion=$true}
        foreach ($grow in $false,$true) {
            [PSAutocomplete.Tests.Phase1B]::ReadResizeFixture($grow)
            [Console]::WriteLine("P4_RESIZE_DONE_$grow")
        }
        [PSAutocomplete.Tests.Phase1B]::ReadUxFixture()
        [Console]::WriteLine('P4_UX_DONE')
        Register-PSAutocompleteSpec -Spec @{version=1;name='git';options=@(@{name='--cfg=';value='path'},@{name='--dir';value='path'},@{name='--repo';value='native'})} -Force
        Register-ArgumentCompleter -Native -CommandName git -ScriptBlock {
            param($wordToComplete)
            $global:LASTEXITCODE=98
            if ($wordToComplete -eq 'dyn') { 'dynamic-from-session' }
            if ($wordToComplete -eq '.\sr') {
                [Management.Automation.CompletionResult]::new('.\src','plain-path-value','ParameterValue','Literal value, not a directory edit')
            }
        }
        $fixture=[IO.Directory]::CreateTempSubdirectory('psac-spec-').FullName
        $src=[IO.Directory]::CreateDirectory((Join-Path $fixture src)).FullName
        $spaced=Join-Path $fixture 'two words.txt'; [IO.File]::WriteAllText($spaced, '')
        $parent=[IO.Directory]::CreateDirectory((Join-Path $fixture 'parent folder')).FullName
        $leaf=[IO.Directory]::CreateDirectory((Join-Path $parent 'leaf child')).FullName
        Push-Location -LiteralPath $fixture
        try {
            Set-PSAutocompleteOption @{ HistoryMode='Disabled'; InputMode='VT' }
            $global:LASTEXITCODE=47
            foreach ($kind in 'PATH','QUOTED','DISTINCT','DYNAMIC','CD_CHILD','SPEC_CHILD') {
                [Console]::WriteLine("P3_${kind}_READY")
                $line=PSConsoleHostReadLine
                if ($kind -eq 'PATH' -and $line -cne 'git --cfg=.\src\') { throw "Declared path returned [$line]" }
                if ($kind -eq 'DISTINCT' -and $line -cne 'git --dir .\src\') { throw "Provider path lost its distinct directory edit: [$line]" }
                if ($kind -eq 'QUOTED' -and $line -cne "git --cfg='.\two words.txt'") { throw "Quoted path returned [$line]" }
                if ($kind -eq 'DYNAMIC' -and $line -cne 'git --repo dynamic-from-session') { throw "Dynamic argument returned [$line]" }
                if ($kind -eq 'CD_CHILD' -and $line -cne "cd '.\parent folder\leaf child\'") { throw "Native directory continuation returned [$line]" }
                if ($kind -eq 'SPEC_CHILD' -and $line -cne "git --cfg='.\parent folder\leaf child\'") { throw "Spec directory continuation returned [$line]" }
                if ($global:LASTEXITCODE -ne 47) { throw "Spec provider changed LASTEXITCODE" }
            }
        } finally {
            Pop-Location; Unregister-PSAutocompleteSpec git
            [IO.File]::Delete($spaced); [IO.Directory]::Delete($leaf); [IO.Directory]::Delete($parent); [IO.Directory]::Delete($src); [IO.Directory]::Delete($fixture)
        }
        Register-ArgumentCompleter -Native -CommandName git -ScriptBlock {
            param($wordToComplete)
            if ($wordToComplete -eq 're') {
                $global:LASTEXITCODE=23; [Console]::WriteLine('P3_BUSY_ENTERED'); Start-Sleep -Seconds 8
                $global:phase3OldFinished=$true; 'old-native'
            } elseif ($wordToComplete -eq 'sta') {
                if ($global:phase3Delay) { Start-Sleep -Milliseconds $global:phase3Delay }
                [Management.Automation.CompletionResult]::new('status','status','ParameterValue','Duplicate of static status')
                [Management.Automation.CompletionResult]::new('phase3-native','phase3-native','ParameterValue','User provider')
            }
        }
        $global:phase3OldFinished=$false; $global:LASTEXITCODE=47
        [Console]::WriteLine('P3_BUSY_READY')
        $line=PSConsoleHostReadLine
        if ($line -cne 'git remote get-url' -or $global:phase3OldFinished -or $global:LASTEXITCODE -ne 47) { throw "No usable new revision while native was busy: [$line]" }
        [Console]::WriteLine('P3_BUSY_PASS')
        foreach ($i in 0..10) {
            $global:phase3Delay = if ($i -gt 5) { 180 } else { 0 }
            [Console]::WriteLine("P3_READY_$($i)_")
            $sample = [PSAutocomplete.Tests.Phase3]::TimedPrompt($file)
            [Console]::WriteLine("P3_SAMPLE:$($sample):P3_END")
        }
        if ($CarapacePath) {
            # Explicit opt-in to the official executable's single-command bootstrap, in this throwaway child only.
            $app=Get-Item -LiteralPath $CarapacePath
            if ($app -isnot [IO.FileInfo] -or $app.Name -ine 'carapace.exe') { throw 'Expected a trusted carapace.exe path' }
            $env:PATH=$app.DirectoryName+[IO.Path]::PathSeparator+$env:PATH
            $registration=(& $app.FullName git powershell | Out-String)
            if ($LASTEXITCODE -ne 0 -or !$registration.Trim()) { throw 'Failed to get carapace git registration' }
            . ([scriptblock]::Create($registration))
            $global:LASTEXITCODE=47
            [Console]::WriteLine('P3_BRIDGE_READY')
            $line=PSConsoleHostReadLine
            if ($line -cne 'git stage ' -or $global:LASTEXITCODE -ne 47) { throw "Bridge edit/host state: [$line], $global:LASTEXITCODE" }
            [Console]::WriteLine('P3_BRIDGE_PASS')
        }
    } finally { [IO.File]::Delete($file) }
    [Console]::WriteLine('P1A_CONSOLE_PASS'); exit 0
}
[PSAutocomplete.Tests.Phase1A]::Replay() | ForEach-Object { "PASS $_" }
[PSAutocomplete.Tests.Phase1B]::Replay() | ForEach-Object { "PASS $_" }
[PSAutocomplete.Tests.Phase2]::Replay() | ForEach-Object { "PASS $_" }
[PSAutocomplete.Tests.Phase3]::Replay() | ForEach-Object { "PASS $_" }

$cases = @('Get-Ch', 'dotnet bu')
foreach ($cli in @{ uv = 'uv run --a'; fd = 'fd --ex'; rg = 'rg --co' }.GetEnumerator()) {
    if (Get-Command $cli.Key -CommandType Application -ErrorAction SilentlyContinue) { $cases += $cli.Value }
}
$global:LASTEXITCODE = 47
$output = [PSAutocomplete.Reader]::RunCompletionProbes($cases)
if ($output.Count -ne $cases.Count -or @($output -notmatch ' -> [1-9]\d* matches').Count) { throw "Native probes: $output" }
if ($global:LASTEXITCODE -ne 47) { throw 'Successful completion overwrote LASTEXITCODE' }
"PASS $($cases.Count) native probes and successful completion exit-code preservation"

# Use known repository entries as native fallback witnesses; history is off in this probe.
Push-Location -LiteralPath $repoRoot
try {
    $probe = [PSAutocomplete.Tests.Phase3]
    $labels = $probe::GridLabels('git status ')
    if ('--short' -notin $labels -or 'src' -in $labels -or 'Host.ps1' -in $labels) { throw "Blank status grid: $labels" }
    foreach ($inputLine in 'git status sr','git status .\sr','git status -- ','git add ') {
        if ('src' -notin $probe::GridLabels($inputLine)) { throw "Expected a directory for [$inputLine]" }
    }
    if (($probe::GridLabels('agy --effort h') -join ',') -cne 'high' -or $probe::GridLabels('agy --effort Host').Count -ne 0) { throw 'Enum leaked filesystem fallback' }
    if ('Host.ps1' -notin $probe::GridLabels('git status ', $false)) { throw 'Disabling specs did not restore native paths' }
    $cdLine = 'cd ' + (Get-Location).Drive.Name + ':'
    $native = [Management.Automation.CommandCompletion]::CompleteInput($cdLine, $cdLine.Length, $null)
    if (($probe::GridLabels($cdLine) -join '|') -cne ($native.CompletionMatches.ListItemText -join '|')) { throw 'Bare-drive completion changed' }
    Register-ArgumentCompleter -Native -CommandName git -ScriptBlock {
        [Management.Automation.CompletionResult]::new('.\from-provider','.\from-provider','ParameterValue','A literal value, not a provider entry')
        [Management.Automation.CompletionResult]::new('.\omit','omit','ProviderContainer','A directory')
    }
    $labels = $probe::GridLabels('git status ')
    if ('.\from-provider' -notin $labels -or 'omit' -in $labels) { throw 'Filter ignored native result types' }
    'PASS contextual path visibility through real native/fast merge, existing providers, spec off and bare drive'
} finally { Pop-Location }

foreach ($line in 'dotnet bu --help', "'x'; dotnet bu --help", "'x'`ndotnet bu --help") {
    $cc = [Management.Automation.CommandCompletion]::CompleteInput($line, $line.IndexOf('bu') + 2, $null)
    if ('build' -notin $cc.CompletionMatches.CompletionText) { throw "No build result for $line" }
}
'PASS dotnet command-local cursor alone, after a statement, and on a new line'

Register-ArgumentCompleter -Native -CommandName dotnet -ScriptBlock {
    $global:invoked = $true; $global:LASTEXITCODE = 23; throw 'Phase 1A deliberate provider failure'
}
foreach ($state in 'set', 'absent', 'null') {
    if ($state -eq 'set') { $global:LASTEXITCODE = 47 }
    elseif ($state -eq 'null') { $global:LASTEXITCODE = $null }
    else { Remove-Variable LASTEXITCODE -Scope Global -ErrorAction SilentlyContinue }
    $global:invoked = $false
    $null = [PSAutocomplete.Reader]::RunCompletionProbes(@('dotnet phase1a'))
    $var = $ExecutionContext.SessionState.PSVariable.Get('global:LASTEXITCODE')
    if (-not $global:invoked -or ($state -eq 'set' -and $var.Value -ne 47) -or
        ($state -eq 'absent' -and $null -ne $var) -or ($state -eq 'null' -and ($null -eq $var -or $null -ne $var.Value))) {
        throw "Failing provider did not preserve exit-code state '$state'"
    }
}
'PASS failure preserves LASTEXITCODE, including absent and null'

$global:providerEntered = [Threading.ManualResetEventSlim]::new()
$global:providerRanToEnd = $false
try {
    Register-ArgumentCompleter -Native -CommandName dotnet -ScriptBlock {
        $global:LASTEXITCODE = 23; $global:providerEntered.Set()
        Start-Sleep -Seconds 5
        $global:providerRanToEnd = $true; 'unexpected'
    }
    $global:LASTEXITCODE = 47
    [PSAutocomplete.Tests.Phase1A]::CancelRunning($global:providerEntered)
    if ($global:providerRanToEnd -or $global:LASTEXITCODE -ne 47) { throw 'Slow provider was not canceled cleanly' }
    # The diagnostic prints only the first five labels; avoid unrelated Get-Ch* commands on CI hosts.
    $recovered = [PSAutocomplete.Reader]::RunCompletionProbes(@('Get-ChildI'))
    if ($recovered.Count -ne 1 -or $recovered[0] -notmatch ' -> [1-9]\d* matches \[[^\]]*\bGet-ChildItem\b') { throw "Runspace did not recover: $recovered" }
    'PASS in-flight cancellation, no stale publication, restored exit code and reusable runspace'
} finally { $global:providerEntered.Dispose() }
exit 0
