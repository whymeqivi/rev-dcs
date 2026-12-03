<#
.SYNOPSIS
    Регистрация глобальной CLI-команды `rev-dcs` в PATH для Verifier Node.
.DESCRIPTION
    - С правами Администратора: копирует rev-dcs.cmd + rev-dcs.ps1 в $env:ProgramData\rev-dcs\bin,
      обновляет $env:ProgramData\rev-dcs\paths.json (сохраняя регистрацию Master!) и идемпотентно
      добавляет каталог в системный Machine PATH.
    - Без прав Администратора: копирует в $env:LOCALAPPDATA\rev-dcs\bin, обновляет
      $env:LOCALAPPDATA\rev-dcs\paths.json и идемпотентно добавляет каталог в User PATH.
#>

[CmdletBinding()]
param (
    [string]$NodeRoot = "",
    [string]$NodeDeployDir = ""
)

$ErrorActionPreference = "Stop"

$ScriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$RepoRoot  = (Resolve-Path (Join-Path $ScriptDir "..\..")).Path
if ([string]::IsNullOrWhiteSpace($NodeRoot)) {
    $NodeRoot = $RepoRoot
}
$CliSourceDir = Join-Path $RepoRoot "deploy\cli"

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
$isAdmin   = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

if ($isAdmin) {
    $BaseDir   = Join-Path $env:ProgramData "rev-dcs"
    $PathScope = "Machine"
} else {
    $BaseDir   = Join-Path $env:LOCALAPPDATA "rev-dcs"
    $PathScope = "User"
}

$BinDir    = Join-Path $BaseDir "bin"
$PathsFile = Join-Path $BaseDir "paths.json"

New-Item -ItemType Directory -Path $BinDir -Force | Out-Null

Copy-Item -LiteralPath (Join-Path $CliSourceDir "rev-dcs.cmd") -Destination (Join-Path $BinDir "rev-dcs.cmd") -Force
Copy-Item -LiteralPath (Join-Path $CliSourceDir "rev-dcs.ps1") -Destination (Join-Path $BinDir "rev-dcs.ps1") -Force

# Чтение существующего paths.json с сохранением регистрации MasterRoot / MasterDeployDir
$state = [ordered]@{
    MasterRoot      = $null
    MasterDeployDir = $null
    NodeRoot        = $null
    NodeDeployDir   = $null
}

if (Test-Path -LiteralPath $PathsFile) {
    try {
        $existingRaw = Get-Content -LiteralPath $PathsFile -Raw -Encoding UTF8
        if (-not [string]::IsNullOrWhiteSpace($existingRaw)) {
            $existing = $existingRaw | ConvertFrom-Json
            foreach ($k in @("MasterRoot", "MasterDeployDir", "NodeRoot", "NodeDeployDir")) {
                if ($existing.PSObject.Properties[$k] -and -not [string]::IsNullOrWhiteSpace([string]$existing.$k)) {
                    $state[$k] = [string]$existing.$k
                }
            }
        }
    } catch { }
}

if (-not [string]::IsNullOrWhiteSpace($NodeRoot)) {
    $state["NodeRoot"] = $NodeRoot
}
if (-not [string]::IsNullOrWhiteSpace($NodeDeployDir)) {
    $state["NodeDeployDir"] = $NodeDeployDir
}

$jsonText = $state | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText($PathsFile, $jsonText, (New-Object System.Text.UTF8Encoding($false)))

# Идемпотентное добавление $BinDir в Machine/User PATH + текущий процесс $env:PATH
$normalizedBin = $BinDir.TrimEnd('\')
$currentPersistentPath = [Environment]::GetEnvironmentVariable("Path", $PathScope)
if ([string]::IsNullOrWhiteSpace($currentPersistentPath)) {
    $pathEntries = @()
} else {
    $pathEntries = @($currentPersistentPath -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
}

$alreadyInPersistent = $false
foreach ($entry in $pathEntries) {
    if ($entry.Trim().TrimEnd('\').Equals($normalizedBin, [System.StringComparison]::OrdinalIgnoreCase)) {
        $alreadyInPersistent = $true
        break
    }
}

if (-not $alreadyInPersistent) {
    $newPersistentPath = if ($pathEntries.Count -gt 0) { ($pathEntries -join ';') + ';' + $BinDir } else { $BinDir }
    [Environment]::SetEnvironmentVariable("Path", $newPersistentPath, $PathScope)
    Write-Host "  -> Добавлен в $PathScope PATH: $BinDir" -ForegroundColor Green
} else {
    Write-Host "  -> Уже присутствует в $PathScope PATH: $BinDir" -ForegroundColor DarkGray
}

$procEntries = @($env:PATH -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
$alreadyInProc = $false
foreach ($entry in $procEntries) {
    if ($entry.Trim().TrimEnd('\').Equals($normalizedBin, [System.StringComparison]::OrdinalIgnoreCase)) {
        $alreadyInProc = $true
        break
    }
}
if (-not $alreadyInProc) {
    $env:PATH = "$BinDir;$env:PATH"
}

Write-Host "  -> CLI 'rev-dcs' зарегистрирован ($PathsFile): используйте 'rev-dcs node conf' или 'rev-dcs status'." -ForegroundColor Green
