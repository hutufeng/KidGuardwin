<#
.SYNOPSIS
    Register KidGuard portable directory as a Windows Service in-place (requires Administrator).
#>
[CmdletBinding()]
param(
    [string]$ServiceName = "KidGuardService",
    [string]$AppDir = "",
    [string]$ServiceExePath = "",
    [switch]$HardenDacl,
    [switch]$StartNow
)

$ErrorActionPreference = "Stop"

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    throw "Please run this script as Administrator."
}

$RepoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($AppDir)) {
    if (Test-Path (Join-Path $RepoRoot "KidGuard.Service.exe")) {
        $AppDir = $RepoRoot
    } elseif (Test-Path (Join-Path $RepoRoot "dist\KidGuard\KidGuard.Service.exe")) {
        $AppDir = Join-Path $RepoRoot "dist\KidGuard"
    } else {
        $AppDir = $RepoRoot
    }
}

if ([string]::IsNullOrWhiteSpace($ServiceExePath)) {
    $ServiceExePath = Join-Path $AppDir "KidGuard.Service.exe"
}

if (-not (Test-Path $ServiceExePath)) {
    throw "KidGuard.Service.exe not found: $ServiceExePath"
}

# Ensure portable data directory and default config inside software folder
New-Item -ItemType Directory -Path (Join-Path $AppDir "data") -Force | Out-Null

$ConfigPath = Join-Path $AppDir "config.json"
if (-not (Test-Path $ConfigPath)) {
    $exampleCandidates = @(
        (Join-Path $AppDir "config.example.json"),
        (Join-Path $AppDir "config\appsettings.example.json"),
        (Join-Path $RepoRoot "config\appsettings.example.json")
    )
    foreach ($candidate in $exampleCandidates) {
        if (Test-Path $candidate) {
            Copy-Item -Path $candidate -Destination $ConfigPath -Force
            Write-Host "Created default config: $ConfigPath" -ForegroundColor Yellow
            break
        }
    }
}

# Default Administrators full control SDDL (no SACL required)
$defaultSddl = "D:(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;AU)"
# Hardened SDDL: keeps WRITE_DAC (WD) on Administrators so maintenance/uninstall never permanently locks out,
# while removing STOP (WP), DELETE (SD), and CHANGE_CONFIG (DC) from routine Task Manager actions.
$hardenedSddl = "D:(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;SY)(A;;CCLCSWRPLORCWD;;;BA)(A;;CCLCSWLOCRRC;;;AU)"

sc.exe query $ServiceName 2>$null | Out-Null
$serviceExists = ($LASTEXITCODE -eq 0)
if ($serviceExists) {
    # Disable auto-restart first so stopping does not trigger SCM restart loop
    sc.exe failure $ServiceName reset= 0 actions= "" 2>$null | Out-Null
    sc.exe sdset $ServiceName $defaultSddl 2>$null | Out-Null
    sc.exe stop $ServiceName 2>$null | Out-Null
    for ($i = 0; $i -lt 8; $i++) {
        $q = sc.exe query $ServiceName 2>$null
        if ($LASTEXITCODE -ne 0 -or ($q -match "STOPPED")) { break }
        Start-Sleep -Seconds 1
    }
    Get-Process -Name "KidGuard.Service" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    sc.exe config $ServiceName binPath= "`"$ServiceExePath`"" start= auto | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to update service $ServiceName (code $LASTEXITCODE). If previously locked by an older version SDDL, please uninstall or reset permissions first."
    }
} else {
    sc.exe create $ServiceName binPath= "`"$ServiceExePath`"" start= auto DisplayName= "KidGuard PC Guard Service" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Failed to create service $ServiceName (code $LASTEXITCODE)." }
}

# Crash recovery: restart after 30s / 60s / 60s, reset counter daily
sc.exe failure $ServiceName reset= 86400 actions= restart/30000/restart/60000/restart/60000 | Out-Null
sc.exe failureflag $ServiceName 1 | Out-Null

if ($HardenDacl) {
    sc.exe sdset $ServiceName $hardenedSddl 2>$null | Out-Null
    if ($LASTEXITCODE -eq 0) {
        Write-Host "Applied DACL hardening to $ServiceName." -ForegroundColor Green
    } else {
        Write-Warning "Skipping DACL hardening (code $LASTEXITCODE). Service still works normally."
    }
}

if ($StartNow) {
    sc.exe start $ServiceName | Out-Null
    Start-Sleep -Seconds 1
}

# Register logon scheduled task as reliable backup for interactive desktop launch
$AgentExePath = Join-Path $AppDir "KidGuard.Agent.exe"
$TaskName = "KidGuardAgentLogon"
if (Test-Path $AgentExePath) {
    try {
        $action = New-ScheduledTaskAction -Execute $AgentExePath -WorkingDirectory $AppDir
        $trigger = New-ScheduledTaskTrigger -AtLogOn
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Seconds 0)
        Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings -Force | Out-Null
        Write-Host "Registered logon task: $TaskName -> $AgentExePath" -ForegroundColor Green
    } catch {
        Write-Warning "Failed to register logon task $TaskName : $($_.Exception.Message)"
    }
}

Write-Host "KidGuard portable service ready: $ServiceName -> $ServiceExePath" -ForegroundColor Green
exit 0
