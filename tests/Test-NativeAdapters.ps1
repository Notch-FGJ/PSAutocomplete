# Run after the Release test build. All registrations/processes below belong to a private child shell.
[CmdletBinding()]
param([switch]$ChildRun)
$ErrorActionPreference = 'Stop'
if (!$ChildRun) {
    & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -NoLogo -NonInteractive -File $PSCommandPath -ChildRun
    if ($LASTEXITCODE) { throw 'Native adapter tests failed.' }; return
}
function Check([bool]$condition,[string]$message) { if (!$condition) { throw $message } }
function Values([string]$line,[int]$pos=$line.Length) {
    [Management.Automation.CommandCompletion]::CompleteInput($line,$pos,$null).CompletionMatches | ForEach-Object CompletionText
}
$root = Split-Path -Parent $PSScriptRoot
$mod = Join-Path $root 'bin/Release/PSAutocomplete'
Import-Module (Join-Path $mod 'PSAutocomplete.psd1')
$global:LASTEXITCODE=67
$enc=[Console]::OutputEncoding.CodePage
try {
    $all=@(Get-PSAutocompleteNativeAdapter)
    Check ($all.Count -ge 30 -and @($all.Name | Select-Object -Unique).Count -eq $all.Count) 'Catalog size/duplicates'
    Check (!$((Get-PSAutocompleteOption).AutoLoadNativeCompleters) -and !@($all | Where-Object State -ne NotLoaded).Count) 'Import/list eagerly loaded a tool'
    Register-ArgumentCompleter -NativeFallback -ScriptBlock {'foreign-fallback'}
    $rejected=$false; try { Set-PSAutocompleteOption @{AutoLoadNativeCompleters=$true; Theme='TokyoNight'} } catch { $rejected=$true }
    Check ($rejected -and (Get-PSAutocompleteOption).Theme -eq 'CatppuccinMocha' -and 'foreign-fallback' -in (Values 'dotnet zzz')) 'Existing fallback was changed or option patch was not atomic'
    Register-ArgumentCompleter -NativeFallback -ScriptBlock $null
    Set-PSAutocompleteOption @{AutoLoadNativeCompleters=$true}
    $null=Values '.\rg.exe --co'; $null=Values 'rg $psacDraft --co'; $null=Values 'rg @psacDraft --co'; $null=Values 'psac-not-in-catalog zzz'
    Set-Alias -Name fd -Value Write-Output
    try { $null=Values 'fd --ex' } finally { Remove-Item Alias:fd }
    Check (!@(Get-PSAutocompleteNativeAdapter | Where-Object State -ne NotLoaded).Count) 'Alias, non-bare, shell syntax or unknown command started a provider'
    # A module-bound callback would see the executable through these local shadows.
    & {
        Set-Alias -Scope Local fd Write-Output
        Check ('--extension' -notin (Values 'fd --ex') -and '-NoEnumerate' -in (Values 'fd -NoEn')) 'Local alias lost native PowerShell precedence'
        function dotnet { param([switch]$FixtureOnly) }
        Check ('build' -notin (Values 'dotnet bu') -and '-FixtureOnly' -in (Values 'dotnet -Fix')) 'Local function lost precedence'
        Check (!@(Get-PSAutocompleteNativeAdapter | Where-Object State -ne NotLoaded).Count) 'Shadowed adapter started or was negatively cached'
        if (Get-Command fd.exe -CommandType Application -ErrorAction Ignore) {
            Check ('--extension' -in (Values 'fd.exe --ex') -and '--extension' -notin (Values 'fd --ex')) 'Explicit executable or warm alias precedence lost'
        }
    }
    $cases=@{
        'uv run --a'='--active'; 'rg --co'='--color'; 'fd --ex'='--extension'; 'dotnet bu'='build'; 'gh rep'='repo'
        'kubectl vers'='version'; 'docker --ver'='--version'; 'rustup tool'='toolchain'; 'starship --ver'='--version'; 'winget sh'='show'
    }
    $tested=@(foreach($q in $cases.Keys){
        $name=$q.Split(' ')[0]; if (!(Get-Command ($name+'.exe') -CommandType Application -ErrorAction Ignore)){continue}
        Check ($cases[$q] -cin (Values $q)) "No expected native result for [$q]"
        Check ((Get-PSAutocompleteNativeAdapter | Where-Object Name -eq $name).State -eq 'Loaded') "No cache for $name"
        $name
    })
    # Identical flags with ordinary versus punctuation-bearing literal data. The generated
    # table path preserves labels/types/tooltips, not just matching insertion strings.
    foreach($row in @(@('rg',"rg 'plain' --co","rg '(foo|bar)' --co",'--color'),
                       @('fd',"fd 'plain' --ex","fd '(a|b)' --ex",'--extension'),
                       @('uv','uv run --with pkgtools --all','uv run --with pkg@1.0 --all','--all-groups'),
                       @('docker','docker ps --format plain --fil',"docker ps --format '{{.Names}}' --fil",'--filter'))){
        if ($row[0] -notin $tested) { continue }
        $actual=@(foreach ($line in $row[1..2]) {
            $matchesFound=[Management.Automation.CommandCompletion]::CompleteInput($line,$line.Length,$null).CompletionMatches
            $hit=@($matchesFound | Where-Object CompletionText -ceq $row[3]); Check ($hit.Count -eq 1) "Missing $($row[3]) for [$line]"
            $hit[0] | Select-Object CompletionText,ListItemText,ResultType,ToolTip | ConvertTo-Json -Compress
        })
        Check ($actual[0] -ceq $actual[1]) "Lost native candidate metadata for $($row[0])"
    }
    $peer=[powershell]::Create()
    try {
        $v=$peer.AddScript({ [Management.Automation.CommandCompletion]::CompleteInput('dotnet bu',9,$null).CompletionMatches | ForEach-Object CompletionText }.ToString()).Invoke()
        Check (!$peer.HadErrors -and 'build' -notin $v) 'Native fallback leaked into a peer runspace'
        if ('rg' -in $tested) {
            # Compare the complete ordered set for the actual regex against the installed official provider.
            $query="rg '(foo|bar)' --co"; $exe=(Get-Command rg.exe -CommandType Application | Select-Object -First 1).Path
            $peer.Commands.Clear()
            $official=$peer.AddScript({ param($exe,$query)
                . ([scriptblock]::Create((& $exe --generate complete-powershell | Out-String)))
                [Management.Automation.CommandCompletion]::CompleteInput($query,$query.Length,$null).CompletionMatches | ForEach-Object CompletionText
            }.ToString()).AddArgument($exe).AddArgument($query).Invoke()
            Check (!$peer.HadErrors -and '--color' -in $official -and ($official -join ',' ) -ceq ((Values $query) -join ',')) 'Regex adapter rows differ from official rg'
            "PASS rg regex: all $($official.Count) official candidates in order"
        }
    } finally { $peer.Dispose() }
    $q="'prefix'; dotnet bu --help"; Check ('build' -in (Values $q ($q.IndexOf('bu')+2))) 'Adapter did not use command-local cursor'
    Set-PSAutocompleteOption @{NativeCompletion=$false}
    Check ('build' -notin (Values 'dotnet bu') -and !@(Get-PSAutocompleteNativeAdapter | Where-Object State -ne NotLoaded).Count) 'NativeCompletion off retained the fallback/cache'
    Set-PSAutocompleteOption @{NativeCompletion=$true}
    Register-ArgumentCompleter -Native -CommandName rg -ScriptBlock { $global:named=$true }
    $global:named=$false; Check ('--color' -notin (Values 'rg --co') -and $global:named) 'Treated an empty named result as missing'
    Register-ArgumentCompleter -Native -CommandName dotnet.exe -ScriptBlock {'named-exe'}
    Check ('named-exe' -in (Values 'dotnet.exe bu')) 'Explicitly registered .exe lost priority'
    Register-ArgumentCompleter -NativeFallback -ScriptBlock {'later-owner'}
    Disable-PSAutocomplete
    Check ('later-owner' -in (Values 'dotnet bu')) 'Disable overwrote later fallback owner'
    $failed=$false; try { Enable-PSAutocomplete } catch { $failed=$true }; Check $failed 'Re-enable stole occupied slot'
    Remove-Module PSAutocomplete
    Check ('later-owner' -in (Values 'dotnet bu') -and $global:LASTEXITCODE -eq 67 -and [Console]::OutputEncoding.CodePage -eq $enc) 'Unload or adapter altered host state'
    Register-ArgumentCompleter -NativeFallback -ScriptBlock $null
    Register-ArgumentCompleter -Native -CommandName dotnet.exe -ScriptBlock $null
    "PASS adapter opt-in, atomic conflict, empty named provider, later owner and $($tested.Count) installed CLIs: $(($tested | Sort-Object) -join ', ')"
} finally { if (Get-Module PSAutocomplete) { Remove-Module PSAutocomplete } }

# A fixed local generator runs via the installed dotnet host and this pwsh.dll. It never reads
# user history, credentials or profiles. A named event synchronizes cancellation with its actual start.
$dir=[IO.Directory]::CreateTempSubdirectory('psac-adapter-').FullName
$worker=Join-Path $dir 'NativeAdapterWorker.ps1'; $catalog=Join-Path $dir 'NativeAdapters.json'
$generator=Join-Path $dir 'fixture.ps1'; $countFile=Join-Path $dir 'count'; $modeFile=Join-Path $dir 'mode'; $pidFile=Join-Path $dir 'pid'
$eventName='Local\psac-adapter-'+[guid]::NewGuid().ToString('N'); $entered=[Threading.EventWaitHandle]::new($false,'ManualReset',$eventName)
$global:psacFixture=$null
try {
    [IO.File]::Copy((Join-Path $mod 'NativeAdapterWorker.ps1'),$worker)
    $body={ param($Counter,$ModeFile,$PidFile,$EventName)
        [IO.File]::AppendAllText($Counter,"generation`n")
        switch ([IO.File]::ReadAllText($ModeFile)) {
            'bad' { 'no completer in this version'; return }
            'slow' {
                [IO.File]::WriteAllText($PidFile,"$PID"); $ready=[Threading.EventWaitHandle]::OpenExisting($EventName)
                try { $null=$ready.Set(); Start-Sleep -Seconds 30 } finally { $ready.Dispose() }
            }
        }
        @'
$env:PSAC_ADAPTER_FIXTURE='only in child'
function Get-PSACFixtureValue { 'from-private-helper' }
Register-ArgumentCompleter -Native -CommandName dotnet -ScriptBlock {
    param($word)
    if ($word -eq 'fail') { throw 'single query failure' }
    if ($word -eq 'ctx') { $env:PSAC_ADAPTER_TEST_CONTEXT; return }
    if ($word -eq 'cwd') { (Get-Location).Path; return }
    Get-PSACFixtureValue
}
'@
    }
    [IO.File]::WriteAllText($generator,$body.ToString())
    $argv=@((Join-Path $PSHOME 'pwsh.dll'),'-NoLogo','-NoProfile','-NonInteractive','-File',$generator,$countFile,$modeFile,$pidFile,$eventName)
    $entries=@(@{name='dotnet';kind='Script';arguments=$argv;source='test fixture'},@{name='psac-missing-test-cli';kind='Dotnet';source='test fixture'})
    [IO.File]::WriteAllText($catalog,(ConvertTo-Json -InputObject $entries -Depth 4)); [IO.File]::WriteAllText($modeFile,'ok')
    $global:psacFixture=[PSAutocomplete.EditorSession]::new($dir,$ExecutionContext,{param($w,$a,$p) $global:psacFixture.Adapters.Complete($w,$a,$p,$ExecutionContext)})
    $global:psacFixture.Configure('{"AutoLoadNativeCompleters":true}'); $global:psacFixture.SetReaderEnabled($true)
    function Cycle { $global:psacFixture.SetReaderEnabled($false); $global:psacFixture.SetReaderEnabled($true) }
    function FixtureState([string]$name='dotnet') { ($global:psacFixture.Adapters.List() | Where-Object Name -eq $name).State }
    function ChildGone {
        $p=Get-Process -Id ([int][IO.File]::ReadAllText($pidFile)) -ErrorAction Ignore
        return !$p -or $p.WaitForExit(2000)
    }
    $null=Values 'psac-missing-test-cli arg'; Check ((FixtureState 'psac-missing-test-cli') -eq 'Missing') 'Missing executable not cached'
    foreach($q in 'dotnet abc','dotnet def') { Check ('from-private-helper' -in (Values $q)) 'Cached module helper lost its scope' }
    Check ([IO.File]::ReadAllLines($countFile).Length -eq 1 -and !$env:PSAC_ADAPTER_FIXTURE -and !(Get-Command Get-PSACFixtureValue -ErrorAction Ignore)) 'Generator re-ran or leaked worker state'
    Check ('from-private-helper' -notin (Values "dotnet 'team@host' abc") -and (FixtureState) -eq 'Loaded') 'Passed protected input to an opaque script provider'
    $null=Values 'dotnet fail'; Check ((FixtureState) -eq 'QueryFailed' -and 'from-private-helper' -in (Values 'dotnet recovered')) 'Transient query failure poisoned provider'
    Push-Location -LiteralPath $dir
    try { Check ($dir -in (Values 'dotnet cwd') -and [IO.File]::ReadAllLines($countFile).Length -eq 1) 'Worker location stale or caused regeneration' }
    finally { Pop-Location }
    $env:PSAC_ADAPTER_TEST_CONTEXT='current-context'; Check ('current-context' -in (Values 'dotnet ctx') -and [IO.File]::ReadAllLines($countFile).Length -eq 2) 'Worker queried a stale host environment'
    Cycle; [IO.File]::WriteAllText($modeFile,'bad'); $null=Values 'dotnet abc'; $null=Values 'dotnet def'
    Check ((FixtureState) -eq 'Failed' -and [IO.File]::ReadAllLines($countFile).Length -eq 3) 'Invalid generator not cached'
    Cycle; [IO.File]::WriteAllText($modeFile,'slow'); $t=[Diagnostics.Stopwatch]::StartNew(); $null=Values 'dotnet slow'
    Check ((FixtureState) -eq 'TimedOut' -and $t.Elapsed.TotalSeconds -lt 12 -and (ChildGone)) 'Timed-out generator or descendant still running'
    Cycle; $null=$entered.Reset()
    $context=[Runtime.Loader.AssemblyLoadContext]::GetLoadContext([PSAutocomplete.Reader].Assembly)
    $dll=[IO.File]::OpenRead((Join-Path $PSScriptRoot 'bin/Release/net10.0/PSAutocomplete.Tests.dll'))
    try { $null=$context.LoadFromStream($dll) } finally { $dll.Dispose() }
    [PSAutocomplete.Tests.Phase1A]::CancelOnSignal($entered,$global:psacFixture.Adapters)
    Check ((FixtureState) -ne 'TimedOut' -and (ChildGone)) 'Prompt cancellation left a descendant or poisoned the cache'
    [IO.File]::WriteAllText($modeFile,'ok'); Check ('from-private-helper' -in (Values 'dotnet resumed')) 'Canceled prompt could not restart'
    $global:psacFixture.SetReaderEnabled($false); Check ('from-private-helper' -notin (Values 'dotnet bu')) 'Disabled provider remained registered in host'
    'PASS missing/malformed negative cache, one generator per session, helper isolation, current directory/environment, deadline, process-tree cancellation and reuse'
} finally {
    if ($global:psacFixture) { $global:psacFixture.SetReaderEnabled($false); $global:psacFixture.Adapters.Dispose() }
    $entered.Dispose()
    foreach ($f in $worker,$catalog,$generator,$countFile,$modeFile,$pidFile) { [IO.File]::Delete($f) }; [IO.Directory]::Delete($dir)
}
