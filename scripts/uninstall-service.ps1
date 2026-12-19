<#
.SYNOPSIS
    Safely uninstall KidGuard Windows Service (requires Administrator).
.DESCRIPTION
    Disables crash auto-restart, restores default DACL, stops and deletes the service,
    and removes the KidGuardAgentLogon scheduled task.
    Portable config.json and data\ inside software folder are kept intact.
#>
[CmdletBinding()]
param(
    [string]$ServiceName = "KidGuardService"
)

$ErrorActionPreference = "Continue"

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    throw "Please run this script as Administrator."
}

$defaultSddl = "D:(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;AU)"

# 1. Disable crash auto-restart FIRST so stopping/killing never triggers SCM restart loop
sc.exe failure $ServiceName reset= 0 actions= "" 2>$null | Out-Null
sc.exe sdset $ServiceName $defaultSddl 2>$null | Out-Null

# 2. Request clean stop and wait up to 8 seconds
Write-Host "Stopping service $ServiceName ..." -ForegroundColor Cyan
sc.exe stop $ServiceName 2>$null | Out-Null
for ($i = 0; $i -lt 8; $i++) {
    $q = sc.exe query $ServiceName 2>$null
    if ($LASTEXITCODE -ne 0 -or ($q -match "STOPPED")) { break }
    Start-Sleep -Seconds 1
}

# 3. Clean up any leftover service process
$leftover = Get-Process -Name "KidGuard.Service" -ErrorAction SilentlyContinue
if ($leftover) {
    Write-Host "Force closing remaining KidGuard.Service process..." -ForegroundColor Yellow
    $leftover | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
}

# 4. Delete service registration
Write-Host "Deleting service $ServiceName ..." -ForegroundColor Cyan
sc.exe delete $ServiceName 2>$null | Out-Null
$delCode = $LASTEXITCODE
if ($delCode -ne 0 -and $delCode -ne 1060) {
    sc.exe query $ServiceName 2>$null | Out-Null
    if ($LASTEXITCODE -ne 1060) {
        Write-Host "Failed to delete service $ServiceName (code $delCode)." -ForegroundColor Red
        exit $delCode
    }
}

# 5. Remove logon scheduled task if present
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
exit 0
