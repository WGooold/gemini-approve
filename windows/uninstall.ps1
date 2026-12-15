#Requires -Version 5.1
param(
    [switch]$Purge
)

$ErrorActionPreference = 'Stop'

$TaskName = 'GeminiApproveAgent'
$InstallDir = Join-Path $env:LOCALAPPDATA 'gemini-approve'

$Task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
if ($Task) {
    Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
    Write-Host "Removed scheduled task: $TaskName"
} else {
    Write-Host "Scheduled task not found: $TaskName"
}

Get-Process -Name 'gemini-approvew' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Write-Host "Stopped background daemon process."

if ($Purge -and (Test-Path $InstallDir)) {
    Remove-Item -Recurse -Force $InstallDir
    Write-Host "Purged install directory: $InstallDir"
}
