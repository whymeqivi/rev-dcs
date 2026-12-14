<#
.SYNOPSIS
    Остановка и удаление служб Windows DocControl.Web и DocControl.Worker.
.DESCRIPTION
    Удаляет регистрацию служб из Windows Service Control Manager (SCM).
    База данных, ключи Ed25519 и архивы документов на диске сохраняются.
#>

[CmdletBinding()]
param (
    [string]$WebServiceName = "DocControl.Web",
    [string]$WorkerServiceName = "DocControl.Worker"
)

$ErrorActionPreference = "Stop"

$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "Скрипт должен быть запущен от имени Администратора (Run as Administrator)!"
    exit 1
}

foreach ($svcName in @($WorkerServiceName, $WebServiceName)) {
    $existing = Get-Service -Name $svcName -ErrorAction SilentlyContinue
    if ($existing) {
        Write-Host "Остановка службы '$svcName'..." -ForegroundColor Yellow
        Stop-Service -Name $svcName -Force -ErrorAction SilentlyContinue

        Write-Host "Удаление службы '$svcName' из SCM..." -ForegroundColor Cyan
        & sc.exe delete $svcName | Out-Null
        Write-Host "Служба '$svcName' успешно удалена." -ForegroundColor Green
    } else {
        Write-Host "Служба '$svcName' не зарегистрирована в системе." -ForegroundColor Gray
    }
}
