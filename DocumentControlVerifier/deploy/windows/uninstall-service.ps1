# ==============================================================================
# DocumentControlVerifier — Windows Service Removal Script (PowerShell)
# ==============================================================================

[CmdletBinding()]
param (
    [string]$ServiceName = "DCSVerifier"
)

$ErrorActionPreference = "Stop"

# Проверка прав администратора
$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "Скрипт должен быть запущен с правами Администратора!"
    exit 1
}

$existingService = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existingService) {
    Write-Host "Остановка службы '$ServiceName'..." -ForegroundColor Yellow
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    
    Write-Host "Удаление службы '$ServiceName' из SCM..." -ForegroundColor Cyan
    & sc.exe delete $ServiceName
    
    Write-Host "Служба '$ServiceName' успешно удалена." -ForegroundColor Green
} else {
    Write-Host "Служба '$ServiceName' не найдена в системе." -ForegroundColor Gray
}
