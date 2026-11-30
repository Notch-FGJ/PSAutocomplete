[CmdletBinding()]
param([switch]$ChildRun, [switch]$ConsoleChild)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not ($ChildRun -or $ConsoleChild)) {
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
        foreach ($mode in 'Win32','VT') {
            Set-PSAutocompleteOption @{ HistoryMode='Disabled'; InputMode=$mode; KeyMap=@{'Ctrl+G'='AcceptLine'} }
            [Console]::WriteLine("P2_MODULE_READY_$mode")
            $line = PSConsoleHostReadLine
            if ($line -cne 'module-line' -or [Console]::ReadLine() -cne 'tail') { throw "Actual module hook lost text or type-ahead: $mode" }
            [Console]::WriteLine("P2_MODULE_DONE_$mode")
        }
    } finally { [IO.File]::Delete($file) }
    [Console]::WriteLine('P1A_CONSOLE_PASS'); exit 0
}
[PSAutocomplete.Tests.Phase1A]::Replay() | ForEach-Object { "PASS $_" }
[PSAutocomplete.Tests.Phase1B]::Replay() | ForEach-Object { "PASS $_" }
[PSAutocomplete.Tests.Phase2]::Replay() | ForEach-Object { "PASS $_" }

$cases = @('Get-Ch', 'dotnet bu')
foreach ($cli in @{ uv = 'uv run --a'; fd = 'fd --ex'; rg = 'rg --co' }.GetEnumerator()) {
    if (Get-Command $cli.Key -CommandType Application -ErrorAction SilentlyContinue) { $cases += $cli.Value }
}
$global:LASTEXITCODE = 47
$output = [PSAutocomplete.Reader]::RunCompletionProbes($cases)
if ($output.Count -ne $cases.Count -or @($output -notmatch ' -> [1-9]\d* matches').Count) { throw "Native probes: $output" }
if ($global:LASTEXITCODE -ne 47) { throw 'Successful completion overwrote LASTEXITCODE' }
"PASS $($cases.Count) native probes and successful completion exit-code preservation"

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
    if ([PSAutocomplete.Reader]::RunCompletionProbes(@('Get-Ch'))[0] -notmatch 'Get-ChildItem') { throw 'Runspace did not recover' }
    'PASS in-flight cancellation, no stale publication, restored exit code and reusable runspace'
} finally { $global:providerEntered.Dispose() }
exit 0
