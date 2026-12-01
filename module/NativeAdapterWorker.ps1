# Dot-sourced ONLY in the lazy, profile-free pwsh worker. No registration in the user's runspace.
$script:adapterProviders = @{}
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
            $tokens = $errors = $null
            $ast = [Management.Automation.Language.Parser]::ParseInput($Line, [ref]$tokens, [ref]$errors)
            $command = $ast.Find({param($a) $a -is [Management.Automation.Language.CommandAst]}, $true)
            if (!$command) { throw 'No command at cursor.' }
            foreach ($match in @(& $provider $Word $command $Cursor)) {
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
            if ($provider -eq 'Cobra' -and $prefix.StartsWith('--') -and $prefix.Contains('=')) {
                $split = $prefix.IndexOf('=')+1; $flag = $prefix.Substring(0,$split); $prefix = $prefix.Substring($split)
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
