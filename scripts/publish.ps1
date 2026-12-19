<#
.SYNOPSIS
    Build and package KidGuard as a single-folder portable Windows app (CI/CD & GitHub Release ready).
#>
[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$Version = "",
    [switch]$SelfContained,
    [switch]$NoRestore,
    [switch]$Zip
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$DistRoot = Join-Path $RepoRoot "dist"
$PortableDir = Join-Path $DistRoot "KidGuard"

if (Test-Path $PortableDir) {
    Remove-Item -Path $PortableDir -Recurse -Force
}
New-Item -ItemType Directory -Path $PortableDir -Force | Out-Null

$commonArgs = @("-c", $Configuration, "-m:1")
if ($SelfContained) {
    $commonArgs += @("-r", $Runtime, "--self-contained", "true")
}
if ($NoRestore) {
    $commonArgs += "--no-restore"
}

Write-Host "==> Publishing KidGuard.Service into portable folder ($Configuration, SelfContained=$SelfContained)" -ForegroundColor Cyan
dotnet publish (Join-Path $RepoRoot "src\KidGuard.Service\KidGuard.Service.csproj") @commonArgs -o $PortableDir
if ($LASTEXITCODE -ne 0) { throw "KidGuard.Service publish failed." }

Write-Host "==> Publishing KidGuard.Agent into portable folder ($Configuration, SelfContained=$SelfContained)" -ForegroundColor Cyan
dotnet publish (Join-Path $RepoRoot "src\KidGuard.Agent\KidGuard.Agent.csproj") @commonArgs -o $PortableDir
if ($LASTEXITCODE -ne 0) { throw "KidGuard.Agent publish failed." }

# Include portable template config, helper scripts, and README (never include user secrets or data)
Copy-Item -Path (Join-Path $RepoRoot "config\appsettings.example.json") -Destination (Join-Path $PortableDir "config.example.json") -Force
Copy-Item -Path (Join-Path $RepoRoot "README.md") -Destination (Join-Path $PortableDir "README.md") -Force

$scriptsOut = Join-Path $PortableDir "scripts"
New-Item -ItemType Directory -Path $scriptsOut -Force | Out-Null
foreach ($s in @("install-service.ps1", "uninstall-service.ps1", "status.ps1")) {
    Copy-Item -Path (Join-Path $RepoRoot "scripts\$s") -Destination (Join-Path $scriptsOut $s) -Force
}

Write-Host "==> Portable folder ready: $PortableDir" -ForegroundColor Green

if ($Zip) {
    $zipName = if ([string]::IsNullOrWhiteSpace($Version)) {
        "KidGuard-$Runtime.zip"
    } else {
        "KidGuard-$Version-$Runtime.zip"
    }
    $zipPath = Join-Path $DistRoot $zipName
    if (Test-Path $zipPath) {
        Remove-Item -Path $zipPath -Force
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $PortableDir,
        $zipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $true)
    Write-Host "==> Portable ZIP ready: $zipPath" -ForegroundColor Green
}
