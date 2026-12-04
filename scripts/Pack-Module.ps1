# Package an already-built Release module from SourceRoot. Never package the caller's working directory by glob.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$SourceRoot, [Parameter(Mandatory)][string]$OutputDirectory, [string]$ExpectedVersion)
$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $SourceRoot).Path
$module = Join-Path $source 'bin/Release/PSAutocomplete'
$manifest = Test-ModuleManifest -Path (Join-Path $module 'PSAutocomplete.psd1')
$version = $manifest.Version.ToString()
if ($ExpectedVersion -and $ExpectedVersion -cne $version) { throw "Tag $ExpectedVersion differs from module $version" }
$dll = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $module 'PSAutocomplete.dll'))
if ($dll.Version.ToString(3) -ne $version) { throw "DLL version $($dll.Version) differs from module $version" }
$out = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
$name = "PSAutocomplete-$version-win.zip"
$zip = Join-Path $out $name
$entries = [ordered]@{}
foreach ($file in 'PSAutocomplete.psd1','PSAutocomplete.psm1','PSAutocomplete.dll','NativeAdapters.json','NativeAdapterWorker.ps1') { $entries["PSAutocomplete/$file"] = Join-Path $module $file }
$entries['PSAutocomplete/LICENSE'] = Join-Path $source 'LICENSE'
$fs = [IO.File]::Open($zip, 'CreateNew', 'Write')
try {
    $archive = [IO.Compression.ZipArchive]::new($fs,'Create',$true)
    try {
        foreach ($e in $entries.GetEnumerator()) { $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,$e.Value,$e.Key,'Optimal') }
    } finally { $archive.Dispose() }
} finally { $fs.Dispose() }
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    if (Compare-Object @($entries.Keys) @($archive.Entries.FullName) -CaseSensitive) { throw 'Unexpected ZIP entries' }
    foreach ($e in $archive.Entries) {
        $stream = $e.Open()
        try { $hash = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
        if ($hash -ne (Get-FileHash -LiteralPath $entries[$e.FullName]).Hash) { throw "Archived bytes differ: $($e.FullName)" }
    }
} finally { $archive.Dispose() }
[IO.File]::WriteAllText("$zip.sha256", "$( (Get-FileHash -LiteralPath $zip).Hash.ToLowerInvariant() )  $name`n")
"Verified $zip ($($entries.Count) files including LICENSE)"
