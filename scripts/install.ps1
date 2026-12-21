# Instala o Capataz no Windows (primeira instalacao). Para atualizar depois: capataz update.
#   irm https://raw.githubusercontent.com/DaviLuisSantos/capataz/main/scripts/install.ps1 | iex
# Sem parametros (irm | iex), use as variaveis CAPATAZ_INSTALL_DIR, CAPATAZ_CHANNEL, CAPATAZ_VERSION,
# CAPATAZ_ZIP_PATH, CAPATAZ_SHA256, CAPATAZ_NO_DESKTOP=1, CAPATAZ_REPO.
# -NoIntegration: nao mexe em PATH, "Aplicativos instalados" nem atalho (uso em teste).
param(
    [string]$InstallDir,
    [ValidateSet('stable', 'beta', '')][string]$Channel,
    [string]$Version,
    [string]$ZipPath,
    [string]$Sha256,
    [switch]$NoDesktop,
    [string]$GitHubRepo,
    [switch]$NoIntegration
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2
try { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12 } catch { }
$ProgressPreference = 'SilentlyContinue'

function Get-Setting([string]$Value, [string]$EnvName, [string]$Default) {
    if ($Value) { return $Value }
    $e = [Environment]::GetEnvironmentVariable($EnvName)
    if ($e) { return $e }
    return $Default
}

$InstallDir = Get-Setting $InstallDir 'CAPATAZ_INSTALL_DIR' (Join-Path $env:LOCALAPPDATA 'Programs\Capataz')
$Channel = Get-Setting $Channel 'CAPATAZ_CHANNEL' 'beta'
$Version = Get-Setting $Version 'CAPATAZ_VERSION' ''
$ZipPath = Get-Setting $ZipPath 'CAPATAZ_ZIP_PATH' ''
$Sha256 = Get-Setting $Sha256 'CAPATAZ_SHA256' ''
$GitHubRepo = Get-Setting $GitHubRepo 'CAPATAZ_REPO' 'DaviLuisSantos/capataz'
if (-not $NoDesktop -and $env:CAPATAZ_NO_DESKTOP -eq '1') { $NoDesktop = [switch]$true }
if ($Channel -notin 'stable', 'beta') { throw "Canal invalido: $Channel (use stable ou beta)." }

# ---- SemVer ----------------------------------------------------------------------------------------------------

function ConvertTo-SemVer([string]$Text) {
    $t = $Text.Trim().TrimStart('v', 'V')
    $plus = $t.IndexOf('+'); if ($plus -ge 0) { $t = $t.Substring(0, $plus) }
    if ($t -notmatch '^(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?$') { return $null }
    $pre = @(); if ($Matches[4]) { $pre = $Matches[4].Split('.') }
    [pscustomobject]@{ Major = [bigint]$Matches[1]; Minor = [bigint]$Matches[2]; Patch = [bigint]$Matches[3]; Pre = $pre }
}

function Compare-SemVer($A, $B) {
    foreach ($f in 'Major', 'Minor', 'Patch') { if ($A.$f -ne $B.$f) { return $(if ($A.$f -gt $B.$f) { 1 } else { -1 }) } }
    if ($A.Pre.Count -eq 0 -and $B.Pre.Count -eq 0) { return 0 }
    if ($A.Pre.Count -eq 0) { return 1 }
    if ($B.Pre.Count -eq 0) { return -1 }
    for ($i = 0; $i -lt [Math]::Min($A.Pre.Count, $B.Pre.Count); $i++) {
        $x = $A.Pre[$i]; $y = $B.Pre[$i]
        $xn = $x -match '^\d+$'; $yn = $y -match '^\d+$'
        if ($xn -and $yn) { if ([bigint]$x -ne [bigint]$y) { return $(if ([bigint]$x -gt [bigint]$y) { 1 } else { -1 }) } }
        elseif ($xn) { return -1 }
        elseif ($yn) { return 1 }
        else { $c = [string]::CompareOrdinal($x, $y); if ($c -ne 0) { return $(if ($c -gt 0) { 1 } else { -1 }) } }
    }
    if ($A.Pre.Count -eq $B.Pre.Count) { return 0 }
    return $(if ($A.Pre.Count -gt $B.Pre.Count) { 1 } else { -1 })
}

# ---- Release ---------------------------------------------------------------------------------------------------

function Test-GitHubUrl([string]$Url) {
    $u = $null
    if (-not [Uri]::TryCreate($Url, [UriKind]::Absolute, [ref]$u)) { return $false }
    $u.Scheme -eq 'https' -and ($u.Host -eq 'github.com' -or $u.Host.EndsWith('.github.com') -or $u.Host.EndsWith('.githubusercontent.com'))
}

function Invoke-Download([string]$Url, [string]$File) {
    if (-not (Test-GitHubUrl $Url)) { throw "Endereco de download recusado (so HTTPS do GitHub): $Url" }
    Invoke-WebRequest -Uri $Url -OutFile $File -UseBasicParsing -Headers @{ 'User-Agent' = 'Capataz-Install' }
}

function Get-Release([string]$Repo, [string]$Chan, [string]$Pin) {
    $api = "https://api.github.com/repos/$Repo/releases?per_page=30"
    # PS 5.1 entrega o array JSON como um objeto so: o ForEach-Object desenrola.
    $list = @(Invoke-RestMethod -Uri $api -UseBasicParsing -Headers @{ 'User-Agent' = 'Capataz-Install'; Accept = 'application/vnd.github+json' } | ForEach-Object { $_ })
    $list = @($list | Where-Object { -not $_.draft })
    if ($Pin) {
        $want = $Pin.TrimStart('v', 'V')
        $hit = @($list | Where-Object { ([string]$_.tag_name).TrimStart('v', 'V') -eq $want }) | Select-Object -First 1
        if (-not $hit) { throw "Release $Pin nao encontrada em $Repo." }
        return $hit
    }
    if ($Chan -eq 'stable') { $list = @($list | Where-Object { -not $_.prerelease }) }
    $best = $null; $bestVer = $null
    foreach ($r in $list) {
        $v = ConvertTo-SemVer ([string]$r.tag_name)
        if (-not $v) { continue }
        if (-not $best -or (Compare-SemVer $v $bestVer) -gt 0) { $best = $r; $bestVer = $v }
    }
    if (-not $best) { throw "Nenhuma release do canal '$Chan' publicada em $Repo." }
    return $best
}

function Get-AssetUrl($Release, [string]$Name) {
    $a = @($Release.assets | Where-Object { $_.name -eq $Name }) | Select-Object -First 1
    if (-not $a) { return $null }
    [string]$a.browser_download_url
}

# O zip precisa trazer capataz.exe na raiz e nenhum caminho que escape da pasta de destino.
function Test-ReleaseZip([string]$Path) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    try { $zip = [IO.Compression.ZipFile]::OpenRead($Path) } catch { throw "O arquivo nao e um zip valido: $Path" }
    try {
        $names = @($zip.Entries | ForEach-Object { $_.FullName })
        foreach ($n in $names) {
            if ($n.StartsWith('/') -or $n.StartsWith('\') -or $n -match '(^|[\\/])\.\.([\\/]|$)' -or $n -match '^[A-Za-z]:') {
                throw "O pacote tem um caminho invalido: $n"
            }
        }
        if ($names -cnotcontains 'capataz.exe') { throw 'O pacote nao contem capataz.exe; nada foi alterado.' }
    } finally { $zip.Dispose() }
}

function Expand-Package([string]$Zip, [string]$Target, [bool]$SkipDesktop) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    New-Item -ItemType Directory -Force $Target | Out-Null
    $root = [IO.Path]::GetFullPath($Target).TrimEnd('\') + '\'
    $z = [IO.Compression.ZipFile]::OpenRead($Zip)
    try {
        foreach ($e in $z.Entries) {
            if ($SkipDesktop -and $e.FullName -like 'capataz-desktop*') { continue }
            $dest = [IO.Path]::GetFullPath((Join-Path $Target $e.FullName))
            if (-not $dest.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { throw "O pacote tem um caminho invalido: $($e.FullName)" }
            if ($e.FullName.EndsWith('/') -or $e.FullName.EndsWith('\')) { New-Item -ItemType Directory -Force $dest | Out-Null; continue }
            New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($e, $dest, $true)
        }
    } finally { $z.Dispose() }
}

# ---- Integracao com o Windows (contrato: PATH, Uninstall, atalho) ------------------------------------------------

function Add-UserPath([string]$Dir) {
    $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Environment')
    try {
        $cur = [string]$key.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        $parts = @($cur -split ';' | Where-Object { $_ })
        if ($parts -contains $Dir) { return }
        $new = (@($parts) + $Dir) -join ';'
        $key.SetValue('Path', $new, [Microsoft.Win32.RegistryValueKind]::ExpandString)
    } finally { $key.Dispose() }
    if (($env:Path -split ';') -notcontains $Dir) { $env:Path = "$env:Path;$Dir" }
}

function Set-UninstallEntry([string]$Dir, [string]$Ver) {
    $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Software\Microsoft\Windows\CurrentVersion\Uninstall\Capataz')
    try {
        $key.SetValue('DisplayName', 'Capataz')
        $key.SetValue('DisplayVersion', $Ver)
        $key.SetValue('Publisher', 'Davi Luis')
        $key.SetValue('InstallLocation', $Dir)
        $key.SetValue('UninstallString', "`"$(Join-Path $Dir 'capataz.exe')`" uninstall")
        $key.SetValue('QuietUninstallString', "`"$(Join-Path $Dir 'capataz.exe')`" uninstall --yes --keep-data")
        $key.SetValue('NoModify', 1, [Microsoft.Win32.RegistryValueKind]::DWord)
        $key.SetValue('NoRepair', 1, [Microsoft.Win32.RegistryValueKind]::DWord)
    } finally { $key.Dispose() }
}

function New-StartMenuShortcut([string]$Dir) {
    $desktop = Join-Path $Dir 'capataz-desktop.exe'
    if (-not (Test-Path -LiteralPath $desktop)) { return }
    $folder = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
    New-Item -ItemType Directory -Force $folder | Out-Null
    $shell = New-Object -ComObject WScript.Shell
    $lnk = $shell.CreateShortcut((Join-Path $folder 'Capataz.lnk'))
    $lnk.TargetPath = $desktop
    $lnk.WorkingDirectory = $Dir
    $lnk.Save()
}

# ---- Fluxo -----------------------------------------------------------------------------------------------------

$InstallDir = [IO.Path]::GetFullPath($InstallDir)
if (Test-Path -LiteralPath (Join-Path $InstallDir 'capataz.exe')) {
    Write-Host "O Capataz ja esta instalado em $InstallDir. Para atualizar, use: capataz update"
    return
}

$work = Join-Path ([IO.Path]::GetTempPath()) ("capataz-install-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $work | Out-Null
try {
    $installed = $Version
    if ($ZipPath) {
        if (-not (Test-Path -LiteralPath $ZipPath)) { throw "Pacote nao encontrado: $ZipPath" }
        $zipFile = (Resolve-Path -LiteralPath $ZipPath).Path
        $expected = $Sha256
        if (-not $installed -and [IO.Path]::GetFileName($zipFile) -match '^capataz-(.+)-win-x64\.zip$') { $installed = $Matches[1] }
    } else {
        Write-Host "Procurando release ($Channel) em $GitHubRepo..."
        $release = Get-Release $GitHubRepo $Channel $Version
        $installed = ([string]$release.tag_name).TrimStart('v', 'V')
        $manifestUrl = Get-AssetUrl $release 'release.json'
        if (-not $manifestUrl) { throw "A release $($release.tag_name) nao tem release.json; sem ele nao ha como conferir o pacote." }
        $manifestFile = Join-Path $work 'release.json'
        Invoke-Download $manifestUrl $manifestFile
        $manifest = Get-Content -LiteralPath $manifestFile -Raw | ConvertFrom-Json
        $entry = @($manifest.assets | Where-Object { $_.rid -eq 'win-x64' }) | Select-Object -First 1
        if (-not $entry) { throw "O release.json da $($release.tag_name) nao lista um pacote win-x64." }
        $url = Get-AssetUrl $release ([string]$entry.name)
        if (-not $url) { throw "A release $($release.tag_name) nao tem o arquivo $($entry.name)." }
        $expected = [string]$entry.sha256
        $zipFile = Join-Path $work ([string]$entry.name)
        Write-Host "Baixando $($entry.name)..."
        Invoke-Download $url $zipFile
    }

    if ($expected) {
        $actual = (Get-FileHash -LiteralPath $zipFile -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $expected.Trim().ToLowerInvariant()) { throw "SHA256 do pacote nao confere (esperado $expected, obtido $actual)." }
    } elseif (-not $ZipPath) {
        throw 'O release.json nao traz o sha256 do pacote.'
    }

    Test-ReleaseZip $zipFile

    Write-Host "Instalando em $InstallDir..."
    Expand-Package $zipFile $InstallDir ([bool]$NoDesktop)

    $exe = Join-Path $InstallDir 'capataz.exe'
    if (-not $installed) { $installed = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion -replace '\+.*$', '' }

    if (-not $NoIntegration) {
        Add-UserPath $InstallDir
        Set-UninstallEntry $InstallDir $installed
        if (-not $NoDesktop) { New-StartMenuShortcut $InstallDir }
    }

    Write-Host 'Privacidade: o Capataz consulta o GitHub a cada 12 h para saber de versoes novas (desligue com Update:Check=false); prompts e codigo so vao aos providers que voce configurar.'
    Write-Host "Capataz $installed instalado. Verificando o ambiente..."
    try { & $exe doctor } catch { Write-Warning "capataz doctor falhou: $($_.Exception.Message)" }
    if (-not $NoIntegration) { Write-Host 'Abra um novo terminal para usar o comando capataz (o PATH foi atualizado).' }
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
