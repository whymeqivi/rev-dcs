# ==============================================================================
# DocumentControlVerifier — Windows Service Installation Script (PowerShell)
#
# ПАСПОРТ СКРИПТА:
# Назначение: Публикация (опционально) и регистрация приложения как службы Windows.
# Интеграция: Служба взаимодействует с Service Control Manager (SCM) через
# Microsoft.Extensions.Hosting.WindowsServices (AddWindowsService).
# В рабочей папке $InstallDir автоматически создаются подкаталоги data/ и logs/
# в соответствии с GetSharedVerifierRoot() в Program.cs.
#
# ТРЕБОВАНИЯ:
# - Запуск в консоли PowerShell от имени Администратора (Elevated Administrator).
# ==============================================================================

[CmdletBinding()]
param (
    [string]$ServiceName = "DCSVerifier",
    [string]$DisplayName = "DocumentControl Verifier Service",
    [string]$Description = "Публичный сервис верификации чертежей экосистемы DocumentControlSystem.",
    [string]$InstallDir = "C:\DocControl\Verifier",
    [string]$ExeName = "DocumentControl.Verifier.exe",
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [switch]$Publish
)

$ErrorActionPreference = "Stop"

# 1. Проверка прав администратора
$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "Скрипт должен быть запущен с правами Администратора (Run as Administrator)!"
    exit 1
}

$ScriptDir        = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$RepoRoot         = (Resolve-Path "$ScriptDir\..\..").Path
$Csproj           = Join-Path $RepoRoot "src\DocumentControl.Verifier\DocumentControl.Verifier.csproj"
$ConfiguratorProj = Join-Path $RepoRoot "tools\DocumentControl.Verifier.Configurator\DocumentControl.Verifier.Configurator.csproj"
$ConfiguratorDir  = Join-Path $InstallDir "Configurator"

# 2. Остановка существующей службы перед обновлением бинарников
$existingService = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existingService) {
    Write-Host "Служба '$ServiceName' уже существует. Остановка перед обновлением..." -ForegroundColor Yellow
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    & sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 2
}

$exePath = Join-Path $InstallDir $ExeName

# 3. Автоматическая публикация из исходников (если указан -Publish или бинарник ещё не собран)
if (($Publish -or -not (Test-Path $exePath)) -and (Test-Path $Csproj)) {
    Write-Host "Публикация DocumentControl.Verifier ($Configuration, $Runtime) -> $InstallDir..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null

    $BackupCfg = $null
    $BackupEnv = $null
    if (Test-Path "$InstallDir\appsettings.json") {
        $BackupCfg = Get-Content "$InstallDir\appsettings.json" -Raw
    }
    if (Test-Path "$InstallDir\.env") {
        $BackupEnv = Get-Content "$InstallDir\.env" -Raw
    }

    $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
    $env:DOTNET_NOLOGO = "1"
    dotnet publish $Csproj -c $Configuration -r $Runtime --self-contained false -o $InstallDir
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Ошибка публикации проекта DocumentControl.Verifier!"
        exit 1
    }

    if ($null -ne $BackupCfg) {
        Set-Content -Path "$InstallDir\appsettings.json" -Value $BackupCfg -Encoding UTF8
    }
    if ($null -ne $BackupEnv) {
        Set-Content -Path "$InstallDir\.env" -Value $BackupEnv -Encoding UTF8
    }
}

# 3.1. Публикация консольного конфигуратора в $InstallDir\Configurator
$configuratorDll = Join-Path $ConfiguratorDir "DocumentControl.Verifier.Configurator.dll"
if (($Publish -or -not (Test-Path $configuratorDll)) -and (Test-Path $ConfiguratorProj)) {
    Write-Host "Публикация DocumentControl.Verifier.Configurator ($Configuration, $Runtime) -> $ConfiguratorDir..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Path $ConfiguratorDir -Force | Out-Null
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
    $env:DOTNET_NOLOGO = "1"
    dotnet publish $ConfiguratorProj -c $Configuration -r $Runtime --self-contained false -o $ConfiguratorDir
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Ошибка публикации проекта DocumentControl.Verifier.Configurator!"
        exit 1
    }
}

# 4. Проверка наличия исполняемого файла и подготовка data/ + logs/ (согласовано с GetSharedVerifierRoot)
if (-not (Test-Path $exePath)) {
    Write-Error "Исполняемый файл не найден по пути: $exePath. Сначала опубликуйте проект (или запустите с флагом -Publish)."
    exit 1
}

foreach ($sub in @("data", "logs")) {
    $subDir = Join-Path $InstallDir $sub
    if (-not (Test-Path $subDir)) {
        New-Item -ItemType Directory -Path $subDir -Force | Out-Null
    }
}

# 5. Регистрация службы в Windows SCM
Write-Host "Регистрация службы '$ServiceName'..." -ForegroundColor Cyan
New-Service -Name $ServiceName `
            -BinaryPathName "`"$exePath`" --contentRoot `"$InstallDir`"" `
            -DisplayName $DisplayName `
            -Description $Description `
            -StartupType Automatic | Out-Null

[string[]]$SvcEnv = @(
    "ASPNETCORE_ENVIRONMENT=Production",
    "DOTNET_CLI_TELEMETRY_OPTOUT=1"
)
Set-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName" -Name "Environment" -Value $SvcEnv -Type MultiString

# 6. Настройка автоперезапуска при сбоях (Recovery Actions: 5с / 10с / 60с)
Write-Host "Настройка политики восстановления при сбоях..." -ForegroundColor Cyan
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/10000/restart/60000 | Out-Null

# 7. Запуск службы
Write-Host "Запуск службы '$ServiceName'..." -ForegroundColor Green
Start-Service -Name $ServiceName

# 8. Копирование скрипта безопасного обновления и регистрация глобального CLI rev-dcs
$updateSrc = Join-Path $ScriptDir "update.ps1"
if (Test-Path -LiteralPath $updateSrc) {
    Copy-Item -LiteralPath $updateSrc -Destination (Join-Path $InstallDir "update.ps1") -Force
}

$registerCliScript = Join-Path $ScriptDir "register-cli.ps1"
if (Test-Path -LiteralPath $registerCliScript) {
    & $registerCliScript -NodeRoot $RepoRoot -NodeDeployDir $InstallDir
}

$status = (Get-Service -Name $ServiceName).Status
Write-Host "Служба '$ServiceName' успешно установлена и запущена. Статус: $status" -ForegroundColor Green
Write-Host "  - Конфигуратор CLI : rev-dcs node conf" -ForegroundColor Cyan
Write-Host "  - Обновление CLI   : rev-dcs node update" -ForegroundColor Cyan
