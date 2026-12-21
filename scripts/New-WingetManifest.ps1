<#
.SYNOPSIS
  Gera o manifesto do winget (version, installer, defaultLocale) do setup.exe do Capataz.
.EXAMPLE
  .\scripts\New-WingetManifest.ps1 -Version 0.1.0 -SetupPath artifacts\package\capataz-0.1.0-win-x64-setup.exe -OutDir artifacts\winget
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$SetupPath,
    [Parameter(Mandatory)][string]$OutDir
)

$ErrorActionPreference = 'Stop'

if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z][0-9A-Za-z.-]*)?$') {
    throw "Versao invalida: '$Version'. Use o formato 1.2.3 ou 1.2.3-beta.1."
}
if (-not (Test-Path -LiteralPath $SetupPath -PathType Leaf)) {
    throw "Arquivo nao encontrado: $SetupPath"
}

$id = 'DaviLuisSantos.Capataz'
$repo = 'https://github.com/DaviLuisSantos/capataz'
$schema = '1.10.0'
$url = "$repo/releases/download/v$Version/capataz-$Version-win-x64-setup.exe"
$sha = (Get-FileHash -LiteralPath $SetupPath -Algorithm SHA256).Hash.ToUpperInvariant()

$dir = Join-Path (Join-Path $OutDir $id) $Version
New-Item -ItemType Directory -Force -Path $dir | Out-Null

$versionYaml = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.version.$schema.schema.json
PackageIdentifier: $id
PackageVersion: $Version
DefaultLocale: en-US
ManifestType: version
ManifestVersion: $schema
"@

$installerYaml = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.installer.$schema.schema.json
PackageIdentifier: $id
PackageVersion: $Version
InstallerType: inno
Scope: user
UpgradeBehavior: install
Dependencies:
  PackageDependencies:
    - PackageIdentifier: Git.Git
Installers:
  - Architecture: x64
    InstallerUrl: $url
    InstallerSha256: $sha
    ProductCode: Capataz
ManifestType: installer
ManifestVersion: $schema
"@

$localeYaml = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.defaultLocale.$schema.schema.json
PackageIdentifier: $id
PackageVersion: $Version
PackageLocale: en-US
Publisher: Davi Luis
PublisherUrl: https://github.com/DaviLuisSantos
PublisherSupportUrl: $repo/issues
PrivacyUrl: $repo/blob/main/docs/privacy.md
Author: Davi Luis
PackageName: Capataz
PackageUrl: $repo
License: MIT
LicenseUrl: $repo/blob/main/LICENSE
Copyright: Copyright (c) 2026 Davi Luis
ShortDescription: Orchestrates code jobs - a lead plans, workers run in isolated worktrees, and the result is verified and integrated.
Tags:
  - ai
  - automation
  - developer-tools
  - git
ReleaseNotesUrl: $repo/releases/tag/v$Version
ManifestType: defaultLocale
ManifestVersion: $schema
"@

$utf8 = New-Object System.Text.UTF8Encoding($false)
$files = @{
    "$id.yaml"              = $versionYaml
    "$id.installer.yaml"    = $installerYaml
    "$id.locale.en-US.yaml" = $localeYaml
}
foreach ($name in $files.Keys) {
    $text = ($files[$name] -replace "`r`n", "`n").TrimEnd("`n") + "`n"
    [System.IO.File]::WriteAllText((Join-Path (Resolve-Path -LiteralPath $dir).Path $name), $text, $utf8)
}

Write-Host "Manifesto gerado em $dir"
$dir
