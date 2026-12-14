<#
.SYNOPSIS
    rev-dcs — Единый кросс-платформенный CLI экосистемы DocumentControlSystem (Master) и Verifier (Node).
.DESCRIPTION
    Поддерживаемые команды:
      rev-dcs master conf     — Запуск консольного конфигуратора ЦУ (Master)
      rev-dcs master update   — Безопасное обновление ЦУ с сохранением БД, ключей и конфигов
      rev-dcs node conf       — Запуск консольного конфигуратора узла Верификатора (Node)
      rev-dcs node update     — Безопасное обновление узла Верификатора (Node)
      rev-dcs status          — Статус регистрации путей Master/Node и служб Windows
      rev-dcs help            — Вывод справки и текущей регистрации
#>

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$MasterRoot      = $env:DCS_MASTER_ROOT
$MasterDeployDir = $env:DCS_MASTER_DEPLOY_DIR
$NodeRoot        = $env:DCS_NODE_ROOT
$NodeDeployDir   = $env:DCS_NODE_DEPLOY_DIR

function Import-RevDcsPathsJson {
    param ([string]$JsonPath)
    if (-not $JsonPath -or -not (Test-Path -LiteralPath $JsonPath)) {
        return
    }
    try {
        $raw = Get-Content -LiteralPath $JsonPath -Raw -Encoding UTF8
        if ([string]::IsNullOrWhiteSpace($raw)) { return }
        $cfg = $raw | ConvertFrom-Json
        if (-not $script:MasterRoot -and $cfg.PSObject.Properties["MasterRoot"] -and $cfg.MasterRoot) {
            $script:MasterRoot = [string]$cfg.MasterRoot
        }
        if (-not $script:MasterDeployDir -and $cfg.PSObject.Properties["MasterDeployDir"] -and $cfg.MasterDeployDir) {
            $script:MasterDeployDir = [string]$cfg.MasterDeployDir
        }
        if (-not $script:NodeRoot -and $cfg.PSObject.Properties["NodeRoot"] -and $cfg.NodeRoot) {
            $script:NodeRoot = [string]$cfg.NodeRoot
        }
        if (-not $script:NodeDeployDir -and $cfg.PSObject.Properties["NodeDeployDir"] -and $cfg.NodeDeployDir) {
            $script:NodeDeployDir = [string]$cfg.NodeDeployDir
        }
    } catch {
        # Ignore malformed paths.json and continue with fallbacks
    }
}

# 1. Чтение путей: сначала системный ProgramData, затем пользовательский LOCALAPPDATA (без перезаписи непустых полей)
if ($env:ProgramData) {
    Import-RevDcsPathsJson (Join-Path $env:ProgramData "rev-dcs\paths.json")
}
if ($env:LOCALAPPDATA) {
    Import-RevDcsPathsJson (Join-Path $env:LOCALAPPDATA "rev-dcs\paths.json")
}

# 2. Автоопределение из локального репозитория (если вызван напрямую из scripts\cli или deploy\cli) и стандартных папок служб
$ScriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$CandidateRepo = $null
try {
    $CandidateRepo = (Resolve-Path (Join-Path $ScriptDir "..\..") -ErrorAction SilentlyContinue).Path
} catch { }

if (-not $MasterRoot -and $CandidateRepo -and (Test-Path (Join-Path $CandidateRepo "DocumentControlSystem.slnx"))) {
    $MasterRoot = $CandidateRepo
}
if (-not $NodeRoot -and $CandidateRepo -and (Test-Path (Join-Path $CandidateRepo "DocumentControlVerifier.slnx"))) {
    $NodeRoot = $CandidateRepo
}

if (-not $MasterDeployDir) {
    foreach ($dir in @("C:\DocControl", "C:\Program Files\DocControl")) {
        if ((Test-Path (Join-Path $dir "Web\DocumentControl.Web.dll")) -or (Test-Path (Join-Path $dir "Configurator\DocumentControl.Configurator.dll"))) {
            $MasterDeployDir = $dir
            break
        }
    }
}

if (-not $NodeDeployDir) {
    foreach ($dir in @("C:\DocControl\Verifier", "C:\Program Files\DocControl\Verifier")) {
        if ((Test-Path (Join-Path $dir "DocumentControl.Verifier.dll")) -or (Test-Path (Join-Path $dir "DocumentControl.Verifier.exe"))) {
            $NodeDeployDir = $dir
            break
        }
    }
}

function Format-WindowsServiceState {
    param ([string]$ServiceName)
    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if (-not $svc) {
        return @{ Text = "не установлена"; Color = "DarkGray" }
    }
    switch ($svc.Status.ToString()) {
        "Running" { return @{ Text = "Running (запущена)"; Color = "Green" } }
        "Stopped" { return @{ Text = "Stopped (остановлена)"; Color = "Yellow" } }
        default   { return @{ Text = $svc.Status.ToString(); Color = "Yellow" } }
    }
}

function Show-RevDcsStatus {
    Write-Host "==================================================================" -ForegroundColor Cyan
    Write-Host "   rev-dcs — Единый CLI управления экосистемой (Master & Node)    " -ForegroundColor Cyan
    Write-Host "==================================================================" -ForegroundColor Cyan

    $mRootText   = if ($MasterRoot)      { $MasterRoot }      else { "(не зарегистрирован)" }
    $mDeployText = if ($MasterDeployDir) { $MasterDeployDir } else { "(не развёрнут как служба)" }
    $nRootText   = if ($NodeRoot)        { $NodeRoot }        else { "(не зарегистрирован)" }
    $nDeployText = if ($NodeDeployDir)   { $NodeDeployDir }   else { "(не развёрнут как служба)" }

    Write-Host ""
    Write-Host "[DCS Master — Центр управления]" -ForegroundColor Green
    Write-Host ("  Исходники (MasterRoot)      : {0}" -f $mRootText)
    Write-Host ("  Публикация (MasterDeployDir): {0}" -f $mDeployText)

    $webState = Format-WindowsServiceState "DocControl.Web"
    Write-Host -NoNewline "  Служба DocControl.Web       : "
    Write-Host $webState.Text -ForegroundColor $webState.Color

    $wrkState = Format-WindowsServiceState "DocControl.Worker"
    Write-Host -NoNewline "  Служба DocControl.Worker    : "
    Write-Host $wrkState.Text -ForegroundColor $wrkState.Color

    Write-Host ""
    Write-Host "[DCS Node — Узел верификатора]" -ForegroundColor Green
    Write-Host ("  Исходники (NodeRoot)        : {0}" -f $nRootText)
    Write-Host ("  Публикация (NodeDeployDir)  : {0}" -f $nDeployText)

    $nodeState = Format-WindowsServiceState "DCSVerifier"
    Write-Host -NoNewline "  Служба DCSVerifier          : "
    Write-Host $nodeState.Text -ForegroundColor $nodeState.Color

    $nginxProcs = Get-Process -Name "nginx" -ErrorAction SilentlyContinue
    Write-Host -NoNewline "  Прокси Nginx                : "
    if ($nginxProcs) {
        Write-Host ("активен (процессов: {0})" -f @($nginxProcs).Count) -ForegroundColor Green
    } else {
        Write-Host "не запущен" -ForegroundColor DarkGray
    }
    Write-Host ""
}

function Show-RevDcsHelp {
    Show-RevDcsStatus
    Write-Host "Использование:" -ForegroundColor Cyan
    Write-Host "  rev-dcs master conf             Запуск консольного конфигуратора ЦУ (Master)"
    Write-Host "  rev-dcs master update [опции]   Безопасное обновление ЦУ из GitHub с сохранением БД и конфигов"
    Write-Host "  rev-dcs node conf               Запуск консольного конфигуратора узла Верификатора (Node)"
    Write-Host "  rev-dcs node update [опции]     Безопасное обновление узла Верификатора (Node)"
    Write-Host "  rev-dcs status                  Просмотр путей регистрации и статуса служб"
    Write-Host "  rev-dcs help                    Вывод этой справки"
    Write-Host ""
}

function Invoke-MasterConf {
    param ([string[]]$ExtraArgs)
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
    $env:DOTNET_NOLOGO = "1"

    if ($MasterDeployDir -and (Test-Path (Join-Path $MasterDeployDir "Configurator\DocumentControl.Configurator.dll"))) {
        $dll = Join-Path $MasterDeployDir "Configurator\DocumentControl.Configurator.dll"
        $env:DCS_MASTER_DEPLOY_DIR = $MasterDeployDir
        if ($MasterRoot) { $env:DCS_MASTER_ROOT = $MasterRoot }
        Push-Location $MasterDeployDir
        try {
            & dotnet $dll @ExtraArgs
            exit $LASTEXITCODE
        } finally {
            Pop-Location
        }
    } elseif ($MasterRoot -and (Test-Path (Join-Path $MasterRoot "tools\DocumentControl.Configurator\DocumentControl.Configurator.csproj"))) {
        $csproj = Join-Path $MasterRoot "tools\DocumentControl.Configurator\DocumentControl.Configurator.csproj"
        $env:DCS_MASTER_ROOT = $MasterRoot
        Push-Location $MasterRoot
        try {
            & dotnet run --project $csproj -- @ExtraArgs
            exit $LASTEXITCODE
        } finally {
            Pop-Location
        }
    } else {
        Write-Host "[ОШИБКА] Компонент DCS Master не найден на этом компьютере." -ForegroundColor Red
        Write-Host "Запустите .\scripts\install.ps1 или .\scripts\install-service.ps1 в папке DocumentControlSystem." -ForegroundColor Yellow
        exit 1
    }
}

function Invoke-NodeConf {
    param ([string[]]$ExtraArgs)
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
    $env:DOTNET_NOLOGO = "1"

    if ($NodeDeployDir -and (Test-Path (Join-Path $NodeDeployDir "Configurator\DocumentControl.Verifier.Configurator.dll"))) {
        $dll = Join-Path $NodeDeployDir "Configurator\DocumentControl.Verifier.Configurator.dll"
        $env:DCS_NODE_DEPLOY_DIR = $NodeDeployDir
        if ($NodeRoot) { $env:DCS_NODE_ROOT = $NodeRoot }
        Push-Location $NodeDeployDir
        try {
            & dotnet $dll @ExtraArgs
            exit $LASTEXITCODE
        } finally {
            Pop-Location
        }
    } elseif ($NodeRoot -and (Test-Path (Join-Path $NodeRoot "tools\DocumentControl.Verifier.Configurator\DocumentControl.Verifier.Configurator.csproj"))) {
        $csproj = Join-Path $NodeRoot "tools\DocumentControl.Verifier.Configurator\DocumentControl.Verifier.Configurator.csproj"
        $env:DCS_NODE_ROOT = $NodeRoot
        Push-Location $NodeRoot
        try {
            & dotnet run --project $csproj -- @ExtraArgs
            exit $LASTEXITCODE
        } finally {
            Pop-Location
        }
    } else {
        Write-Host "[ОШИБКА] Компонент Verifier Node не найден на этом компьютере." -ForegroundColor Red
        Write-Host "Запустите .\deploy\windows\register-cli.ps1 или .\deploy\windows\install-service.ps1 в папке DocumentControlVerifier." -ForegroundColor Yellow
        exit 1
    }
}

function Invoke-MasterUpdate {
    param ([string[]]$ExtraArgs)
    $updateScript = $null
    if ($MasterRoot -and (Test-Path (Join-Path $MasterRoot "scripts\update.ps1"))) {
        $updateScript = Join-Path $MasterRoot "scripts\update.ps1"
    } elseif ($MasterDeployDir -and (Test-Path (Join-Path $MasterDeployDir "update.ps1"))) {
        $updateScript = Join-Path $MasterDeployDir "update.ps1"
    }

    if (-not $updateScript) {
        Write-Host "[ОШИБКА] Скрипт обновления Master (scripts\update.ps1) не найден." -ForegroundColor Red
        exit 1
    }

    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $updateScript @ExtraArgs
    exit $LASTEXITCODE
}

function Invoke-NodeUpdate {
    param ([string[]]$ExtraArgs)
    $updateScript = $null
    if ($NodeRoot -and (Test-Path (Join-Path $NodeRoot "deploy\windows\update.ps1"))) {
        $updateScript = Join-Path $NodeRoot "deploy\windows\update.ps1"
    } elseif ($NodeDeployDir -and (Test-Path (Join-Path $NodeDeployDir "update.ps1"))) {
        $updateScript = Join-Path $NodeDeployDir "update.ps1"
    }

    if (-not $updateScript) {
        Write-Host "[ОШИБКА] Скрипт обновления Node (deploy\windows\update.ps1) не найден." -ForegroundColor Red
        exit 1
    }

    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $updateScript @ExtraArgs
    exit $LASTEXITCODE
}

$Target = if ($args.Count -ge 1) { [string]$args[0] } else { "help" }
$Action = if ($args.Count -ge 2) { [string]$args[1] } else { "" }
$Rest   = if ($args.Count -gt 2) { @($args[2..($args.Count - 1)]) } else { @() }

switch ($Target.ToLowerInvariant()) {
    "master" {
        switch ($Action.ToLowerInvariant()) {
            { $_ -in @("conf", "config", "configurator") } {
                Invoke-MasterConf -ExtraArgs $Rest
            }
            { $_ -in @("update", "upgrade") } {
                Invoke-MasterUpdate -ExtraArgs $Rest
            }
            default {
                Write-Host "[ОШИБКА] Неизвестная команда для master: '$Action'" -ForegroundColor Red
                Write-Host "Доступно: rev-dcs master conf | rev-dcs master update" -ForegroundColor Cyan
                exit 1
            }
        }
    }
    { $_ -in @("node", "verifier") } {
        switch ($Action.ToLowerInvariant()) {
            { $_ -in @("conf", "config", "configurator") } {
                Invoke-NodeConf -ExtraArgs $Rest
            }
            { $_ -in @("update", "upgrade") } {
                Invoke-NodeUpdate -ExtraArgs $Rest
            }
            default {
                Write-Host "[ОШИБКА] Неизвестная команда для node: '$Action'" -ForegroundColor Red
                Write-Host "Доступно: rev-dcs node conf | rev-dcs node update" -ForegroundColor Cyan
                exit 1
            }
        }
    }
    "status" {
        Show-RevDcsStatus
    }
    { $_ -in @("help", "--help", "-h", "/?", "") } {
        Show-RevDcsHelp
    }
    default {
        Write-Host "[ОШИБКА] Неизвестная команда: '$Target'" -ForegroundColor Red
        Show-RevDcsHelp
        exit 1
    }
}
