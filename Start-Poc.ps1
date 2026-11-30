param(
    [switch]$Rebuild,
    [switch]$NoBuild,
    [switch]$VtInput
)

$ErrorActionPreference = 'Stop'

$pwshCmd = Get-Command pwsh.exe -ErrorAction Stop
$projectPath = Join-Path $PSScriptRoot 'src\PSAutocomplete\PSAutocomplete.csproj'
$dllPath = Join-Path $PSScriptRoot 'src\PSAutocomplete\bin\Release\net10.0\PSAutocomplete.dll'
$hostScript = Join-Path $PSScriptRoot 'Host.ps1'

$needsBuild = $Rebuild -or (-not (Test-Path -LiteralPath $dllPath))
if (-not $needsBuild -and -not $NoBuild) {
    $dllTime = (Get-Item -LiteralPath $dllPath).LastWriteTimeUtc
    $newer = Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src\PSAutocomplete') -Include '*.cs', '*.csproj' -Recurse |
        Where-Object { $_.LastWriteTimeUtc -gt $dllTime } |
        Select-Object -First 1
    if ($newer) { $needsBuild = $true }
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
