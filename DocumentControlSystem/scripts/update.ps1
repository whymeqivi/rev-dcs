<#
.SYNOPSIS
    Безопасное обновление DocumentControlSystem (Master) на Windows.
.DESCRIPTION
    Поддерживает два режима работы:
      1) Обновление развёрнутых служб Windows (C:\DocControl: DocControl.Web + DocControl.Worker + Configurator)
         с остановкой служб, резервным копированием appsettings.json / nodes.json / .env,
         перепубликацией, восстановлением конфигов и запуском служб.
      2) Локальное обновление dev-репозитория (git pull --ff-only + dotnet build -c Release).
    База данных (data/*.db) и приватные ключи Ed25519 (keys/*.key) не затрагиваются.
#>

[CmdletBinding()]
param (
    [string]$InstallDir = "",
    [string]$RepoRoot = "",
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$WebServiceName = "DocControl.Web",
    [string]$WorkerServiceName = "DocControl.Worker",
    [switch]$SkipPull,
    [switch]$DevOnly
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Read-RevDcsPathsJson {
    param ([string]$JsonPath, [string]$PropertyName)
    if (-not $JsonPath -or -not (Test-Path -LiteralPath $JsonPath)) { return "" }
    try {
        $raw = Get-Content -LiteralPath $JsonPath -Raw -Encoding UTF8
        if ([string]::IsNullOrWhiteSpace($raw)) { return "" }
        $cfg = $raw | ConvertFrom-Json
        if ($cfg.PSObject.Properties[$PropertyName] -and -not [string]::IsNullOrWhiteSpace([string]$cfg.$PropertyName)) {
            return [string]$cfg.$PropertyName
        }
    } catch { }
    return ""
}

$ScriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }

# Определение RepoRoot (исходники)
if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = $env:DCS_MASTER_ROOT
}
if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $candidate = $null
    try { $candidate = (Resolve-Path (Join-Path $ScriptDir "..") -ErrorAction SilentlyContinue).Path } catch { }
    if ($candidate -and (Test-Path (Join-Path $candidate "DocumentControlSystem.slnx"))) {
        $RepoRoot = $candidate
    }
}
if ([string]::IsNullOrWhiteSpace($RepoRoot) -and $env:ProgramData) {
    $RepoRoot = Read-RevDcsPathsJson (Join-Path $env:ProgramData "rev-dcs\paths.json") "MasterRoot"
}
if ([string]::IsNullOrWhiteSpace($RepoRoot) -and $env:LOCALAPPDATA) {
    $RepoRoot = Read-RevDcsPathsJson (Join-Path $env:LOCALAPPDATA "rev-dcs\paths.json") "MasterRoot"
}

# Определение InstallDir (публикация служб)
if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $InstallDir = $env:DCS_MASTER_DEPLOY_DIR
}
if ([string]::IsNullOrWhiteSpace($InstallDir) -and $env:ProgramData) {
    $InstallDir = Read-RevDcsPathsJson (Join-Path $env:ProgramData "rev-dcs\paths.json") "MasterDeployDir"
}
if ([string]::IsNullOrWhiteSpace($InstallDir) -and $env:LOCALAPPDATA) {
    $InstallDir = Read-RevDcsPathsJson (Join-Path $env:LOCALAPPDATA "rev-dcs\paths.json") "MasterDeployDir"
}
if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    foreach ($dir in @("C:\DocControl", "C:\Program Files\DocControl")) {
        if ((Test-Path (Join-Path $dir "Web\DocumentControl.Web.dll")) -or (Test-Path (Join-Path $dir "Web\DocumentControl.Web.exe"))) {
            $InstallDir = $dir
            break
        }
    }
}

$webSvc    = Get-Service -Name $WebServiceName -ErrorAction SilentlyContinue
$workerSvc = Get-Service -Name $WorkerServiceName -ErrorAction SilentlyContinue
$hasSvc    = ($null -ne $webSvc) -or ($null -ne $workerSvc)
$hasDeploy = (-not [string]::IsNullOrWhiteSpace($InstallDir)) -and (
    (Test-Path (Join-Path $InstallDir "Web\DocumentControl.Web.dll")) -or
    (Test-Path (Join-Path $InstallDir "Web\DocumentControl.Web.exe"))
)
$IsServiceUpdate = (-not $DevOnly) -and ($hasSvc -or $hasDeploy)
if ($IsServiceUpdate -and [string]::IsNullOrWhiteSpace($InstallDir)) {
    $InstallDir = "C:\DocControl"
}

Write-Host "==================================================================" -ForegroundColor Cyan
Write-Host "   DocumentControlSystem (Master) — Безопасное обновление Windows " -ForegroundColor Cyan
Write-Host "==================================================================" -ForegroundColor Cyan

if ([string]::IsNullOrWhiteSpace($RepoRoot) -or -not (Test-Path -LiteralPath $RepoRoot)) {
    Write-Error "Каталог исходников DocumentControlSystem (MasterRoot) не найден. Укажите -RepoRoot или зарегистрируйте CLI через scripts\register-cli.ps1."
    exit 1
}

if ($IsServiceUpdate) {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        Write-Error "Обновление служб Windows ($InstallDir) требует запуска PowerShell от имени Администратора (Run as Administrator)!"
        exit 1
    }
    Write-Host "Режим     : Production Windows Services ($InstallDir)" -ForegroundColor Gray
} else {
    Write-Host "Режим     : Локальная сборка репозитория (dev)" -ForegroundColor Gray
}
Write-Host "Исходники : $RepoRoot" -ForegroundColor Gray

# 1. Безопасный git pull --ff-only (если дерево чистое и не задан -SkipPull)
Write-Host "`n[1/5] Проверка Git-репозитория..." -ForegroundColor Yellow
if ($SkipPull) {
    Write-Host "  -> Пропущено по флагу -SkipPull." -ForegroundColor DarkGray
} elseif (Get-Command git -ErrorAction SilentlyContinue) {
    $gitToplevel = $null
    $gitStatus = $null
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $rawOut = @(& git -C $RepoRoot rev-parse --show-toplevel 2>$null)
        $gitRevExit = $LASTEXITCODE
        $rawTop = ($rawOut | Select-Object -First 1)
        if ($gitRevExit -eq 0 -and -not [string]::IsNullOrWhiteSpace($rawTop)) {
            $candidateTop = $rawTop.Trim()
            if (Test-Path -LiteralPath (Join-Path $candidateTop ".git")) {
                $gitToplevel = $candidateTop
                $gitStatus = @(& git -C $gitToplevel status --porcelain 2>$null)
            }
        }
    } finally {
        $ErrorActionPreference = $prevEap
    }

    if (-not [string]::IsNullOrWhiteSpace($gitToplevel)) {
        if ([string]::IsNullOrWhiteSpace(($gitStatus -join ""))) {
            Write-Host "  -> Рабочее дерево чистое ($gitToplevel) — выполняется git pull --ff-only..." -ForegroundColor Cyan
            & git -C $gitToplevel pull --ff-only
            if ($LASTEXITCODE -ne 0) {
                Write-Error "Ошибка выполнения git pull --ff-only! Проверьте сетевое подключение или состояние ветки."
                exit 1
            }
            Write-Host "  -> Исходный код успешно обновлён." -ForegroundColor Green
        } else {
            Write-Host "  -> [ВНИМАНИЕ] Обнаружены локальные незакоммиченные изменения — git pull пропущен." -ForegroundColor Yellow
            Write-Host "     Будет выполнена пересборка текущего локального дерева." -ForegroundColor Yellow
        }
    } else {
        Write-Host "  -> Git-репозиторий не обнаружен — шаг pull пропущен." -ForegroundColor DarkGray
    }
} else {
    Write-Host "  -> git CLI не обнаружен — шаг pull пропущен." -ForegroundColor DarkGray
}

$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"

# Ветка dev-обновления (без Windows Services)
if (-not $IsServiceUpdate) {
    Write-Host "`n[2/5] Восстановление зависимостей и сборка решения ($Configuration)..." -ForegroundColor Yellow
    $slnFile = if (Test-Path (Join-Path $RepoRoot "DocumentControlSystem.slnx")) {
        Join-Path $RepoRoot "DocumentControlSystem.slnx"
    } else {
        Join-Path $RepoRoot "DocumentControlSystem.sln"
    }
    & dotnet restore $slnFile -m:1
    if ($LASTEXITCODE -ne 0) { Write-Error "Ошибка dotnet restore!"; exit 1 }
    & dotnet build $slnFile -c $Configuration --no-restore -m:1
    if ($LASTEXITCODE -ne 0) { Write-Error "Ошибка dotnet build!"; exit 1 }

    $regScript = Join-Path $RepoRoot "scripts\register-cli.ps1"
    if (Test-Path -LiteralPath $regScript) {
        Write-Host "`n[3/5] Обновление глобальной CLI-команды rev-dcs..." -ForegroundColor Yellow
        & $regScript -MasterRoot $RepoRoot
    }

    Write-Host "`n[УСПЕХ] Локальное обновление DocumentControlSystem завершено!" -ForegroundColor Green
    Write-Host "БД (data\*.db), ключи (data\keys\*.key) и конфиги сохранены без изменений." -ForegroundColor Gray
    exit 0
}

# Ветка Production Windows Service Update
$WebDir          = Join-Path $InstallDir "Web"
$WorkerDir       = Join-Path $InstallDir "Worker"
$ConfiguratorDir = Join-Path $InstallDir "Configurator"

# 2. Остановка служб Windows
Write-Host "`n[2/5] Остановка служб $WorkerServiceName и $WebServiceName..." -ForegroundColor Yellow
foreach ($svcName in @($WorkerServiceName, $WebServiceName)) {
    $svc = Get-Service -Name $svcName -ErrorAction SilentlyContinue
    if ($svc -and $svc.Status -ne "Stopped") {
        Write-Host "  -> Остановка $svcName..." -ForegroundColor DarkGray
        Stop-Service -Name $svcName -Force
        $svc.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(30))
    }
}

# 3. Резервное копирование пользовательских конфигураций (БД в Data\ и ключи в Data\keys\ не затрагиваются)
Write-Host "`n[3/5] Резервное копирование конфигурационных файлов..." -ForegroundColor Yellow
$BackupTemp = Join-Path ([System.IO.Path]::GetTempPath()) ("dcs_master_upd_" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $BackupTemp -Force | Out-Null

$ConfigPairs = @(
    @{ Live = (Join-Path $WebDir "appsettings.json");    Bak = (Join-Path $BackupTemp "web.appsettings.json") },
    @{ Live = (Join-Path $WebDir "nodes.json");          Bak = (Join-Path $BackupTemp "web.nodes.json") },
    @{ Live = (Join-Path $WebDir ".env");                Bak = (Join-Path $BackupTemp "web.env") },
    @{ Live = (Join-Path $WorkerDir "appsettings.json"); Bak = (Join-Path $BackupTemp "worker.appsettings.json") },
    @{ Live = (Join-Path $WorkerDir "nodes.json");       Bak = (Join-Path $BackupTemp "worker.nodes.json") },
    @{ Live = (Join-Path $WorkerDir ".env");             Bak = (Join-Path $BackupTemp "worker.env") },
    @{ Live = (Join-Path $InstallDir ".env");            Bak = (Join-Path $BackupTemp "root.env") }
)

foreach ($pair in $ConfigPairs) {
    if (Test-Path -LiteralPath $pair.Live) {
        Copy-Item -LiteralPath $pair.Live -Destination $pair.Bak -Force
        Write-Host "  -> Сохранена копия: $($pair.Live)" -ForegroundColor DarkGray
    }
}

# 4. Публикация Web, Worker и Configurator с гарантированным восстановлением конфигов
Write-Host "`n[4/5] Публикация Web, Worker и Configurator ($Configuration, $Runtime)..." -ForegroundColor Yellow
foreach ($dir in @($WebDir, $WorkerDir, $ConfiguratorDir)) {
    if (-not (Test-Path -LiteralPath $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
}

try {
    & dotnet publish (Join-Path $RepoRoot "src\DocumentControl.Web\DocumentControl.Web.csproj") `
        -c $Configuration -r $Runtime --self-contained false -o $WebDir
    if ($LASTEXITCODE -ne 0) { throw "Ошибка публикации DocumentControl.Web!" }

    & dotnet publish (Join-Path $RepoRoot "src\DocumentControl.Worker\DocumentControl.Worker.csproj") `
        -c $Configuration -r $Runtime --self-contained false -o $WorkerDir
    if ($LASTEXITCODE -ne 0) { throw "Ошибка публикации DocumentControl.Worker!" }

    & dotnet publish (Join-Path $RepoRoot "tools\DocumentControl.Configurator\DocumentControl.Configurator.csproj") `
        -c $Configuration -r $Runtime --self-contained false -o $ConfiguratorDir
    if ($LASTEXITCODE -ne 0) { throw "Ошибка публикации DocumentControl.Configurator!" }
} finally {
    foreach ($pair in $ConfigPairs) {
        if (Test-Path -LiteralPath $pair.Bak) {
            Copy-Item -LiteralPath $pair.Bak -Destination $pair.Live -Force
        }
    }
    Remove-Item -LiteralPath $BackupTemp -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host "  -> Пользовательские конфигурации восстановлены." -ForegroundColor Green
}

# Обновление локальной копии update.ps1 и регистрации CLI rev-dcs
$srcUpdate = Join-Path $RepoRoot "scripts\update.ps1"
$dstUpdate = Join-Path $InstallDir "update.ps1"
if ((Test-Path -LiteralPath $srcUpdate) -and (-not $srcUpdate.Equals($dstUpdate, [System.StringComparison]::OrdinalIgnoreCase))) {
    Copy-Item -LiteralPath $srcUpdate -Destination $dstUpdate -Force
}

$regScript = Join-Path $RepoRoot "scripts\register-cli.ps1"
if (Test-Path -LiteralPath $regScript) {
    & $regScript -MasterRoot $RepoRoot -MasterDeployDir $InstallDir
}

# 5. Запуск служб Windows и проверка состояния
Write-Host "`n[5/5] Запуск служб $WebServiceName и $WorkerServiceName..." -ForegroundColor Yellow
foreach ($svcName in @($WebServiceName, $WorkerServiceName)) {
    $svc = Get-Service -Name $svcName -ErrorAction SilentlyContinue
    if ($svc) {
        Start-Service -Name $svcName
        $svc.WaitForStatus("Running", [TimeSpan]::FromSeconds(30))
        Write-Host "  -> $svcName : $((Get-Service -Name $svcName).Status)" -ForegroundColor Green
    }
}

Write-Host ""
Write-Host "==================================================================" -ForegroundColor Green
Write-Host "   Обновление DCS Master успешно завершено!                       " -ForegroundColor Green
Write-Host "==================================================================" -ForegroundColor Green
Write-Host "БД ($InstallDir\Data\*.db), ключи ($InstallDir\Data\keys\*.key) и конфиги сохранены." -ForegroundColor Gray
