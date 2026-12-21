<#
.SYNOPSIS
    Teste de ponta a ponta de instalar e atualizar o Capataz no Windows (para o CI; nao rode em uma maquina com Capataz em uso).

.DESCRIPTION
    Instala o setup.exe antigo em silencio, sobe o servidor com dados e porta isolados, aponta o servidor para um feed local
    (CAPATAZ_RELEASE_FEED, HttpListener num job) com o pacote novo, atualiza por POST /admin/update, confere registro, PATH e
    banco, roda o setup.exe novo por cima da instalacao em uso e termina com `capataz uninstall --yes --keep-data`.
    Sai com codigo 1 e uma mensagem "FALHOU no passo ..." no primeiro passo que falhar. Altera o PATH e o registro do usuario.

.PARAMETER OldSetup
    setup.exe de uma versao menor que a do pacote novo.

.PARAMETER NewPackageDir
    Pasta com o zip win-x64, release.json e SHA256SUMS da versao nova (saida de Pack-Capataz.ps1 -Stage Package).

.PARAMETER NewSetup
    setup.exe da versao nova.

.PARAMETER TimeoutSeconds
    Prazo de cada espera (health, aviso de versao, atualizacao). Padrao 240 (o servidor so procura versao nova 1 min apos subir).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OldSetup,
    [Parameter(Mandatory)][string]$NewPackageDir,
    [Parameter(Mandatory)][string]$NewSetup,
    [int]$TimeoutSeconds = 240
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$script:Step = 'preparacao'
$UninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Capataz'

function Start-Step([string]$Name) {
    $script:Step = $Name
    Write-Host "==> $Name"
}

function Assert-That([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

# Espera a condicao ate o prazo (poll curto); devolve o valor truthy ou lanca.
function Wait-For([scriptblock]$Condition, [string]$What, [int]$Seconds = $TimeoutSeconds) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ($true) {
        $r = $null
        try { $r = & $Condition } catch { $r = $null }
        if ($r) { return $r }
        if ((Get-Date) -gt $deadline) { throw "Tempo esgotado (${Seconds}s) esperando: $What" }
        Start-Sleep -Milliseconds 500
    }
}

function Get-FreePort {
    $l = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
    $l.Start()
    $p = $l.LocalEndpoint.Port
    $l.Stop()
    $p
}

function Get-Health([string]$Url) {
    Invoke-RestMethod -Uri "$Url/health" -TimeoutSec 5
}

function Get-UserPath { [Environment]::GetEnvironmentVariable('Path', 'User') }

function Test-OnUserPath([string]$Dir) {
    $norm = { param($p) $p.TrimEnd('\').ToLowerInvariant() }
    $want = & $norm $Dir
    foreach ($e in ((Get-UserPath) -split ';')) {
        if ($e -and (& $norm $e) -eq $want) { return $true }
    }
    $false
}

function Install-Silent([string]$Setup, [string]$Dir) {
    $p = Start-Process -FilePath $Setup -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/DIR=$Dir") -Wait -PassThru
    Assert-That ($p.ExitCode -eq 0) "O setup.exe '$Setup' terminou com codigo $($p.ExitCode)."
}

function Test-Installation([string]$ExpectedVersion, [string]$Dir, [string]$DataDir) {
    Assert-That (Test-Path -LiteralPath $UninstallKey) "A chave $UninstallKey nao existe."
    $shown = (Get-ItemProperty -LiteralPath $UninstallKey).DisplayVersion
    Assert-That ($shown -eq $ExpectedVersion) "DisplayVersion e '$shown', esperado '$ExpectedVersion'."
    Assert-That (Test-OnUserPath $Dir) "A pasta '$Dir' nao esta no PATH do usuario."
    Assert-That (Test-Path -LiteralPath (Join-Path $Dir 'capataz.exe')) "capataz.exe ausente em '$Dir'."
    $db = @(Get-ChildItem -LiteralPath $DataDir -Filter '*.db' -Recurse -File -ErrorAction SilentlyContinue)
    Assert-That ($db.Count -gt 0) "O banco de dados sumiu de '$DataDir'."
}

$feedJob = $null
$server = $null
$originalUserPath = Get-UserPath
$originalEnv = @{}
$envNames = 'Capataz__DataDirectory', 'Capataz__Port', 'CAPATAZ_URL', 'CAPATAZ_RELEASE_FEED'
foreach ($n in $envNames) { $originalEnv[$n] = [Environment]::GetEnvironmentVariable($n) }
$work = Join-Path ([System.IO.Path]::GetTempPath()) ("capataz-e2e-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
$installDir = Join-Path $work 'install'
$dataDir = Join-Path $work 'data'

try {
    Start-Step 'conferir entradas'
    foreach ($f in $OldSetup, $NewSetup) { Assert-That (Test-Path -LiteralPath $f -PathType Leaf) "Arquivo nao encontrado: $f" }
    Assert-That (Test-Path -LiteralPath $NewPackageDir -PathType Container) "Pasta nao encontrada: $NewPackageDir"
    $OldSetup = (Resolve-Path -LiteralPath $OldSetup).Path
    $NewSetup = (Resolve-Path -LiteralPath $NewSetup).Path
    $NewPackageDir = (Resolve-Path -LiteralPath $NewPackageDir).Path
    foreach ($f in 'release.json', 'SHA256SUMS') {
        Assert-That (Test-Path -LiteralPath (Join-Path $NewPackageDir $f)) "$f ausente em $NewPackageDir."
    }
    $manifest = Get-Content -LiteralPath (Join-Path $NewPackageDir 'release.json') -Raw | ConvertFrom-Json
    $newVersion = [string]$manifest.version
    Assert-That ([bool]$newVersion) 'release.json sem version.'
    $zipName = @($manifest.assets | Where-Object { $_.rid -eq 'win-x64' })[0].name
    Assert-That ([bool]$zipName) 'release.json sem asset win-x64.'
    New-Item -ItemType Directory -Force $installDir, $dataDir | Out-Null

    $port = Get-FreePort
    $feedPort = Get-FreePort
    $serverUrl = "http://127.0.0.1:$port"
    $feedUrl = "http://127.0.0.1:$feedPort"
    # Dados e porta isolados; o servidor e os filhos (updater) herdam o ambiente deste processo.
    $env:Capataz__DataDirectory = $dataDir
    $env:Capataz__Port = "$port"
    $env:CAPATAZ_URL = $serverUrl
    $env:CAPATAZ_RELEASE_FEED = $feedUrl

    Start-Step 'instalar o setup.exe antigo em silencio'
    Install-Silent $OldSetup $installDir
    $exe = Join-Path $installDir 'capataz.exe'
    Assert-That (Test-Path -LiteralPath $exe) "capataz.exe nao foi instalado em '$installDir'."
    $oldVersion = [string](Get-ItemProperty -LiteralPath $UninstallKey).DisplayVersion
    Assert-That ($oldVersion -and $oldVersion -ne $newVersion) "A versao antiga ('$oldVersion') precisa ser diferente da nova ('$newVersion')."
    Assert-That (Test-OnUserPath $installDir) "A pasta '$installDir' nao entrou no PATH do usuario."

    Start-Step 'subir o servidor antigo e esperar /health'
    $server = Start-Process -FilePath $exe -ArgumentList 'serve' -WorkingDirectory $installDir -PassThru -WindowStyle Hidden
    $health = Wait-For { Get-Health $serverUrl } "/health em $serverUrl"
    Assert-That ($health.version -eq $oldVersion) "O servidor antigo reporta '$($health.version)', esperado '$oldVersion'."

    Start-Step 'subir o feed local com o pacote novo'
    $feedJob = Start-Job -ArgumentList $feedPort, $NewPackageDir, $newVersion -ScriptBlock {
        param($Port, $Dir, $Version)
        $listener = [System.Net.HttpListener]::new()
        $listener.Prefixes.Add("http://127.0.0.1:$Port/")
        $listener.Start()
        $base = "http://127.0.0.1:$Port"
        $manifest = Get-Content -LiteralPath (Join-Path $Dir 'release.json') -Raw | ConvertFrom-Json
        $assets = @(Get-ChildItem -LiteralPath $Dir -File | ForEach-Object {
            @{ name = $_.Name; browser_download_url = "$base/assets/$($_.Name)" } })
        $releases = ConvertTo-Json -Depth 5 -InputObject @(@{
            tag_name = "v$Version"; prerelease = $Version.Contains('-'); draft = $false; assets = $assets })
        while ($listener.IsListening) {
            $ctx = $listener.GetContext()
            try {
                $path = $ctx.Request.Url.AbsolutePath
                if ($path -eq '/releases') {
                    $bytes = [System.Text.Encoding]::UTF8.GetBytes($releases)
                    $ctx.Response.ContentType = 'application/json'
                } elseif ($path.StartsWith('/assets/')) {
                    $file = Join-Path $Dir ([System.IO.Path]::GetFileName($path))
                    if (Test-Path -LiteralPath $file -PathType Leaf) { $bytes = [System.IO.File]::ReadAllBytes($file) }
                    else { $ctx.Response.StatusCode = 404; $bytes = [byte[]]@() }
                } else { $ctx.Response.StatusCode = 404; $bytes = [byte[]]@() }
                $ctx.Response.ContentLength64 = $bytes.Length
                $ctx.Response.OutputStream.Write($bytes, 0, $bytes.Length)
            } finally { $ctx.Response.Close() }
        }
    }
    $list = Wait-For { Invoke-RestMethod -Uri "$feedUrl/releases" -TimeoutSec 5 } "feed local em $feedUrl" 60
    Assert-That (@($list).Count -eq 1) 'O feed local nao devolveu a release esperada.'

    Start-Step 'conferir GET /admin/update/available com available=true'
    $avail = Wait-For {
        $a = Invoke-RestMethod -Uri "$serverUrl/admin/update/available" -TimeoutSec 5
        if ($a.available) { $a }
    } 'GET /admin/update/available com available=true (o servidor procura 1 min apos subir)'
    Assert-That ($avail.latest -eq $newVersion) "A versao nova anunciada e '$($avail.latest)', esperado '$newVersion'."

    Start-Step 'atualizar por POST /admin/update'
    Invoke-RestMethod -Method Post -Uri "$serverUrl/admin/update" -TimeoutSec 30 | Out-Null
    Wait-For { (Get-Health $serverUrl).version -eq $newVersion } "/health com a versao nova '$newVersion'" | Out-Null

    Start-Step 'conferir a instalacao atualizada (registro, PATH, banco)'
    Wait-For { (Get-ItemProperty -LiteralPath $UninstallKey -ErrorAction SilentlyContinue).DisplayVersion -eq $newVersion } `
        "DisplayVersion '$newVersion' em $UninstallKey" 60 | Out-Null
    Test-Installation $newVersion $installDir $dataDir

    Start-Step 'rodar o setup.exe novo por cima, com o servidor no ar'
    Install-Silent $NewSetup $installDir
    Test-Installation $newVersion $installDir $dataDir

    Start-Step 'capataz uninstall --yes --keep-data'
    $p = Start-Process -FilePath $exe -ArgumentList 'uninstall', '--yes', '--keep-data' -Wait -PassThru -WindowStyle Hidden
    Assert-That ($p.ExitCode -eq 0) "capataz uninstall terminou com codigo $($p.ExitCode)."
    Wait-For { -not (Test-Path -LiteralPath $UninstallKey) } "remocao de $UninstallKey" 60 | Out-Null
    $db = @(Get-ChildItem -LiteralPath $dataDir -Filter '*.db' -Recurse -File -ErrorAction SilentlyContinue)
    Assert-That ($db.Count -gt 0) "Os dados em '$dataDir' nao ficaram apos o uninstall --keep-data."

    Write-Host "OK: instalar, atualizar ($oldVersion -> $newVersion), reinstalar por cima e desinstalar com --keep-data."
    $exitCode = 0
} catch {
    [Console]::Error.WriteLine("FALHOU no passo '$($script:Step)': $($_.Exception.Message)")
    $exitCode = 1
} finally {
    if ($feedJob) { Stop-Job $feedJob -ErrorAction SilentlyContinue; Remove-Job $feedJob -Force -ErrorAction SilentlyContinue }
    # O servidor atualizado e outro processo; encerra qualquer capataz da pasta de teste antes de limpar.
    Get-Process -ErrorAction SilentlyContinue | Where-Object {
        try { $_.Path -and $_.Path.StartsWith($installDir, [StringComparison]::OrdinalIgnoreCase) } catch { $false }
    } | Stop-Process -Force -ErrorAction SilentlyContinue
    foreach ($n in $envNames) { [Environment]::SetEnvironmentVariable($n, $originalEnv[$n]) }
    [Environment]::SetEnvironmentVariable('Path', $originalUserPath, 'User')
    if (Test-Path -LiteralPath $UninstallKey) { Remove-Item -LiteralPath $UninstallKey -Recurse -Force -ErrorAction SilentlyContinue }
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
exit $exitCode
