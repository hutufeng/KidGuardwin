<#
.SYNOPSIS
    Safely uninstall KidGuard Windows Service (requires Administrator).
.DESCRIPTION
    Restores default DACL, stops and deletes the service.
    Portable config.json and data\ inside software folder are kept intact.
#>
[CmdletBinding()]
param(
    [string]$ServiceName = "KidGuardService"
)

$ErrorActionPreference = "Stop"

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    throw "Please run this script as Administrator."
}

$defaultSddl = "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)"
sc.exe sdset $ServiceName $defaultSddl 2>$null | Out-Null

Write-Host "Stopping service $ServiceName ..." -ForegroundColor Cyan
sc.exe stop $ServiceName 2>$null | Out-Null

# Wait up to 8 seconds for service to stop cleanly
for ($i = 0; $i -lt 8; $i++) {
    $q = sc.exe query $ServiceName 2>$null
    if ($LASTEXITCODE -ne 0 -or ($q -match "STOPPED")) { break }
    Start-Sleep -Seconds 1
}

# Clean up any leftover service process so uninstall does not leave zombies
$leftover = Get-Process -Name "KidGuard.Service" -ErrorAction SilentlyContinue
if ($leftover) {
    Write-Host "Force closing remaining KidGuard.Service process..." -ForegroundColor Yellow
    $leftover | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
}

Write-Host "Deleting service $ServiceName ..." -ForegroundColor Cyan
sc.exe delete $ServiceName | Out-Null
if ($LASTEXITCODE -ne 0) {
    $check = sc.exe query $ServiceName 2>$null
    if ($LASTEXITCODE -ne 1060) {
        throw "Failed to delete service $ServiceName (code $LASTEXITCODE)."
    }
}

# Remove logon scheduled task if present
$TaskName = "KidGuardAgentLogon"
try {
    if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) {
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false | Out-Null
        Write-Host "Removed logon task: $TaskName" -ForegroundColor Green
    }
} catch {
    Write-Warning "Failed to remove logon task $TaskName : $($_.Exception.Message)"
}

Write-Host "Uninstall complete. Portable config.json and data\ folder were kept." -ForegroundColor Green
