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

.EXAMPLE
    .\scripts\Update-Capataz.ps1
.EXAMPLE
    .\scripts\Update-Capataz.ps1 -RestartOnly     # só reinicia, sem publicar
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\Capataz'),
    [string]$Url = $(if ($env:CAPATAZ_URL) { $env:CAPATAZ_URL } else { 'http://127.0.0.1:5317' }),
    [switch]$RestartOnly,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$Repo = Split-Path $PSScriptRoot -Parent
$ServerExe = Join-Path $InstallDir 'capataz.exe'
$DesktopExe = Join-Path $InstallDir 'capataz-desktop.exe'

function Write-Step([string]$Text) { Write-Host "==> $Text" -ForegroundColor Cyan }

function Get-Health {
    try { Invoke-RestMethod "$Url/health" -TimeoutSec 2 } catch { $null }
}

function Get-InstalledProcess([string]$Name) {
    Get-Process $Name -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith($InstallDir, [StringComparison]::OrdinalIgnoreCase) }
}

function Wait-Exit($Processes, [int]$Seconds) {
    foreach ($p in @($Processes)) {
        if (-not $p.WaitForExit($Seconds * 1000)) {
            Write-Warning "$($p.ProcessName) ($($p.Id)) não saiu em $Seconds s; encerrando à força."
            Stop-Process -Id $p.Id -Force
        }
    }
}

# 1. Publicar
if (-not $RestartOnly) {
    New-Item -ItemType Directory -Force $InstallDir | Out-Null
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
        if ($answer -notmatch '^[sSyY]') { Write-Host 'Cancelado. A versão nova já está publicada e vale no próximo início.'; return }
    }
}

# 3. Parar
$desktop = @(Get-InstalledProcess 'capataz-desktop')
$server = @(Get-InstalledProcess 'capataz')
$hadDesktop = $desktop.Count -gt 0

if ($hadDesktop) {
    Write-Step 'Fechando o capataz-desktop'
    & $DesktopExe --quit
    Wait-Exit $desktop 10
}
if ($health) {
    Write-Step "Parando o servidor (pid $($health.pid))"
    try { Invoke-RestMethod "$Url/admin/stop" -Method Post -TimeoutSec 5 | Out-Null } catch { }
    $server += @(Get-Process -Id $health.pid -ErrorAction SilentlyContinue)
}
if ($server.Count -gt 0) { Wait-Exit ($server | Sort-Object Id -Unique) 30 }

# 4. Subir
if ($hadDesktop) {
    Write-Step 'Abrindo o capataz-desktop (ele sobe o servidor)'
    Start-Process $DesktopExe -ArgumentList '--tray'
} else {
    Write-Step 'Subindo capataz.exe serve em segundo plano'
    Start-Process $ServerExe -ArgumentList 'serve' -WorkingDirectory $InstallDir -WindowStyle Hidden
}

$deadline = (Get-Date).AddSeconds(60)
do { Start-Sleep -Milliseconds 500; $health = Get-Health } until ($health -or (Get-Date) -gt $deadline)
if (-not $health) { throw "O servidor não respondeu em $Url/health em 60 s." }

Get-ChildItem $InstallDir -Filter '*.exe.old-*' | Remove-Item -Force -ErrorAction SilentlyContinue
Write-Host "Capataz $($health.version) rodando (pid $($health.pid)) em $Url" -ForegroundColor Green
