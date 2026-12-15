param(
    [switch]$Quiet
)

$ErrorActionPreference = "Stop"

if (-not $Quiet) {
    Write-Host "=====================================================" -ForegroundColor Cyan
    Write-Host "  PC Controller - Windows 11 Share Extension Setup   " -ForegroundColor Cyan
    Write-Host "=====================================================" -ForegroundColor Cyan
    Write-Host ""
}

$IsAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $IsAdmin) {
    if (-not $Quiet) {
        Write-Host "Requesting Administrator approval to register Windows 11 Share Target..." -ForegroundColor Yellow
    }
    $extra = if ($Quiet) { " -Quiet" } else { "" }
    $p = Start-Process powershell.exe -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`"$extra" -Verb RunAs -PassThru -Wait
    exit $p.ExitCode
}

$CerPath = Join-Path $PSScriptRoot "PCControllerShare.cer"
$MsixPath = Join-Path $PSScriptRoot "PCControllerShare.msix"

if (-not (Test-Path $CerPath) -or -not (Test-Path $MsixPath)) {
    if (-not $Quiet) {
        Write-Host "ERROR: Missing PCControllerShare.cer or PCControllerShare.msix in $PSScriptRoot" -ForegroundColor Red
        Read-Host "Press Enter to close"
    }
    exit 1
}

try {
    if (-not $Quiet) { Write-Host "[1/3] Importing signing certificate into TrustedPeople..." -ForegroundColor White }
    Import-Certificate -FilePath $CerPath -CertStoreLocation "Cert:\LocalMachine\TrustedPeople" | Out-Null

    if (-not $Quiet) { Write-Host "[2/3] Removing any older PCControllerShare registration..." -ForegroundColor White }
    Get-AppxPackage -Name "Ayoubvvch.PCControllerShare" | Remove-AppxPackage -ErrorAction SilentlyContinue

    if (-not $Quiet) { Write-Host "[3/3] Registering Windows 11 Share Target (PCControllerShare.msix)..." -ForegroundColor White }
    Add-AppxPackage -Path $MsixPath -ForceApplicationShutdown

    if (-not $Quiet) {
        Write-Host ""
        Write-Host "SUCCESS! 'PC Controller' is now registered in Windows 11 Share!" -ForegroundColor Green
        Write-Host "Right-click any file/link/photo -> Share -> PC Controller." -ForegroundColor Gray
        Write-Host ""
        Read-Host "Press Enter to close"
    }
} catch {
    if (-not $Quiet) {
        Write-Host ""
        Write-Host "ERROR: $_" -ForegroundColor Red
        Read-Host "Press Enter to close"
    }
    exit 1
}
