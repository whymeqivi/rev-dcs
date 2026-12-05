<#
.SYNOPSIS
    Публикация и регистрация DocumentControl.Web и DocumentControl.Worker как служб Windows.
.DESCRIPTION
    Выполняет dotnet publish (Release) обоих проектов в целевой каталог установки,
    создаёт единые общие каталоги данных/ключей/логов и регистрирует службы Windows:
      - DocControl.Web    (Веб-панель управления ЦУ)
      - DocControl.Worker (Фоновый обработчик комплектов, QR-штампов и синхронизации)
    Требует запуска с правами Администратора (Run as Administrator).
#>

[CmdletBinding()]
param (
    [string]$InstallDir = "C:\DocControl",
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$WebServiceName = "DocControl.Web",
    [string]$WorkerServiceName = "DocControl.Worker",
    [switch]$Publish
)

$ErrorActionPreference = "Stop"
[void]$Publish

# 1. Проверка прав Администратора
$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "Скрипт должен быть запущен от имени Администратора (Run as Administrator)!"
    exit 1
}

$ScriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$RepoRoot  = (Resolve-Path "$ScriptDir\..").Path

$WebDir          = Join-Path $InstallDir "Web"
$WorkerDir       = Join-Path $InstallDir "Worker"
$ConfiguratorDir = Join-Path $InstallDir "Configurator"
$DataDir         = Join-Path $InstallDir "Data"
$KeysDir         = Join-Path $DataDir "keys"
$LogsDir         = Join-Path $InstallDir "Logs"
$SharedDb        = Join-Path $DataDir "document_control.db"
$SharedKey       = Join-Path $KeysDir "dcs_master.key"

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host "  DOCUMENT CONTROL SYSTEM — УСТАНОВКА СЛУЖБ WINDOWS       " -ForegroundColor Cyan
Write-Host "==========================================================" -ForegroundColor Cyan

# 2. Остановка существующих служб перед публикацией
foreach ($svcName in @($WebServiceName, $WorkerServiceName)) {
    $existing = Get-Service -Name $svcName -ErrorAction SilentlyContinue
    if ($existing) {
        Write-Host "Остановка существующей службы '$svcName'..." -ForegroundColor Yellow
        Stop-Service -Name $svcName -Force -ErrorAction SilentlyContinue
        & sc.exe delete $svcName | Out-Null
        Start-Sleep -Seconds 2
    }
}

# 3. Создание рабочих каталогов
foreach ($dir in @($WebDir, $WorkerDir, $ConfiguratorDir, $DataDir, $KeysDir, $LogsDir)) {
    if (-not (Test-Path $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
}

# Сохранение пользовательских appsettings.json / nodes.json при обновлении
$BackupTemp = Join-Path ([System.IO.Path]::GetTempPath()) ("dcs_svc_cfg_" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $BackupTemp -Force | Out-Null

foreach ($pair in @(
    @{ Src = "$WebDir\appsettings.json";    Dst = "$BackupTemp\web.appsettings.json" },
    @{ Src = "$WebDir\nodes.json";          Dst = "$BackupTemp\web.nodes.json" },
    @{ Src = "$WorkerDir\appsettings.json"; Dst = "$BackupTemp\worker.appsettings.json" },
    @{ Src = "$WorkerDir\nodes.json";       Dst = "$BackupTemp\worker.nodes.json" }
)) {
    if (Test-Path $pair.Src) {
        Copy-Item -Path $pair.Src -Destination $pair.Dst -Force
    }
}

# 4. Публикация проектов Web и Worker
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"

Write-Host "`n[1/4] Публикация DocumentControl.Web ($Configuration, $Runtime) -> $WebDir..." -ForegroundColor Cyan
dotnet publish "$RepoRoot\src\DocumentControl.Web\DocumentControl.Web.csproj" `
    -c $Configuration -r $Runtime --self-contained false -o $WebDir
if ($LASTEXITCODE -ne 0) {
    Write-Error "Ошибка публикации DocumentControl.Web!"
    exit 1
}

Write-Host "`n[2/4] Публикация DocumentControl.Worker ($Configuration, $Runtime) -> $WorkerDir..." -ForegroundColor Cyan
dotnet publish "$RepoRoot\src\DocumentControl.Worker\DocumentControl.Worker.csproj" `
    -c $Configuration -r $Runtime --self-contained false -o $WorkerDir
if ($LASTEXITCODE -ne 0) {
    Write-Error "Ошибка публикации DocumentControl.Worker!"
    exit 1
}

Write-Host "`n[3/4] Публикация DocumentControl.Configurator ($Configuration, $Runtime) -> $ConfiguratorDir..." -ForegroundColor Cyan
dotnet publish "$RepoRoot\tools\DocumentControl.Configurator\DocumentControl.Configurator.csproj" `
    -c $Configuration -r $Runtime --self-contained false -o $ConfiguratorDir
if ($LASTEXITCODE -ne 0) {
    Write-Error "Ошибка публикации DocumentControl.Configurator!"
    exit 1
}

# Восстановление сохранённых конфигураций поверх дефолтных при обновлении
foreach ($pair in @(
    @{ Src = "$BackupTemp\web.appsettings.json";    Dst = "$WebDir\appsettings.json" },
    @{ Src = "$BackupTemp\web.nodes.json";          Dst = "$WebDir\nodes.json" },
    @{ Src = "$BackupTemp\worker.appsettings.json"; Dst = "$WorkerDir\appsettings.json" },
    @{ Src = "$BackupTemp\worker.nodes.json";       Dst = "$WorkerDir\nodes.json" }
)) {
    if (Test-Path $pair.Src) {
        Copy-Item -Path $pair.Src -Destination $pair.Dst -Force
    }
}
Remove-Item -Path $BackupTemp -Recurse -Force -ErrorAction SilentlyContinue

# 5. Регистрация служб в Windows SCM с единым путём к SQLite БД и Ed25519 ключу
Write-Host "`n[4/4] Регистрация и запуск служб Windows..." -ForegroundColor Cyan

$WebExe    = Join-Path $WebDir "DocumentControl.Web.exe"
$WorkerExe = Join-Path $WorkerDir "DocumentControl.Worker.exe"

New-Service -Name $WebServiceName `
            -BinaryPathName "`"$WebExe`" --contentRoot `"$WebDir`"" `
            -DisplayName "DocumentControl Web Panel" `
            -Description "Веб-панель управления реестром комплектов и версий DocumentControlSystem." `
            -StartupType Automatic | Out-Null

New-Service -Name $WorkerServiceName `
            -BinaryPathName "`"$WorkerExe`" --contentRoot `"$WorkerDir`"" `
            -DisplayName "DocumentControl Worker Engine" `
            -Description "Фоновая служба обработки чертежей, нанесения QR-кодов и синхронизации узлов DocumentControlSystem." `
            -StartupType Automatic | Out-Null

# Переменные окружения служб: единая БД и мастер-ключ Ed25519 для Web и Worker
[string[]]$WebEnv = @(
    "ASPNETCORE_ENVIRONMENT=Production",
    "DOTNET_CLI_TELEMETRY_OPTOUT=1",
    "Database__Path=$SharedDb",
    "Security__Ed25519__PrivateKeyPath=$SharedKey"
)
[string[]]$WorkerEnv = @(
    "DOTNET_ENVIRONMENT=Production",
    "DOTNET_CLI_TELEMETRY_OPTOUT=1",
    "Database__Path=$SharedDb",
    "Security__Ed25519__PrivateKeyPath=$SharedKey"
)

Set-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$WebServiceName" -Name "Environment" -Value $WebEnv -Type MultiString
Set-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$WorkerServiceName" -Name "Environment" -Value $WorkerEnv -Type MultiString

# Политика автоперезапуска при сбоях (5с / 10с / 60с)
& sc.exe failure $WebServiceName reset= 86400 actions= restart/5000/restart/10000/restart/60000 | Out-Null
& sc.exe failure $WorkerServiceName reset= 86400 actions= restart/5000/restart/10000/restart/60000 | Out-Null

Start-Service -Name $WebServiceName
Start-Service -Name $WorkerServiceName

# 6. Копирование скрипта безопасного обновления и регистрация глобального CLI rev-dcs
$updateSrc = Join-Path $ScriptDir "update.ps1"
if (Test-Path -LiteralPath $updateSrc) {
    Copy-Item -LiteralPath $updateSrc -Destination (Join-Path $InstallDir "update.ps1") -Force
}

$registerCliScript = Join-Path $ScriptDir "register-cli.ps1"
if (Test-Path -LiteralPath $registerCliScript) {
    & $registerCliScript -MasterRoot $RepoRoot -MasterDeployDir $InstallDir
}

Write-Host ""
Write-Host "Службы успешно установлены и запущены!" -ForegroundColor Green
Write-Host "  - $WebServiceName    : $((Get-Service -Name $WebServiceName).Status)" -ForegroundColor Green
Write-Host "  - $WorkerServiceName : $((Get-Service -Name $WorkerServiceName).Status)" -ForegroundColor Green
Write-Host "  - Единая БД SQLite   : $SharedDb" -ForegroundColor Gray
Write-Host "  - Ключ Ed25519       : $SharedKey" -ForegroundColor Gray
Write-Host "  - Конфигуратор CLI   : rev-dcs master conf" -ForegroundColor Cyan
Write-Host "  - Обновление CLI     : rev-dcs master update" -ForegroundColor Cyan
