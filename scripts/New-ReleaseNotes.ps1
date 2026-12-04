# Extract the matching version section from CHANGELOG.md and render GitHub Release notes.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ChangelogPath,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$OutputPath,
    [string]$Repository = 'Notch-FGJ/PSAutocomplete'
)

$ErrorActionPreference = 'Stop'

if ($Version -cnotmatch '^\d+\.\d+\.\d+$') {
    throw "Expected a numeric x.y.z version, got '$Version'."
}

$raw = Get-Content -LiteralPath $ChangelogPath -Raw -Encoding UTF8
$escaped = [regex]::Escape($Version)
$match = [regex]::Match($raw, "(?ms)^##\s+\[$escaped\][^\r\n]*\r?\n(?<body>.*?)(?=^##\s+\[|\z)")
if (-not $match.Success) {
    throw "CHANGELOG.md does not contain a '## [$Version]' section: $ChangelogPath"
}

$body = $match.Groups['body'].Value.Trim()
if ([string]::IsNullOrWhiteSpace($body)) {
    throw "CHANGELOG.md section '## [$Version]' is empty."
}

$archive = "PSAutocomplete-$Version-win.zip"
$template = @'
Windows · PowerShell 7.6+ (.NET 10+)

## 安装 / Quick Install

**一键安装（自动校验 SHA-256 并装入用户 `PSModulePath`）**：

```powershell
irm https://raw.githubusercontent.com/__REPO__/main/install.ps1 | iex
```

**手动解压预编译 ZIP**：下载下方 Assets 中的 `__ARCHIVE__`（不是 Source code），可选校验 `__ARCHIVE__.sha256` 后解压导入：

```powershell
Expand-Archive ./__ARCHIVE__ -DestinationPath ./modules
Import-Module ./modules/PSAutocomplete/PSAutocomplete.psd1
```

---

__BODY__

---

完整变更记录：[CHANGELOG.md](https://github.com/__REPO__/blob/__VERSION__/CHANGELOG.md) · 快速上手与文档：[README.md](https://github.com/__REPO__/blob/__VERSION__/README.md)
'@

$notes = $template.
    Replace('__REPO__', $Repository).
    Replace('__ARCHIVE__', $archive).
    Replace('__VERSION__', $Version).
    Replace('__BODY__', $body)

$outDir = Split-Path -Parent $OutputPath
if ($outDir -and -not (Test-Path -LiteralPath $outDir)) {
    $null = New-Item -ItemType Directory -Path $outDir -Force
}
[IO.File]::WriteAllText($OutputPath, ($notes.TrimEnd() + "`n"), [Text.UTF8Encoding]::new($false))
"Generated release notes: $OutputPath"
