using namespace System.Management.Automation.Language

# Loaded ONLY in the lazy, profile-free pwsh worker. No registration in the user's runspace.
$script:adapterProviders = @{}
$script:literalTables = @{}
$script:adapterInit = { param($Source, $Target, $Executable)
    $script:targetName = $Target
    # Dynamic scripts that call their own CLI by name must use the executable resolved by the host.
    Set-Alias -Name $Target -Value $Executable -Scope Script -Force
    Set-Alias -Name ($Target+'.exe') -Value $Executable -Scope Script -Force
    function Register-ArgumentCompleter {
        param([switch]$Native, [string[]]$CommandName, [string]$ParameterName, [scriptblock]$ScriptBlock)
        if (!$ParameterName -and ($script:targetName -in $CommandName -or ($script:targetName + '.exe') -in $CommandName)) {
            $script:captured = $ExecutionContext.SessionState.Module.NewBoundScriptBlock($ScriptBlock)
        }
    }
    . ([scriptblock]::Create($Source))
    Export-ModuleMember
}

# Decode stdout explicitly (a redirected Windows pwsh can otherwise use the OEM/ANSI
# codepage and corrupt even the *syntax* of fd's UTF-8 script). Never mutate console CPs.
function Invoke-AdapterExe([string]$Path, [string[]]$Vector, [string]$Cwd, [int]$Limit = 4194304, [hashtable]$EnvOverrides = @{}) {
    $info = [Diagnostics.ProcessStartInfo]::new($Path)
    $info.UseShellExecute = $false; $info.CreateNoWindow = $true; $info.WorkingDirectory = $Cwd
    $info.RedirectStandardOutput = $info.RedirectStandardError = $info.RedirectStandardInput = $true
    $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    foreach ($arg in $Vector) { $info.ArgumentList.Add($arg) }
    foreach ($key in $EnvOverrides.Keys) { $info.Environment[$key] = $EnvOverrides[$key] }
    $proc = [Diagnostics.Process]::new(); $proc.StartInfo = $info; $started = $false
    try {
        $started = $proc.Start(); $proc.StandardInput.Close()
        $discard = $proc.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
        $text = [Text.StringBuilder]::new(); $buf = [char[]]::new(4096)
        while (($n = $proc.StandardOutput.Read($buf,0,$buf.Length)) -gt 0) {
            if ($text.Length + $n -gt $Limit) { throw 'Adapter output limit exceeded.' }
            $null = $text.Append($buf,0,$n)
        }
        $proc.WaitForExit(); $discard.GetAwaiter().GetResult() | Out-Null
        if ($proc.ExitCode -ne 0) { throw 'Adapter executable returned a failure.' }
        $text.ToString()
    } finally {
        try { if ($started -and !$proc.HasExited) { $proc.Kill($true) } } finally { $proc.Dispose() }
    }
}

function ConvertTo-AdapterLiteral([string]$Value) {
    if ($Value -cmatch '\A[a-zA-Z0-9_./:\\=+-]+\z') { return $Value }
    "'" + [Management.Automation.Language.CodeGeneration]::EscapeSingleQuotedStringContent($Value) + "'"
}

# For input with literal shell punctuation, never hand the command line to a generated
# script block: some versions re-evaluate it. clap-style generators embed ordinary data
# rows in a switch. Read just those rows from the installed script's AST, without invoking
# the provider or evaluating any expression. Unrecognized branches offer no candidates.
function Get-AdapterTableMatches($Key, [scriptblock]$Provider, [string]$Name, [CommandAst]$Command, [int]$Cursor, [string]$Prefix) {
    if (!$script:literalTables.ContainsKey($Key)) {
        $cases = @{}
        $table = $Provider.Ast.Find({ param($n) $n -is [SwitchStatementAst] -and
            $n.Flags -eq 'None' -and $n.Condition.Extent.Text -eq '$command' }, $false)
        if ($table) {
            foreach ($arm in $table.Clauses) {
                if ($arm.Item1 -is [StringConstantExpressionAst]) { $cases[$arm.Item1.Value] = $arm.Item2 }
            }
        }
        $script:literalTables[$Key] = $cases
    }
    $cases = $script:literalTables[$Key]; $scope = $Name
    # clap selects a case from leading bare subcommand words, stopping at quoted values
    # and flags. Do not guess a parent scope when that exact case doesn't exist.
    for ($i=1; $i -lt $Command.CommandElements.Count; $i++) {
        $e = $Command.CommandElements[$i]
        if ($e.Extent.EndOffset -ge $Cursor -or $e -isnot [StringConstantExpressionAst] -or $e.StringConstantType -ne 'BareWord' -or $e.Value.StartsWith('-')) { break }
        if ($e.Value.Contains(';')) { return }
        $scope += ';' + $e.Value
    }
    if (!$cases.ContainsKey($scope)) { return }
    $body = $cases[$scope]
    if ($body -is [StatementBlockAst]) {
        $cases[$scope] = @() # Publish rows atomically, and don't repeatedly inspect unsupported shapes.
        $rows = [Collections.Generic.List[Management.Automation.CompletionResult]]::new()
        foreach ($stmt in $body.Statements) {
            if ($stmt -is [BreakStatementAst]) { break }
            if ($stmt -isnot [PipelineAst] -or $stmt.PipelineElements.Count -ne 1) { return }
            $e = $stmt.PipelineElements[0].Expression
            if ($e -isnot [InvokeMemberExpressionAst] -or !$e.Static -or $e.Expression.TypeName.FullName -ne 'CompletionResult' -or
                $e.Member.Value -ne 'new' -or $e.Arguments.Count -ne 4) { return }
            $insert,$label,$type,$tip = $e.Arguments
            if ($insert -isnot [StringConstantExpressionAst] -or $label -isnot [StringConstantExpressionAst] -or $tip -isnot [StringConstantExpressionAst] -or
                $type -isnot [MemberExpressionAst] -or !$type.Static -or $type.Expression.TypeName.FullName -ne 'CompletionResultType' -or
                $type.Member -isnot [StringConstantExpressionAst]) { return }
            $rows.Add([Management.Automation.CompletionResult]::new($insert.Value,$label.Value,$type.Member.Value,$tip.Value))
        }
        $cases[$scope] = $rows
    }
    $cases[$scope] | Where-Object { $_.CompletionText.StartsWith($Prefix,[StringComparison]::OrdinalIgnoreCase) } | Sort-Object ListItemText
}

function Invoke-AdapterWorker {
    param([string]$Name, [string]$Exe, [string]$Kind, [string[]]$Generator, [string]$Directory,
          [string]$Line, [int]$Cursor, [string]$Word, [string[]]$Words)
    $ErrorActionPreference = 'Stop'
    $PSNativeCommandUseErrorActionPreference = $false
    $VerbosePreference = $DebugPreference = $ProgressPreference = 'SilentlyContinue'
    try { Set-Location -LiteralPath $Directory }
    catch { return [pscustomobject]@{ Items=@(); NoFiles=$false; Error='query' } }
    $key = $Name + '|' + $Exe
    try {
        if (!$script:adapterProviders.ContainsKey($key)) {
            $provider = $Kind
            if ($Generator.Count) {
                # Only explicit, project-owned generator argv. Never execute user input or load a profile.
                $source = Invoke-AdapterExe $Exe $Generator $Directory
                if (!$source) { throw 'Generator failed or returned unsupported output.' }
                if ($Kind -eq 'Just' -and $source.Contains('JUST_COMPLETE') -and !$source.Contains('Register-ArgumentCompleter')) {
                    $provider = 'JustDynamic'
                } elseif ($Kind -eq 'Cobra' -and $source.Contains('Register-ArgumentCompleter') -and $source.Contains('__complete')) {
                    # Cobra scripts in the wild can Invoke-Expression on the typed command, read
                    # PSReadLine state and write environment variables. Use their argv protocol instead.
                } else {
                    if (!$source.Contains('Register-ArgumentCompleter')) { throw 'No PowerShell provider in generator output.' }
                    $privateModule = New-Module -ScriptBlock $script:adapterInit -ArgumentList $source,$Name,$Exe
                    $provider = $privateModule.SessionState.PSVariable.GetValue('captured')
                    if ($provider -isnot [scriptblock]) { throw 'Generator did not export a completer for this name.' }
                }
            }
            $script:adapterProviders[$key] = $provider
        }
        $provider = $script:adapterProviders[$key]
        $items = [Collections.Generic.List[object]]::new()
        $noFiles = $false
        if ($provider -is [scriptblock]) {
            # Dispatch on the actual provider, not the catalog hint: Cobra/Just can also
            # produce script blocks. Only fixed argv protocols below receive the original literals.
            $tokens = $errors = $null
            $ast = [Parser]::ParseInput($Line, [ref]$tokens, [ref]$errors)
            $command = $ast.Find({param($a) $a -is [CommandAst]}, $true)
            if (!$command) { throw 'No command at cursor.' }
            if (($Line + $Word).IndexOfAny([char[]]'$`;|&<>(){}@#') -ge 0) {
                $matchesToEmit = @(Get-AdapterTableMatches $key $provider $Name $command $Cursor $Words[-1])
            } else {
                $matchesToEmit = @(& $provider $Word $command $Cursor)
            }
            foreach ($match in $matchesToEmit) {
                if ($null -eq $match -or $items.Count -ge 512) { break }
                if ($match -is [Management.Automation.CompletionResult]) {
                    if ($match.CompletionText) { $items.Add(@($match.CompletionText,$match.ListItemText,$match.ResultType.ToString(),$match.ToolTip)) }
                } elseif ($match -is [string] -and $match) { $items.Add(@($match,$match,'ParameterValue',$match)) }
            }
        } else {
            $directive = 0
            switch ($provider) {
                'Dotnet' { $vector = @('complete','--position',"$Cursor",$Line) }
                'WinGet' { $vector = @('complete',"--word=$Word",'--commandline',$Line,'--position',"$Cursor") }
                'JustDynamic' {
                    $vector = @('--',$Name) + $Words
                }
                'Cobra' { $vector = @('__complete') + $Words }
                default { throw 'Unknown adapter protocol.' }
            }
            $overrides = if ($provider -eq 'JustDynamic') { @{ JUST_COMPLETE='powershell' } } else { @{} }
            $raw = Invoke-AdapterExe $Exe $vector $Directory 1048576 $overrides
            $output = @($raw.TrimEnd([char[]]"`r`n") -split '\r?\n')
            if ($provider -eq 'Cobra') {
                if ($output[-1] -notmatch '^:(\d+)$') { throw 'Invalid Cobra response.' }
                $directive = [int]$Matches[1]; $noFiles = [bool]($directive -band 4)
            }
            $count = $output.Count - [int]($provider -eq 'Cobra')
            if ($directive -band 1) { $count = 0; $noFiles = $false }
            if ($directive -band 24) {
                # Cobra returns file extensions or a directory constraint, not insertion text.
                # Delegate path handling to PowerShell rather than inserting its protocol metadata.
                $count = 0; $noFiles = $false
            }
            $prefix = [string]$Words[-1]; $flag = ''
            if ($provider -eq 'Cobra' -and $prefix -cmatch '\A(--[a-zA-Z0-9][a-zA-Z0-9_.-]*=)') {
                $flag = $Matches[1]; $prefix = $prefix.Substring($flag.Length)
            }
            for ($i=0; $i -lt $count -and $items.Count -lt 512; $i++) {
                $row = [string]$output[$i]
                if (!$row -or $row.StartsWith('_activeHelp_ ')) { continue }
                $value,$tip = $row -split "`t",2
                if (!$value) { continue }; if (!$tip) { $tip = $value }
                $insert = $value
                if ($provider -in 'Cobra','JustDynamic') {
                    if ($provider -eq 'Cobra') {
                        if ($flag -and $value.StartsWith($flag,[StringComparison]::OrdinalIgnoreCase)) { $value = $value.Substring($flag.Length) }
                        if (!$value.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) { continue }
                    }
                    $insert = $flag + (ConvertTo-AdapterLiteral $value)
                }
                $items.Add(@($insert,$value,'ParameterValue',$tip))
            }
            if ($provider -eq 'Cobra' -and !($directive -band 32)) {
                $items.Sort([Comparison[object]]{ param($a,$b) [StringComparer]::OrdinalIgnoreCase.Compare($a[1],$b[1]) })
            }
        }
        [pscustomobject]@{ Items=$items.ToArray(); NoFiles=$noFiles; Error='' }
    } catch {
        # Cache a failed loader, not one transient query (offline context, missing arguments, etc.).
        $stage = if ($script:adapterProviders.ContainsKey($key)) { 'query' } else { 'generator' }
        [pscustomobject]@{ Items=@(); NoFiles=$false; Error=$stage }
    }
}
