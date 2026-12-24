<#
.SYNOPSIS
    Publica o Capataz na pasta instalada e reinicia o que estava rodando, em um comando.

.DESCRIPTION
    1. Publica capataz.exe e capataz-desktop.exe (Release, win-x64) na pasta instalada. Isso funciona com o
       servidor rodando (o exe antigo é renomeado para .old-*, ver Directory.Build.targets); se o publish
       falhar, nada é parado.
       Com -FromRelease, em vez de publicar, baixa o pacote capataz-<versao>-win-x64.zip do GitHub (a release mais
       recente da lista /releases, pre-release inclusive), confere que ele traz capataz.exe e so entao troca os
       arquivos; nao precisa de checkout nem de Capataz.sln.
    2. Se houver job em andamento, para e pergunta antes de reiniciar (-Force pula). Um job interrompido fica
       "interrupted" e pode ser retomado com `capataz resume <id>`.
    3. Para o servidor (POST /admin/stop) e o desktop (--quit), espera saírem e sobe de novo: o desktop, se
       estava aberto (ele mesmo sobe o servidor), senão `capataz.exe serve` em segundo plano.
    4. Espera o /health responder e apaga as sobras .old-*.

    Com -Detach o script se desprende: sobe uma cópia escondida com -Detached, grava o progresso em
    <DataDir>\update-status.json e o log em <DataDir>\logs\update.log, e volta na hora. É assim que o servidor
    (POST /admin/update) e `capataz update` o usam: o updater não é filho do job, então sobrevive quando o
    servidor para para trocar os binários.

    No pacote, este script fica na mesma pasta do capataz.exe. No modo -FromRelease a pasta de instalacao e essa
    (ou a passada em -InstallDir) e, como o script precisa trocar o proprio arquivo, ele roda de uma copia em %TEMP%.

.PARAMETER Repo
    Checkout do Capataz a publicar. Padrão: o repositório deste script. Ignorado com -FromRelease.

.PARAMETER InstallDir
    Pasta instalada. Padrão: %LOCALAPPDATA%\Programs\Capataz (com -FromRelease, a pasta deste script quando
    o capataz.exe esta ao lado dele).

.PARAMETER DataDir
    Diretório de dados (logs e update.json/update-status.json). Padrão: %LOCALAPPDATA%\Capataz.

.PARAMETER FromRelease
    Baixa o pacote win-x64 da release do GitHub em vez de rodar dotnet publish.

.PARAMETER Version
    Tag da release a instalar (v0.1.0-beta.1 ou 0.1.0-beta.1). Padrão: a primeira de /releases.

.PARAMETER GitHubRepo
    Dono/repositorio no GitHub. Padrão: o do remote origin deste projeto.

.PARAMETER ZipPath
    Com -FromRelease, instala deste zip local em vez de baixar (offline e testes). A mesma checagem vale.

.PARAMETER NoRestart
    Só troca os arquivos; não para nem sobe o servidor e o desktop.

.EXAMPLE
    .\scripts\Update-Capataz.ps1
.EXAMPLE
    .\scripts\Update-Capataz.ps1 -RestartOnly     # só reinicia, sem publicar
.EXAMPLE
    .\scripts\Update-Capataz.ps1 -Detach          # publica e reinicia em segundo plano
.EXAMPLE
    .\Update-Capataz.ps1 -FromRelease             # no pacote instalado: baixa a release mais recente e reinicia
#>
[CmdletBinding()]
param(
    [string]$Repo = '',
    [string]$InstallDir = '',
    [string]$Url = $(if ($env:CAPATAZ_URL) { $env:CAPATAZ_URL } else { 'http://127.0.0.1:5317' }),
    [string]$DataDir = '',
    [switch]$RestartOnly,
    [switch]$Force,
    [switch]$Detach,
    [switch]$Detached,
    [switch]$FromRelease,
    [string]$Version = '',
    [string]$GitHubRepo = 'DaviLuisSantos/capataz',
    [string]$ZipPath = '',
    [switch]$NoRestart,
    [switch]$FromCopy
)

$ErrorActionPreference = 'Stop'
$startedAt = (Get-Date).ToString('o')

function Test-SameFolder([string]$A, [string]$B) {
    try {
        $x = [IO.Path]::GetFullPath($A).TrimEnd('\', '/')
        $y = [IO.Path]::GetFullPath($B).TrimEnd('\', '/')
        return ($x -ieq $y)
    } catch { return $false }
}

if (-not $InstallDir) {
    if ($FromRelease -and (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'capataz.exe'))) {
        $InstallDir = $PSScriptRoot
    } else {
        $InstallDir = Join-Path $env:LOCALAPPDATA 'Programs\Capataz'
    }
}
if (-not $DataDir) {
    $DataDir = if ($env:Capataz__DataDirectory) { $env:Capataz__DataDirectory } else { Join-Path $env:LOCALAPPDATA 'Capataz' }
}

$statusPath = Join-Path $DataDir 'update-status.json'
$statePath = Join-Path $DataDir 'update.json'
$logDir = Join-Path $DataDir 'logs'
$logPath = Join-Path $logDir 'update.log'

# Rodado à mão, publica o checkout deste script; o servidor e a CLI passam -Repo. Pelo pacote não há checkout.
if ($FromRelease) {
    $Repo = ''
} elseif (-not $Repo) {
    $Repo = Split-Path $PSScriptRoot -Parent
}

$ServerExe = Join-Path $InstallDir 'capataz.exe'
$DesktopExe = Join-Path $InstallDir 'capataz-desktop.exe'
$script:transcript = $false

# -FromRelease agora e so um atalho para `capataz.exe update --wait` (o updater em C# faz download, checksum, troca
# e reinicio). -ZipPath (zip local, offline) e -RestartOnly seguem pelo caminho antigo abaixo.
if ($FromRelease -and -not $FromCopy -and -not $RestartOnly -and -not $ZipPath -and (Test-Path -LiteralPath $ServerExe)) {
    $updateArgs = @('update', '--wait', '--install-dir', $InstallDir)
    if ($Version) { $updateArgs += @('--version', $Version) }
    if ($Force) { $updateArgs += '--force' }
    & $ServerExe @updateArgs
    exit $LASTEXITCODE
}

function Write-Step([string]$Text) { Write-Host "==> $Text" -ForegroundColor Cyan }

function Set-Status([string]$Phase, [string]$Message) {
    try {
        New-Item -ItemType Directory -Force $DataDir | Out-Null
        $status = [ordered]@{
            phase = $Phase
            message = $Message
            pid = $PID
            repo = $Repo
            installDir = $InstallDir
            startedAt = $startedAt
            updatedAt = (Get-Date).ToString('o')
            log = $logPath
        }
        $status | ConvertTo-Json | Set-Content -Path $statusPath -Encoding utf8
    } catch { }
    Write-Step $Message
}

function Get-Health {
    try { Invoke-RestMethod "$Url/health" -TimeoutSec 2 } catch { $null }
}

function Get-InstalledProcess([string]$Name) {
    Get-Process $Name -ErrorAction SilentlyContinue |
        Where-Object {
            try { $_.Path -and $_.Path.StartsWith($InstallDir, [StringComparison]::OrdinalIgnoreCase) } catch { $false }
        }
}

function Wait-Exit($Processes, [int]$Seconds) {
    foreach ($p in @($Processes)) {
        if (-not $p.WaitForExit($Seconds * 1000)) {
            Write-Warning "$($p.ProcessName) ($($p.Id)) não saiu em $Seconds s; encerrando à força."
            Stop-Process -Id $p.Id -Force
        }
    }
}

function Quote-Arg([string]$Value) {
    if ($Value -match '[\s"]') { '"' + ($Value -replace '"', '\"') + '"' } else { $Value }
}

# --- pacote de release --------------------------------------------------------------------------------------

# So HTTPS e so hosts do GitHub (a API, a pagina de download e o CDN dos assets).
function Test-GitHubUrl([string]$Address) {
    try { $uri = [Uri]$Address } catch { return $false }
    if (-not $uri.IsAbsoluteUri -or $uri.Scheme -ne 'https') { return $false }
    $h = $uri.Host.ToLowerInvariant()
    return ($h -eq 'github.com' -or $h -eq 'api.github.com' -or $h.EndsWith('.githubusercontent.com'))
}

# GET com redirecionamento manual: cada salto precisa passar em Test-GitHubUrl. Devolve a resposta aberta.
function Open-GitHubResponse([string]$Address) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    for ($hop = 0; $hop -lt 6; $hop++) {
        if (-not (Test-GitHubUrl $Address)) { throw "Endereco recusado (so HTTPS do GitHub): $Address" }
        $req = [Net.HttpWebRequest]::Create($Address)
        $req.AllowAutoRedirect = $false
        $req.UserAgent = 'Update-Capataz'
        $req.Accept = 'application/vnd.github+json, application/octet-stream, */*'
        $req.Timeout = 30000
        $req.ReadWriteTimeout = 60000
        try {
            $resp = $req.GetResponse()
        } catch [Net.WebException] {
            if ($_.Exception.Response) { $resp = $_.Exception.Response } else { throw }
        }
        $code = [int]$resp.StatusCode
        if ($code -ge 300 -and $code -lt 400) {
            $next = $resp.Headers['Location']
            $resp.Close()
            if (-not $next) { throw "Redirecionamento sem Location em $Address" }
            $Address = (New-Object Uri ([Uri]$Address), $next).AbsoluteUri
            continue
        }
        if ($code -lt 200 -or $code -ge 300) {
            $resp.Close()
            throw "GET $Address respondeu HTTP $code."
        }
        return $resp
    }
    throw "Redirecionamentos demais em $Address"
}

function Get-GitHubText([string]$Address) {
    $resp = Open-GitHubResponse $Address
    try {
        $reader = New-Object IO.StreamReader($resp.GetResponseStream(), [Text.Encoding]::UTF8)
        try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally { $resp.Close() }
}

function Save-GitHubFile([string]$Address, [string]$OutFile) {
    $resp = Open-GitHubResponse $Address
    try {
        $in = $resp.GetResponseStream()
        $out = [IO.File]::Create($OutFile)
        try { $in.CopyTo($out) } finally { $out.Dispose(); $in.Dispose() }
    } finally { $resp.Close() }
}

# Escolhe a release (a primeira da lista /releases, ou a da tag pedida) e o asset win-x64 dela.
# /releases/latest ignora pre-releases, por isso nao e usado.
function Select-ReleaseAsset($Releases, [string]$Tag) {
    $list = @($Releases | Where-Object { $_ -and -not $_.draft })
    if ($Tag) {
        $want = if ($Tag.StartsWith('v')) { $Tag } else { "v$Tag" }
        $list = @($list | Where-Object { $_.tag_name -eq $want -or $_.tag_name -eq $Tag })
        if ($list.Count -eq 0) { throw "Release $Tag nao encontrada em $GitHubRepo." }
    }
    if ($list.Count -eq 0) { throw "Nenhuma release publicada em $GitHubRepo." }
    $release = $list[0]
    $asset = @($release.assets | Where-Object { $_.name -match '^capataz-.+-win-x64\.zip$' }) | Select-Object -First 1
    if (-not $asset) { throw "A release $($release.tag_name) nao tem o pacote capataz-<versao>-win-x64.zip." }
    if (-not (Test-GitHubUrl ([string]$asset.browser_download_url))) {
        throw "Endereco de download recusado (so HTTPS do GitHub): $($asset.browser_download_url)"
    }
    [pscustomobject]@{ Tag = $release.tag_name; Name = $asset.name; Url = [string]$asset.browser_download_url; Digest = [string]$asset.digest }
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

# Troca os arquivos da pasta instalada. Um exe em uso nao pode ser sobrescrito, mas pode ser renomeado (como no
# publish, ver Directory.Build.targets). Se algo falhar no meio, o que ja foi trocado volta.
function Install-Package([string]$PackageDir, [string]$Target) {
    New-Item -ItemType Directory -Force $Target | Out-Null
    $stamp = (Get-Date).Ticks
    $moved = New-Object System.Collections.ArrayList
    $copied = New-Object System.Collections.ArrayList
    try {
        foreach ($file in Get-ChildItem -LiteralPath $PackageDir -File) {
            $dest = Join-Path $Target $file.Name
            if (Test-Path -LiteralPath $dest) {
                $aside = "$dest.old-$stamp"
                Move-Item -LiteralPath $dest -Destination $aside
                [void]$moved.Add(@($aside, $dest))
            }
            Copy-Item -LiteralPath $file.FullName -Destination $dest
            [void]$copied.Add($dest)
        }
    } catch {
        foreach ($c in $copied) { Remove-Item -LiteralPath $c -Force -ErrorAction SilentlyContinue }
        foreach ($m in $moved) { Move-Item -LiteralPath $m[0] -Destination $m[1] -Force -ErrorAction SilentlyContinue }
        throw "Nao foi possivel instalar os arquivos em $Target ($($_.Exception.Message)); a versao anterior foi mantida."
    }
}

# Baixa (ou usa o -ZipPath), confere e instala. Tudo antes de parar qualquer coisa.
function Install-FromRelease {
    $work = Join-Path ([IO.Path]::GetTempPath()) ('capataz-release-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force $work | Out-Null
    try {
        $zipFile = $ZipPath
        $label = $ZipPath
        if ($zipFile) {
            if (-not (Test-Path -LiteralPath $zipFile)) { throw "-ZipPath nao existe: $zipFile" }
        } else {
            Set-Status 'downloading' "Procurando a release em github.com/$GitHubRepo"
            $json = Get-GitHubText "https://api.github.com/repos/$GitHubRepo/releases?per_page=30"
            $asset = Select-ReleaseAsset (ConvertFrom-Json $json) $Version
            $label = "$($asset.Tag) ($($asset.Name))"
            Set-Status 'downloading' "Baixando $label"
            $zipFile = Join-Path $work $asset.Name
            Save-GitHubFile $asset.Url $zipFile
            if ($asset.Digest -match '^sha256:([0-9a-fA-F]{64})$') {
                $actual = (Get-FileHash -LiteralPath $zipFile -Algorithm SHA256).Hash
                if ($actual -ine $Matches[1]) { throw "O SHA-256 do download nao confere com o da release ($($Matches[1])); nada foi alterado." }
            }
        }

        Test-ReleaseZip $zipFile
        $pkg = Join-Path $work 'pkg'
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($zipFile, $pkg)
        if (-not (Test-Path -LiteralPath (Join-Path $pkg 'capataz.exe'))) { throw 'O pacote nao contem capataz.exe; nada foi alterado.' }

        Set-Status 'installing' "Instalando $label em $InstallDir"
        Install-Package $pkg $InstallDir
    } finally {
        Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# -Detach: sobe uma cópia escondida (com log e status) e volta; ela não é filha do processo que chamou, então
# continua mesmo quando o servidor parar para trocar os binários.
if ($Detach -and -not $Detached) {
    $shell = Get-Command pwsh -ErrorAction SilentlyContinue
    if (-not $shell) { $shell = Get-Command powershell.exe -ErrorAction SilentlyContinue }
    if (-not $shell) { throw 'PowerShell (pwsh ou powershell.exe) não encontrado no PATH.' }
    New-Item -ItemType Directory -Force $logDir | Out-Null
    $argumentList = @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath, '-Detached',
        '-InstallDir', $InstallDir, '-Url', $Url, '-DataDir', $DataDir
    )
    # Pelo pacote o repo e vazio, e o Start-Process recusa argumento vazio.
    if ($Repo) { $argumentList += @('-Repo', $Repo) }
    if ($RestartOnly) { $argumentList += '-RestartOnly' }
    if ($FromRelease) {
        $argumentList += '-FromRelease'
        if ($Version) { $argumentList += @('-Version', $Version) }
        $argumentList += @('-GitHubRepo', $GitHubRepo)
        if ($ZipPath) { $argumentList += @('-ZipPath', $ZipPath) }
    }
    if ($NoRestart) { $argumentList += '-NoRestart' }
    $argumentList = @($argumentList | ForEach-Object { Quote-Arg $_ })
    $workDir = if ($Repo) { $Repo } else { $env:TEMP }
    Start-Process -FilePath $shell.Source -ArgumentList $argumentList -WorkingDirectory $workDir -WindowStyle Hidden
    Write-Host "Atualização iniciada em segundo plano. Log: $logPath"
    return
}

# Pelo pacote, este script mora na pasta instalada e vai ser sobrescrito pela versao nova: roda de uma copia.
if ($FromRelease -and -not $FromCopy -and -not $RestartOnly -and (Test-SameFolder $PSScriptRoot $InstallDir)) {
    $copyDir = Join-Path ([IO.Path]::GetTempPath()) ('capataz-update-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force $copyDir | Out-Null
    $copyPath = Join-Path $copyDir 'Update-Capataz.ps1'
    Copy-Item -LiteralPath $PSCommandPath -Destination $copyPath
    $hostExe = (Get-Process -Id $PID).Path
    $childArgs = @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $copyPath, '-FromCopy', '-FromRelease',
        '-InstallDir', $InstallDir, '-Url', $Url, '-DataDir', $DataDir, '-GitHubRepo', $GitHubRepo
    )
    if ($Version) { $childArgs += @('-Version', $Version) }
    if ($ZipPath) { $childArgs += @('-ZipPath', $ZipPath) }
    if ($Force) { $childArgs += '-Force' }
    if ($Detached) { $childArgs += '-Detached' }
    if ($NoRestart) { $childArgs += '-NoRestart' }
    try {
        & $hostExe @childArgs
        $childCode = $LASTEXITCODE
    } finally {
        Remove-Item -LiteralPath $copyDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    exit $childCode
}

# O processo destacado não tem console: nada de Read-Host e o log fica no transcript (Write-Host inclusive).
if ($Detached) {
    $Force = $true
    try {
        New-Item -ItemType Directory -Force $logDir | Out-Null
        Start-Transcript -Path $logPath -Append | Out-Null
        $script:transcript = $true
    } catch {
        # Sem transcript o status ainda conta o que aconteceu.
    }
}

try {
    if ($FromRelease) {
        Set-Status 'starting' "Atualizando Capataz pelo pacote (instalacao $InstallDir)"
    } else {
        Set-Status 'starting' "Atualizando Capataz (repo $Repo; instalação $InstallDir)"
        if (-not (Test-Path (Join-Path $Repo 'Capataz.sln'))) {
            throw "Repositório inválido: não achei $Repo\Capataz.sln. Use -Repo <caminho do checkout>."
        }
    }

    # 1. Publicar (ou instalar o pacote)
    if (-not $RestartOnly) {
        New-Item -ItemType Directory -Force $InstallDir | Out-Null
        New-Item -ItemType Directory -Force $logDir | Out-Null
        if ($FromRelease) {
            Install-FromRelease
            # Sem checkout: o repo gravado antes nao vale mais, o CLI passa a usar a pasta instalada.
            [ordered]@{ repo = ''; installDir = $InstallDir; source = 'release'; updatedAt = $startedAt } |
                ConvertTo-Json | Set-Content -Path $statePath -Encoding utf8
        } else {
            Set-Status 'publishing' "Publicando capataz.exe e capataz-desktop.exe em $InstallDir"
            [ordered]@{ repo = $Repo; installDir = $InstallDir; updatedAt = $startedAt } |
                ConvertTo-Json | Set-Content -Path $statePath -Encoding utf8
            foreach ($proj in 'Capataz.Server', 'Capataz.Desktop') {
                Write-Step "Publicando $proj em $InstallDir"
                dotnet publish (Join-Path $Repo "src\$proj") -c Release -r win-x64 -o $InstallDir --nologo -v quiet
                if ($LASTEXITCODE -ne 0) { throw "dotnet publish de $proj falhou; nada foi reiniciado." }
            }
        }
    }

    if ($NoRestart) {
        Set-Status 'done' "Arquivos instalados em $InstallDir; o servidor nao foi reiniciado (-NoRestart)."
        return
    }

    # 2. Jobs em andamento
    $health = Get-Health
    if ($health -and -not $Force) {
        $jobs = Invoke-RestMethod "$Url/jobs" -TimeoutSec 5
        # An empty list ("[]") can come back as one empty array object; count only real jobs.
        $running = @(@($jobs) | ForEach-Object { $_ } | Where-Object { $_.id -and -not $_.isTerminal -and -not $_.deferred })
        if ($running.Count -gt 0) {
            Write-Host "Jobs em andamento:" -ForegroundColor Yellow
            $running | ForEach-Object { Write-Host "  $($_.id)  $($_.status)  $($_.prompt)" }
            $answer = Read-Host 'Reiniciar agora interrompe esses jobs (dá para retomar com capataz resume). Continuar? [s/N]'
            if ($answer -notmatch '^[sSyY]') {
                Set-Status 'cancelled' 'Cancelado; a versão nova já está publicada e vale no próximo início.'
                Write-Host 'Cancelado. A versão nova já está publicada e vale no próximo início.'
                return
            }
        }
    }

    # 3. Parar
    $desktop = @(Get-InstalledProcess 'capataz-desktop')
    $hadDesktop = $desktop.Count -gt 0

    if ($hadDesktop) {
        Set-Status 'stopping' 'Fechando o capataz-desktop'
        & $DesktopExe --quit
        Wait-Exit $desktop 10
    }
    if ($health) {
        Set-Status 'stopping' "Parando o servidor (pid $($health.pid))"
        try { Invoke-RestMethod "$Url/admin/stop" -Method Post -TimeoutSec 5 | Out-Null } catch { }
        $server = @(Get-Process -Id $health.pid -ErrorAction SilentlyContinue)
        if ($server.Count -gt 0) { Wait-Exit $server 60 }
    }

    # 4. Subir
    if ($hadDesktop) {
        Set-Status 'starting-server' 'Abrindo o capataz-desktop (ele sobe o servidor)'
        Start-Process $DesktopExe -ArgumentList '--tray'
    } else {
        Set-Status 'starting-server' 'Subindo capataz.exe serve em segundo plano'
        Start-Process $ServerExe -ArgumentList 'serve' -WorkingDirectory $InstallDir -WindowStyle Hidden
    }

    $deadline = (Get-Date).AddSeconds(60)
    do { Start-Sleep -Milliseconds 500; $health = Get-Health } until ($health -or (Get-Date) -gt $deadline)
    if (-not $health) { throw "O servidor não respondeu em $Url/health em 60 s." }

    Get-ChildItem $InstallDir -Filter '*.old-*' | Remove-Item -Force -ErrorAction SilentlyContinue
    Set-Status 'done' "Capataz $($health.version) rodando (pid $($health.pid)) em $Url"
    Write-Host "Capataz $($health.version) rodando (pid $($health.pid)) em $Url" -ForegroundColor Green
}
catch {
    try { Set-Status 'failed' "Falhou: $_" } catch { }
    throw
}
finally {
    if ($script:transcript) {
        try { Stop-Transcript | Out-Null } catch { }
    }
}
