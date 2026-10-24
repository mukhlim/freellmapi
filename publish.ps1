<#
.SYNOPSIS
Stops the published launcher, publishes to dist, and opens the new build.
.EXAMPLE
.\launcher\publish.ps1
.EXAMPLE
.\launcher\publish.ps1 -NoRun
#>
#requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$NoRun
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$launcherRoot = $PSScriptRoot
$projectFile = Join-Path $launcherRoot 'FreeLLMAPI.Launcher.csproj'
$distDirectory = Join-Path $launcherRoot 'dist'
$launcherExe = Join-Path $distDirectory 'FreeLLMAPI.Launcher.exe'

# Match the full executable path before stopping anything; the service is a separate process.
$runningLaunchers = @(Get-CimInstance Win32_Process -Filter "Name = 'FreeLLMAPI.Launcher.exe'" |
    Where-Object { [string]::Equals($_.ExecutablePath, $launcherExe, [StringComparison]::OrdinalIgnoreCase) })

if ($runningLaunchers.Count -gt 0) {
    Write-Host 'Meminta launcher keluar agar data WebView2 tersimpan...'
    try {
        $exitRequest = [System.Threading.EventWaitHandle]::OpenExisting('Local\FreeLLMAPI.Launcher.Exit')
        try { [void]$exitRequest.Set() }
        finally { $exitRequest.Dispose() }
    }
    catch [System.Threading.WaitHandleCannotBeOpenedException] {
        Write-Host 'Launcher belum siap menerima permintaan keluar.'
    }

    foreach ($launcher in $runningLaunchers) {
        $runningProcess = Get-Process -Id $launcher.ProcessId -ErrorAction SilentlyContinue
        if ($null -eq $runningProcess) { continue }
        try {
            if (-not [string]::Equals($runningProcess.Path, $launcherExe, [StringComparison]::OrdinalIgnoreCase)) {
                throw "PID $($launcher.ProcessId) bukan launcher dari dist ini."
            }
            if (-not $runningProcess.WaitForExit(15000)) {
                # Check the path again before forcing this specific PID to exit.
                $runningProcess.Refresh()
                if (-not $runningProcess.HasExited) {
                    if (-not [string]::Equals($runningProcess.Path, $launcherExe, [StringComparison]::OrdinalIgnoreCase)) {
                        throw "Executable PID $($launcher.ProcessId) berubah. Publish dibatalkan."
                    }
                    Write-Host "Menghentikan launcher PID $($launcher.ProcessId)..."
                    Stop-Process -Id $launcher.ProcessId -Force
                    if (-not $runningProcess.WaitForExit(5000)) {
                        throw "Launcher PID $($launcher.ProcessId) belum berhenti."
                    }
                }
            }
        }
        finally { $runningProcess.Dispose() }
    }
}

Push-Location $launcherRoot
try {
    Write-Host "Publish ke $distDirectory..."
    & dotnet publish $projectFile -c Release -o $distDirectory --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "Publish gagal (exit code $LASTEXITCODE). Launcher tidak dijalankan."
    }

    if (-not $NoRun) {
        $started = Start-Process -FilePath $launcherExe -WorkingDirectory $launcherRoot -WindowStyle Normal -PassThru
        Write-Host "Launcher dijalankan, PID $($started.Id)."
    }
}
finally { Pop-Location }
