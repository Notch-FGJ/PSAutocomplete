param(
    [switch]$Rebuild,
    [switch]$NoBuild,
    [switch]$VtInput
)

$ErrorActionPreference = 'Stop'

$pwshCmd = Get-Command pwsh.exe -ErrorAction Stop
$projectPath = Join-Path $PSScriptRoot 'src\PSAutocomplete\PSAutocomplete.csproj'
$moduleDir = Join-Path $PSScriptRoot 'bin/Release/PSAutocomplete'
$dllPath = Join-Path $moduleDir 'PSAutocomplete.dll'
$hostScript = Join-Path $PSScriptRoot 'Host.ps1'

$needsBuild = $Rebuild -or (-not (Test-Path -LiteralPath $dllPath))
if (-not $needsBuild -and -not $NoBuild) {
    $dllTime = (Get-Item -LiteralPath $dllPath).LastWriteTimeUtc
    $newer = Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src/PSAutocomplete') -File |
        Where-Object { $_.Extension -in '.cs','.csproj' -and $_.LastWriteTimeUtc -gt $dllTime }
    $newSpecs = Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src/PSAutocomplete/Specs') -File -Filter '*.json' |
        Where-Object { $_.LastWriteTimeUtc -gt $dllTime }
    $needsBuild = [bool]($newer -or $newSpecs)
    foreach ($file in (Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'module') -File)) {
        $copy = Get-Item -LiteralPath (Join-Path $moduleDir $file.Name) -ErrorAction Ignore
        if (-not $copy -or $file.LastWriteTimeUtc -gt $copy.LastWriteTimeUtc) { $needsBuild = $true }
    }
}

if ($needsBuild -and -not $NoBuild) {
    Write-Host "Building PSAutocomplete..." -ForegroundColor Cyan
    & dotnet build $projectPath -c Release --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed with exit code $LASTEXITCODE"
    }
}

$hostArgs = @('-NoLogo', '-NoProfile', '-NoExit', '-File', $hostScript)
if ($VtInput) { $hostArgs += '-VtInput' }
& $pwshCmd.Source @hostArgs
