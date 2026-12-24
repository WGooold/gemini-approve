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
$Utf8NoBom = New-Object System.Text.UTF8Encoding($false)
if (-not (Test-Path $CfgDst)) {
    Copy-Item -Force $CfgSrc $CfgDst
} else {
    # Backfill new fields and migrate old 3000ms harmonic poll interval on upgrade
    $existingRaw = [System.IO.File]::ReadAllText($CfgDst, [System.Text.Encoding]::UTF8)
    $existingObj = $existingRaw | ConvertFrom-Json
    $defaultObj = ([System.IO.File]::ReadAllText($CfgSrc, [System.Text.Encoding]::UTF8)) | ConvertFrom-Json
    $cfgChanged = $false

    if ($existingObj.intervalMs -eq 3000) {
        $existingObj.intervalMs = $defaultObj.intervalMs
        $cfgChanged = $true
    }
    if ($null -eq $existingObj.PSObject.Properties['followMinRunSeconds']) {
        $existingObj | Add-Member -Force -NotePropertyName 'followMinRunSeconds' -NotePropertyValue $defaultObj.followMinRunSeconds
        $cfgChanged = $true
    }
    $autoProp = $existingObj.PSObject.Properties['autoContinue']
    if ($null -eq $autoProp -or $null -eq $autoProp.Value -or $autoProp.Value -isnot [PSCustomObject]) {
        $existingObj | Add-Member -Force -NotePropertyName 'autoContinue' -NotePropertyValue $defaultObj.autoContinue
        $cfgChanged = $true
    } else {
        if ($null -eq $autoProp.Value.PSObject.Properties['completionConfirmSeconds']) {
            $autoProp.Value | Add-Member -NotePropertyName 'completionConfirmSeconds' -NotePropertyValue $defaultObj.autoContinue.completionConfirmSeconds
            $cfgChanged = $true
        }
        if ($autoProp.Value.checkOnComplete -eq $true -and $existingObj.switchBack -eq $false) {
            $autoProp.Value.checkOnComplete = $false
            $cfgChanged = $true
        }
        if ($null -eq $autoProp.Value.PSObject.Properties['minRunSeconds'] -or [double]$autoProp.Value.minRunSeconds -lt 1800) {
            $autoProp.Value | Add-Member -Force -NotePropertyName 'minRunSeconds' -NotePropertyValue 1800
            $cfgChanged = $true
        }
        if ($null -eq $autoProp.Value.PSObject.Properties['maxMinRunSeconds'] -or [double]$autoProp.Value.maxMinRunSeconds -lt 3600) {
            $autoProp.Value | Add-Member -Force -NotePropertyName 'maxMinRunSeconds' -NotePropertyValue 3600
            $cfgChanged = $true
        }
        if ($null -eq $autoProp.Value.PSObject.Properties['mcpHandles']) {
            $autoProp.Value | Add-Member -Force -NotePropertyName 'mcpHandles' -NotePropertyValue $defaultObj.autoContinue.mcpHandles
            $cfgChanged = $true
        }
        if ($null -eq $autoProp.Value.PSObject.Properties['autoDiscoverMcps']) {
            $autoProp.Value | Add-Member -Force -NotePropertyName 'autoDiscoverMcps' -NotePropertyValue $defaultObj.autoContinue.autoDiscoverMcps
            $cfgChanged = $true
        }
    }

    if ($cfgChanged) {
        $mergedJson = $existingObj | ConvertTo-Json -Depth 10
        [System.IO.File]::WriteAllText($CfgDst, $mergedJson, $Utf8NoBom)
        Write-Host "Upgraded config.json defaults: $CfgDst"
    }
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

try {
    Register-ScheduledTask `
        -TaskName $TaskName `
        -Action $Action `
        -Trigger $Trigger `
        -Settings $Settings `
        -Principal $Principal `
        -Description 'Gemini Desktop (Windows) auto-approval and step-limit auto-continue daemon' `
        -Force -ErrorAction Stop | Out-Null
} catch {
    $existingTask = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    if ($null -eq $existingTask) {
        Write-Warning "Could not register Scheduled Task ($($_.Exception.Message)); launching daemon directly."
    }
}

try {
    Start-ScheduledTask -TaskName $TaskName -ErrorAction Stop
} catch {
    Start-Process -FilePath $DaemonExe -ArgumentList 'observe' -WorkingDirectory $InstallDir
}
Start-Sleep -Seconds 1
$Running = Get-Process -Name 'gemini-approvew' -ErrorAction SilentlyContinue
if (-not $Running) {
    Start-Process -FilePath $DaemonExe -ArgumentList 'observe' -WorkingDirectory $InstallDir
    Start-Sleep -Seconds 1
    $Running = Get-Process -Name 'gemini-approvew' -ErrorAction SilentlyContinue
}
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
