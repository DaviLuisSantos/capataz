<#
.SYNOPSIS
    Publica o Capataz na pasta instalada e reinicia o que estava rodando, em um comando.

.DESCRIPTION
    1. Publica capataz.exe e capataz-desktop.exe (Release, win-x64) na pasta instalada. Isso funciona com o
       servidor rodando (o exe antigo é renomeado para .old-*, ver Directory.Build.targets); se o publish
       falhar, nada é parado.
    2. Se houver job em andamento, para e pergunta antes de reiniciar (-Force pula). Um job interrompido fica
       "interrupted" e pode ser retomado com `capataz resume <id>`.
    3. Para o servidor (POST /admin/stop) e o desktop (--quit), espera saírem e sobe de novo: o desktop, se
       estava aberto (ele mesmo sobe o servidor), senão `capataz.exe serve` em segundo plano.
    4. Espera o /health responder e apaga as sobras .old-*.

    Com -Detach o script se desprende: sobe uma cópia escondida com -Detached, grava o progresso em
    <DataDir>\update-status.json e o log em <DataDir>\logs\update.log, e volta na hora. É assim que o servidor
    (POST /admin/update) e `capataz update` o usam: o updater não é filho do job, então sobrevive quando o
    servidor para para trocar os binários.

.PARAMETER Repo
    Checkout do Capataz a publicar. Padrão: o repositório deste script.

.PARAMETER InstallDir
    Pasta instalada. Padrão: %LOCALAPPDATA%\Programs\Capataz.

.PARAMETER DataDir
    Diretório de dados (logs e update.json/update-status.json). Padrão: %LOCALAPPDATA%\Capataz.

.EXAMPLE
    .\scripts\Update-Capataz.ps1
.EXAMPLE
    .\scripts\Update-Capataz.ps1 -RestartOnly     # só reinicia, sem publicar
.EXAMPLE
    .\scripts\Update-Capataz.ps1 -Detach          # publica e reinicia em segundo plano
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
    [switch]$Detached
)

$ErrorActionPreference = 'Stop'
$startedAt = (Get-Date).ToString('o')

if (-not $InstallDir) { $InstallDir = Join-Path $env:LOCALAPPDATA 'Programs\Capataz' }
if (-not $DataDir) {
    $DataDir = if ($env:Capataz__DataDirectory) { $env:Capataz__DataDirectory } else { Join-Path $env:LOCALAPPDATA 'Capataz' }
}

$statusPath = Join-Path $DataDir 'update-status.json'
$statePath = Join-Path $DataDir 'update.json'
$logDir = Join-Path $DataDir 'logs'
$logPath = Join-Path $logDir 'update.log'

# Rodado à mão, publica o checkout deste script; o servidor e a CLI passam -Repo.
if (-not $Repo) {
    $Repo = Split-Path $PSScriptRoot -Parent
}

$ServerExe = Join-Path $InstallDir 'capataz.exe'
$DesktopExe = Join-Path $InstallDir 'capataz-desktop.exe'
$script:transcript = $false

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

# -Detach: sobe uma cópia escondida (com log e status) e volta; ela não é filha do processo que chamou, então
# continua mesmo quando o servidor parar para trocar os binários.
if ($Detach -and -not $Detached) {
    $shell = Get-Command pwsh -ErrorAction SilentlyContinue
    if (-not $shell) { $shell = Get-Command powershell.exe -ErrorAction SilentlyContinue }
    if (-not $shell) { throw 'PowerShell (pwsh ou powershell.exe) não encontrado no PATH.' }
    New-Item -ItemType Directory -Force $logDir | Out-Null
    $argumentList = @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath, '-Detached',
        '-Repo', $Repo, '-InstallDir', $InstallDir, '-Url', $Url, '-DataDir', $DataDir
    )
    if ($RestartOnly) { $argumentList += '-RestartOnly' }
    $argumentList = @($argumentList | ForEach-Object { Quote-Arg $_ })
    Start-Process -FilePath $shell.Source -ArgumentList $argumentList -WorkingDirectory $Repo -WindowStyle Hidden
    Write-Host "Atualização iniciada em segundo plano. Log: $logPath"
    return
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
    Set-Status 'starting' "Atualizando Capataz (repo $Repo; instalação $InstallDir)"

    if (-not (Test-Path (Join-Path $Repo 'Capataz.sln'))) {
        throw "Repositório inválido: não achei $Repo\Capataz.sln. Use -Repo <caminho do checkout>."
    }

    # 1. Publicar
    if (-not $RestartOnly) {
        Set-Status 'publishing' "Publicando capataz.exe e capataz-desktop.exe em $InstallDir"
        New-Item -ItemType Directory -Force $InstallDir | Out-Null
        New-Item -ItemType Directory -Force $logDir | Out-Null
        [ordered]@{ repo = $Repo; installDir = $InstallDir; updatedAt = $startedAt } |
            ConvertTo-Json | Set-Content -Path $statePath -Encoding utf8
        foreach ($proj in 'Capataz.Server', 'Capataz.Desktop') {
            Write-Step "Publicando $proj em $InstallDir"
            dotnet publish (Join-Path $Repo "src\$proj") -c Release -r win-x64 -o $InstallDir --nologo -v quiet
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish de $proj falhou; nada foi reiniciado." }
        }
    }

    # 2. Jobs em andamento
    $health = Get-Health
    if ($health -and -not $Force) {
        $jobs = Invoke-RestMethod "$Url/jobs" -TimeoutSec 5
        # An empty list ("[]") can come back as one empty array object; count only real jobs.
        $running = @(@($jobs) | ForEach-Object { $_ } | Where-Object { $_.id -and -not $_.isTerminal })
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

    Get-ChildItem $InstallDir -Filter '*.exe.old-*' | Remove-Item -Force -ErrorAction SilentlyContinue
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
