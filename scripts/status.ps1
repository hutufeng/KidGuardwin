<#
.SYNOPSIS
    Read-only health check for KidGuard portable service, agent process, config, and queues.
#>
[CmdletBinding()]
param(
    [string]$ServiceName = "KidGuardService",
    [string]$AppDir = ""
)

if ([string]::IsNullOrWhiteSpace($AppDir)) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
    if (Test-Path (Join-Path $RepoRoot "KidGuard.Service.exe")) {
        $AppDir = $RepoRoot
    } elseif (Test-Path (Join-Path $RepoRoot "dist\KidGuard\KidGuard.Service.exe")) {
        $AppDir = Join-Path $RepoRoot "dist\KidGuard"
    } else {
        $AppDir = $RepoRoot
    }
}

$DataDir = Join-Path $AppDir "data"

Write-Host "=== KidGuard Service Status ===" -ForegroundColor Cyan
sc.exe query $ServiceName

Write-Host "`n=== Desktop Agent Process ===" -ForegroundColor Cyan
$agent = Get-Process -Name "KidGuard.Agent" -ErrorAction SilentlyContinue
if ($agent) {
    $agent | Select-Object Name, Id, StartTime, WorkingSet64 | Format-Table -AutoSize
} else {
    Write-Host "KidGuard.Agent is not running." -ForegroundColor Yellow
}

Write-Host "`n=== Portable Folder ($AppDir) ===" -ForegroundColor Cyan
Write-Host ("config.json exists: " + (Test-Path (Join-Path $AppDir "config.json")))

if (Test-Path $DataDir) {
    Get-ChildItem -Path $DataDir -File | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize
    $logFile = Join-Path $DataDir ("logs\{0:yyyy-MM-dd}.log" -f (Get-Date))
    if (Test-Path $logFile) {
        Write-Host "`n=== Latest Log Tail (15 lines) ===" -ForegroundColor Cyan
        Get-Content -Path $logFile -Tail 15
    }
} else {
    Write-Host "Portable data directory has not been created yet." -ForegroundColor Yellow
}
