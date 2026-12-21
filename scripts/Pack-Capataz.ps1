<#
.SYNOPSIS
    Gera os pacotes de release do Capataz (win-x64 .zip e linux-x64 .tar.gz).

.DESCRIPTION
    A versao vem de Directory.Build.props. Os pacotes saem em <ArtifactsDir>\package:
      capataz-<versao>-win-x64.zip      capataz.exe, capataz-desktop.exe (self-contained), Update-Capataz.ps1, LICENSE
      capataz-<versao>-win-x64-setup.exe instalador (Inno Setup, scripts\Capataz.iss) com os mesmos arquivos do zip
      capataz-<versao>-linux-x64.tar.gz capataz, install.sh, LICENSE (capataz e install.sh com modo 0755; install.sh com LF)
      capataz-<versao>.mcpb             extensao do Claude Desktop (plugins/mcpb; precisa de npx)
    Publica com -p:CapatazPackage=true: o binario nao grava o caminho do repo e usa o base.json embutido.
    O setup.exe precisa do Inno Setup 6 (ISCC.exe): sem ele o script avisa e segue, exceto com -Tag (release), que falha.
    Em etapas (-Stage), para assinar os binarios entre elas: Publish (stage), Setup (setup.exe), Package (zip, tar.gz, hashes).
    Roda no Windows PowerShell 5.1 e no pwsh 7. Nao publica release, nao cria tag.

.PARAMETER Tag
    Tag do release (ex.: v0.1.0-beta.1). Se informada, precisa ser igual a "v" + versao do Directory.Build.props.

.PARAMETER Stage
    All (padrao) = Publish, Setup e Package em ordem.
    Publish: limpa package e stage; publica win-x64 e linux-x64 em stage\<rid>.
    Setup: ISCC sobre stage\win-x64 -> package\capataz-<v>-win-x64-setup.exe.
    Package: zip, tar.gz, install.ps1/install.sh, SHA256SUMS e release.json, sem limpar package (hashes por ultimo, sobre arquivos ja assinados).

.PARAMETER VersionOverride
    Versao no lugar da do Directory.Build.props (so para o teste de instalacao: gera um setup.exe "antigo" com versao menor,
    publicando com -p:Version para o binario reportar essa versao). Nao combina com -Tag. Sem ela, nada muda.

.PARAMETER ArtifactsDir
    Pasta de trabalho e de saida (bin/obj tambem ficam nela). Padrao: <repo>\artifacts (ignorada pelo git).
#>
[CmdletBinding()]
param(
    [string]$Tag,
    [string]$ArtifactsDir,
    [string]$VersionOverride,
    [ValidateSet('All', 'Publish', 'Setup', 'Package')]
    [string]$Stage = 'All'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$Repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not $ArtifactsDir) { $ArtifactsDir = Join-Path $Repo 'artifacts' }
New-Item -ItemType Directory -Force $ArtifactsDir | Out-Null
$ArtifactsDir = (Resolve-Path $ArtifactsDir).Path

# --- versao -----------------------------------------------------------------
[xml]$props = Get-Content -LiteralPath (Join-Path $Repo 'Directory.Build.props') -Raw
$Version = ($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if (-not $Version) { throw 'Version nao encontrada em Directory.Build.props.' }
$Version = $Version.Trim()
if ($VersionOverride) {
    if ($Tag) { throw 'VersionOverride nao combina com Tag.' }
    $Version = $VersionOverride.Trim()
}
if ($Tag -and $Tag -ne "v$Version") {
    throw "A tag '$Tag' nao bate com a versao do Directory.Build.props (esperado 'v$Version')."
}

$Out = Join-Path $ArtifactsDir 'package'
$StageDir = Join-Path $ArtifactsDir 'stage'
$Build = Join-Path $ArtifactsDir 'build'
$doPublish = $Stage -in 'All', 'Publish'
$doSetup = $Stage -in 'All', 'Setup'
$doPackage = $Stage -in 'All', 'Package'
$winDir = Join-Path $StageDir 'win-x64'
$linDir = Join-Path $StageDir 'linux-x64'
if ($doPublish) {
    foreach ($d in $Out, $StageDir) {
        if (Test-Path $d) { Remove-Item -Recurse -Force $d }
        New-Item -ItemType Directory -Force $d | Out-Null
    }
} else {
    New-Item -ItemType Directory -Force $Out | Out-Null
}

# Arquivos obrigatorios, checados antes de gastar tempo no publish.
$license = Join-Path $Repo 'LICENSE'
$updateScript = Join-Path $Repo 'scripts\Update-Capataz.ps1'
$installSh = Join-Path $Repo 'scripts\install.sh'
$installPs1 = Join-Path $Repo 'scripts\install.ps1'
$issScript = Join-Path $Repo 'scripts\Capataz.iss'
$required = @()
if ($doPublish) { $required += $license, $updateScript }
if ($doSetup) { $required += $issScript }
if ($doPackage) { $required += $license, $installSh, $installPs1 }
foreach ($f in $required) {
    if (-not (Test-Path -LiteralPath $f)) { throw "Arquivo obrigatorio ausente: $f" }
}

function Invoke-Publish([string]$Project, [string]$Rid, [string]$Dest, [string[]]$Extra) {
    $args2 = @('publish', (Join-Path $Repo "src\$Project"), '-c', 'Release', '-r', $Rid,
        '-o', $Dest, '--artifacts-path', $Build, '--nologo', '-v', 'quiet',
        '-p:CapatazPackage=true') + $Extra
    if ($VersionOverride) { $args2 += "-p:Version=$Version" }
    & dotnet @args2
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish de $Project ($Rid) falhou." }
}

# --- publish (win-x64 e linux-x64) --------------------------------------------
if ($doPublish) {
    Invoke-Publish 'Capataz.Server' 'win-x64' $winDir @()
    Invoke-Publish 'Capataz.Desktop' 'win-x64' $winDir @('-p:SelfContained=true')
    Copy-Item -LiteralPath $updateScript -Destination $winDir
    Copy-Item -LiteralPath $license -Destination $winDir

    Invoke-Publish 'Capataz.Server' 'linux-x64' $linDir @()
    if (-not (Test-Path -LiteralPath (Join-Path $linDir 'capataz'))) { throw 'Faltou capataz no publish linux-x64.' }
}

$winFiles = 'capataz.exe', 'capataz-desktop.exe', 'Update-Capataz.ps1', 'LICENSE'
if ($doSetup -or $doPackage) {
    $missing = @($winFiles | Where-Object { -not (Test-Path -LiteralPath (Join-Path $winDir $_)) })
    if ($missing) { throw "Falta a etapa Publish: $($missing -join ', ') ausente em $winDir. Rode -Stage Publish antes." }
}
if ($doPackage -and -not (Test-Path -LiteralPath (Join-Path $linDir 'capataz'))) {
    throw "Falta a etapa Publish: capataz ausente em $linDir. Rode -Stage Publish antes."
}

# --- setup.exe (Inno Setup) -------------------------------------------------
$setupPath = Join-Path $Out "capataz-$Version-win-x64-setup.exe"
if ($doSetup) {
    $iscc = @((Get-Command ISCC.exe -ErrorAction SilentlyContinue | ForEach-Object { $_.Source }),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')) |
        Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
    if ($iscc) {
        & $iscc '/Q' "/DAppVersion=$Version" "/DSourceDir=$winDir" "/DOutputDir=$Out" $issScript
        if ($LASTEXITCODE -ne 0) { throw 'ISCC falhou ao gerar o setup.exe.' }
        if (-not (Test-Path -LiteralPath $setupPath)) { throw "O ISCC nao gerou $setupPath." }
    } elseif ($Tag -or $Stage -eq 'Setup') {
        throw 'Inno Setup 6 (ISCC.exe) nao encontrado; o setup.exe e necessario.'
    } else {
        Write-Warning 'Inno Setup 6 (ISCC.exe) nao encontrado: o setup.exe nao foi gerado.'
    }
}

if (-not $doPackage) {
    Write-Host "Etapa $Stage concluida. Versao: $Version"
    return
}

if (-not (Test-Path -LiteralPath $setupPath)) {
    if ($Tag) { throw "Falta o setup.exe ($setupPath): rode a etapa Setup antes de Package." }
    Write-Warning 'setup.exe ausente: nao entra no SHA256SUMS.'
    $setupPath = $null
}

# --- zip win-x64 ------------------------------------------------------------
$zipPath = Join-Path $Out "capataz-$Version-win-x64.zip"
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
$zip = [System.IO.Compression.ZipFile]::Open($zipPath, 'Create')
try {
    foreach ($n in $winFiles) {
        $p = Join-Path $winDir $n
        if (-not (Test-Path -LiteralPath $p)) { throw "Faltou $n no publish win-x64." }
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $p, $n, 'Optimal')
    }
} finally { $zip.Dispose() }

# --- tar.gz linux-x64 -----------------------------------------------------------

# install.sh sempre com LF (um checkout com CRLF quebraria o shebang).
$shText = [System.IO.File]::ReadAllText($installSh) -replace "`r`n", "`n" -replace "`r", "`n"
$shBytes = (New-Object System.Text.UTF8Encoding($false)).GetBytes($shText)
if ($shBytes.Length -ge 3 -and $shBytes[0] -eq 0xEF -and $shBytes[1] -eq 0xBB -and $shBytes[2] -eq 0xBF) {
    $shBytes = $shBytes[3..($shBytes.Length - 1)]
}

function Write-TarEntry([System.IO.Stream]$Tar, [string]$Name, [int]$Mode, [long]$Size, [scriptblock]$WriteBody) {
    $h = New-Object byte[] 512
    $put = {
        param([string]$s, [int]$off, [int]$len)
        $b = [System.Text.Encoding]::ASCII.GetBytes($s)
        [Array]::Copy($b, 0, $h, $off, [Math]::Min($b.Length, $len))
    }
    & $put $Name 0 100
    & $put ([Convert]::ToString($Mode, 8).PadLeft(7, '0')) 100 7          # modo (octal)
    & $put '0000000' 108 7                          # uid
    & $put '0000000' 116 7                          # gid
    & $put ([Convert]::ToString($Size, 8).PadLeft(11, '0')) 124 11
    & $put '00000000000' 136 11                     # mtime fixa: pacote reprodutivel
    for ($i = 148; $i -lt 156; $i++) { $h[$i] = 0x20 }
    $h[156] = [byte][char]'0'
    & $put 'ustar' 257 5
    & $put '00' 263 2
    $sum = 0; foreach ($x in $h) { $sum += $x }
    & $put ([Convert]::ToString($sum, 8).PadLeft(6, '0')) 148 6
    $h[154] = 0; $h[155] = 0x20
    $Tar.Write($h, 0, 512)
    & $WriteBody $Tar
    $pad = (512 - ($Size % 512)) % 512
    if ($pad -gt 0) { $Tar.Write((New-Object byte[] $pad), 0, $pad) }
}

$tgzPath = Join-Path $Out "capataz-$Version-linux-x64.tar.gz"
$fs = [System.IO.File]::Create($tgzPath)
try {
    $gz = New-Object System.IO.Compression.GZipStream($fs, [System.IO.Compression.CompressionLevel]::Optimal)
    try {
        $entries = @(
            @{ Name = 'capataz';    Mode = 493; Path = (Join-Path $linDir 'capataz') },   # 0755
            @{ Name = 'install.sh'; Mode = 493; Bytes = $shBytes },
            @{ Name = 'LICENSE';    Mode = 420; Path = $license }                         # 0644
        )
        foreach ($e in $entries) {
            if ($e.Path) {
                $size = (Get-Item -LiteralPath $e.Path).Length
                $src = $e.Path
                Write-TarEntry $gz $e.Name $e.Mode $size {
                    param($s)
                    $in = [System.IO.File]::OpenRead($src)
                    try { $in.CopyTo($s) } finally { $in.Dispose() }
                }.GetNewClosure()
            } else {
                $bytes = $e.Bytes
                Write-TarEntry $gz $e.Name $e.Mode $bytes.Length {
                    param($s) $s.Write($bytes, 0, $bytes.Length)
                }.GetNewClosure()
            }
        }
        $gz.Write((New-Object byte[] 1024), 0, 1024)   # fim do tar
    } finally { $gz.Dispose() }
} finally { $fs.Dispose() }

# --- extensao do Claude Desktop (.mcpb) -----------------------------------------
# So o launcher: o manifesto vem de plugins/mcpb e o server/index.js e o do plugin do Claude Code (uma copia so).
# Ele acha o capataz instalado. A versao do manifesto vira a do produto.
$mcpbPath = Join-Path $Out "capataz-$Version.mcpb"
$npx = Get-Command npx -ErrorAction SilentlyContinue
if ($npx) {
    $mcpbSrc = Join-Path $Build 'mcpb'
    if (Test-Path $mcpbSrc) { Remove-Item -Recurse -Force $mcpbSrc }
    Copy-Item -Recurse -LiteralPath (Join-Path $Repo 'plugins\mcpb') -Destination $mcpbSrc
    New-Item -ItemType Directory -Force -Path (Join-Path $mcpbSrc 'server') | Out-Null
    Copy-Item -LiteralPath (Join-Path $Repo 'plugins\capataz\server\index.js') -Destination (Join-Path $mcpbSrc 'server\index.js')
    $mf = Join-Path $mcpbSrc 'manifest.json'
    $mfText = [System.IO.File]::ReadAllText($mf) -replace '"version":\s*"[^"]*"', "`"version`": `"$Version`""
    [System.IO.File]::WriteAllText($mf, $mfText, (New-Object System.Text.UTF8Encoding($false)))
    if (Test-Path -LiteralPath $mcpbPath) { Remove-Item -LiteralPath $mcpbPath -Force }
    & $npx.Source -y '@anthropic-ai/mcpb@2.1.2' pack $mcpbSrc $mcpbPath | Out-Null
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $mcpbPath)) { throw 'mcpb pack falhou ao gerar o .mcpb.' }
} elseif ($Tag) {
    throw 'npx (Node.js) nao encontrado; o .mcpb e necessario no release.'
} else {
    Write-Warning 'npx (Node.js) nao encontrado: o .mcpb nao foi gerado.'
    $mcpbPath = $null
}

# --- install.ps1, install.sh, SHA256SUMS, release.json ------------------------
$utf8 = New-Object System.Text.UTF8Encoding($false)
function ConvertTo-LfBytes([string]$Path) {
    $t = [System.IO.File]::ReadAllText($Path) -replace "`r`n", "`n" -replace "`r", "`n"
    $t = $t.TrimStart([char]0xFEFF)
    return $utf8.GetBytes($t)
}
[System.IO.File]::WriteAllBytes((Join-Path $Out 'install.ps1'), (ConvertTo-LfBytes $installPs1))
[System.IO.File]::WriteAllBytes((Join-Path $Out 'install.sh'), $shBytes)

$assetDefs = @(
    @{ Path = $zipPath; Rid = 'win-x64' },
    @{ Path = $tgzPath; Rid = 'linux-x64' }
)
$sums = New-Object System.Text.StringBuilder
$assets = @()
foreach ($a in $assetDefs) {
    $name = [System.IO.Path]::GetFileName($a.Path)
    $hash = (Get-FileHash -LiteralPath $a.Path -Algorithm SHA256).Hash.ToLowerInvariant()
    [void]$sums.Append("$hash  $name`n")
    $assets += [ordered]@{ name = $name; rid = $a.Rid; sha256 = $hash }
}
# O setup.exe entra no SHA256SUMS, mas nao no release.json: o updater so le o pacote .zip (rid win-x64).
if ($setupPath) {
    $setupHash = (Get-FileHash -LiteralPath $setupPath -Algorithm SHA256).Hash.ToLowerInvariant()
    [void]$sums.Append("$setupHash  $([System.IO.Path]::GetFileName($setupPath))`n")
}
if ($mcpbPath) {
    $mcpbHash = (Get-FileHash -LiteralPath $mcpbPath -Algorithm SHA256).Hash.ToLowerInvariant()
    [void]$sums.Append("$mcpbHash  $([System.IO.Path]::GetFileName($mcpbPath))`n")
}
[System.IO.File]::WriteAllText((Join-Path $Out 'SHA256SUMS'), $sums.ToString(), $utf8)

$channel = if ($Version.Contains('-')) { 'beta' } else { 'stable' }
$manifest = [ordered]@{ version = $Version; channel = $channel; assets = $assets }
$json = ($manifest | ConvertTo-Json -Depth 5) -replace "`r`n", "`n"
[System.IO.File]::WriteAllText((Join-Path $Out 'release.json'), $json + "`n", $utf8)

Write-Host "Versao: $Version"
Get-ChildItem -LiteralPath $Out | ForEach-Object { Write-Host ("{0}  {1:N1} MB" -f $_.FullName, ($_.Length / 1MB)) }
