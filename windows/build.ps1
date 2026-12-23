#Requires -Version 5.1
$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent $ScriptDir
$DistDir = Join-Path $RepoRoot 'dist'
New-Item -ItemType Directory -Force -Path $DistDir | Out-Null

$Csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $Csc)) {
    throw "C# compiler not found: $Csc"
}

$WpfRefDir = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF'
$UiaClient = Join-Path $WpfRefDir 'UIAutomationClient.dll'
$UiaTypes = Join-Path $WpfRefDir 'UIAutomationTypes.dll'
$WinBase = Join-Path $WpfRefDir 'WindowsBase.dll'

$Sources = @(
    (Join-Path $ScriptDir 'InterfaceModel.cs'),
    (Join-Path $ScriptDir 'ApprovalMachine.cs'),
    (Join-Path $ScriptDir 'UiaSession.cs'),
    (Join-Path $ScriptDir 'Program.cs')
)

$CommonArgs = @(
    '/nologo',
    '/optimize+',
    '/utf8output',
    '/codepage:65001',
    '/platform:x64',
    "/r:$UiaClient",
    "/r:$UiaTypes",
    "/r:$WinBase",
    '/r:System.Drawing.dll',
    '/r:System.Web.Extensions.dll'
)

$CliOut = Join-Path $DistDir 'gemini-approve.exe'
$DaemonOut = Join-Path $DistDir 'gemini-approvew.exe'

Write-Host "Building CLI -> $CliOut"
& $Csc @CommonArgs '/target:exe' "/out:$CliOut" @Sources
if ($LASTEXITCODE -ne 0) { throw "Failed to build gemini-approve.exe (exit=$LASTEXITCODE)" }

Write-Host "Building windowless daemon -> $DaemonOut"
& $Csc @CommonArgs '/target:winexe' "/out:$DaemonOut" @Sources
if ($LASTEXITCODE -ne 0) { throw "Failed to build gemini-approvew.exe (exit=$LASTEXITCODE)" }

Write-Host "Build succeeded:"
Write-Host "  CLI:    $CliOut"
Write-Host "  Daemon: $DaemonOut"
