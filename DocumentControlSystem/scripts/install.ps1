<#
.SYNOPSIS
    Скрипт развертывания и первого запуска DocumentControlSystem (Plug & Play).
.DESCRIPTION
    Выполняет проверку зависимостей, создание единых корневых рабочих директорий (data/, data/keys/, logs/)
    и компиляцию решения DocumentControlSystem.slnx.
#>

[CmdletBinding()]
param (
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host "  DOCUMENT CONTROL SYSTEM — СКРИПТ УСТАНОВКИ (PLUG & PLAY)  " -ForegroundColor Cyan
Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host ""

$ScriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$RepoRoot  = (Resolve-Path "$ScriptDir\..").Path

Set-Location $RepoRoot

# 1. Проверка .NET SDK
Write-Host "[1/5] Проверка наличия .NET SDK..." -ForegroundColor Yellow
try {
    $dotnetVersion = dotnet --version
    Write-Host "  -> Обнаружен .NET SDK версии: $dotnetVersion" -ForegroundColor Green
} catch {
    Write-Error "Критическая ошибка: .NET SDK не установлен или не добавлен в PATH! Установите .NET 8 SDK или выше."
    exit 1
}

# 2. Создание единых корневых рабочих директорий (согласовано с AppPathResolver)
Write-Host "[2/5] Подготовка каталогов данных, ключей и логов..." -ForegroundColor Yellow
$DirectoriesToCreate = @(
    "$RepoRoot\data",
    "$RepoRoot\data\keys",
    "$RepoRoot\logs"
)

foreach ($dir in $DirectoriesToCreate) {
    if (-not (Test-Path $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
        Write-Host "  -> Создан каталог: $dir" -ForegroundColor DarkGray
    } else {
        Write-Host "  -> Каталог готов : $dir" -ForegroundColor DarkGray
    }
}

# 3. Восстановление пакетов и сборка решения
Write-Host "[3/5] Восстановление зависимостей и сборка решения ($Configuration)..." -ForegroundColor Yellow
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = "1"
$env:MSBUILDUSESERVER = "0"
$env:DOTNET_NOLOGO = "1"

$slnFile = if (Test-Path "$RepoRoot\DocumentControlSystem.slnx") { "DocumentControlSystem.slnx" } else { "DocumentControlSystem.sln" }
dotnet restore $slnFile -m:1
if ($LASTEXITCODE -ne 0) {
    Write-Error "Ошибка при восстановлении NuGet пакетов!"
    exit 1
}

dotnet build $slnFile -c $Configuration --no-restore -m:1
if ($LASTEXITCODE -ne 0) {
    Write-Error "Ошибка при компиляции проектов решения!"
    exit 1
}
Write-Host "  -> Сборка решения успешно завершена." -ForegroundColor Green

# 4. Проверка файлов быстрого старта и регистрация глобальной CLI rev-dcs
Write-Host "[4/5] Проверка скриптов запуска и регистрация глобального CLI rev-dcs..." -ForegroundColor Yellow
Write-Host "  -> Консольный запуск : start-web.bat, start-worker.bat, run-configurator.bat" -ForegroundColor Green
Write-Host "  -> Службы Windows    : scripts\install-service.ps1, scripts\uninstall-service.ps1" -ForegroundColor Green

$registerCliScript = Join-Path $ScriptDir "register-cli.ps1"
if (Test-Path -LiteralPath $registerCliScript) {
    & $registerCliScript -MasterRoot $RepoRoot
}

# 5. Итоги установки
Write-Host ""
Write-Host "[5/5] Установка успешно завершена!" -ForegroundColor Green
Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host "ИНСТРУКЦИЯ ПО ЗАПУСКУ:" -ForegroundColor White
Write-Host " 1. Настройка путей и параметров : rev-dcs master conf  (или .\run-configurator.bat)"
Write-Host " 2. Безопасное обновление ЦУ     : rev-dcs master update"
Write-Host " 3. Статус экосистемы и служб    : rev-dcs status"
Write-Host " 4. Запуск веб-панели управления : .\start-web.bat"
Write-Host " 5. Запуск фонового воркера      : .\start-worker.bat"
Write-Host " 6. Установка как служб Windows  : .\scripts\install-service.ps1 (от Администратора)"
Write-Host "==========================================================" -ForegroundColor Cyan
