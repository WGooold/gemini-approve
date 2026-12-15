#Requires -Version 5.1
param(
    [switch]$Prebuilt
)

$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent $ScriptDir
$DistDir = Join-Path $RepoRoot 'dist'
$InstallDir = Join-Path $env:LOCALAPPDATA 'gemini-approve'
$TaskName = 'GeminiApproveAgent'

if (-not $Prebuilt) {
    & (Join-Path $ScriptDir 'build.ps1')
}

$CliSrc = Join-Path $DistDir 'gemini-approve.exe'
$DaemonSrc = Join-Path $DistDir 'gemini-approvew.exe'
$CfgSrc = Join-Path $RepoRoot 'config.json'

if (-not (Test-Path $CliSrc) -or -not (Test-Path $DaemonSrc)) {
    throw "Compiled binaries not found. Run windows\build.ps1 first."
}

# Stop existing daemon before replacing executables
Get-Process -Name 'gemini-approvew' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item -Force $CliSrc (Join-Path $InstallDir 'gemini-approve.exe')
Copy-Item -Force $DaemonSrc (Join-Path $InstallDir 'gemini-approvew.exe')

$CfgDst = Join-Path $InstallDir 'config.json'
if (-not (Test-Path $CfgDst)) {
    Copy-Item -Force $CfgSrc $CfgDst
}

$DaemonExe = Join-Path $InstallDir 'gemini-approvew.exe'
$LogFile = Join-Path $InstallDir 'gemini-approve.log'

# Register interactive AtLogOn scheduled task so UI Automation can access Gemini Desktop
$Action = New-ScheduledTaskAction -Execute $DaemonExe -Argument 'observe' -WorkingDirectory $InstallDir
$Trigger = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
$Settings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -StartWhenAvailable `
    -MultipleInstances IgnoreNew `
    -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -RestartCount 999 `
    -RestartInterval (New-TimeSpan -Minutes 1)

$Principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Limited

Register-ScheduledTask `
    -TaskName $TaskName `
    -Action $Action `
    -Trigger $Trigger `
    -Settings $Settings `
    -Principal $Principal `
    -Description 'Gemini Desktop (Windows) auto-approval daemon (WGooold/gemini-approve Windows port)' `
    -Force | Out-Null

Start-ScheduledTask -TaskName $TaskName
Start-Sleep -Seconds 1

$Running = Get-Process -Name 'gemini-approvew' -ErrorAction SilentlyContinue
Write-Host ""
Write-Host "Installed and started startup daemon: $TaskName"
Write-Host "  Install dir: $InstallDir"
Write-Host "  Daemon exe:  $DaemonExe"
Write-Host "  CLI exe:     $(Join-Path $InstallDir 'gemini-approve.exe')"
Write-Host "  Config:      $CfgDst"
Write-Host "  Log file:    $LogFile"
if ($Running) {
    Write-Host "  Status:      Running (PID=$($Running.Id -join ', '))"
} else {
    Write-Host "  Status:      Triggered; check log file to verify"
}
Write-Host ""
Write-Host "Tail logs: Get-Content -Path `"$LogFile`" -Wait -Tail 30"
