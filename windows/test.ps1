#Requires -Version 5.1
$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent $ScriptDir
$DistDir = Join-Path $RepoRoot 'dist'
New-Item -ItemType Directory -Force -Path $DistDir | Out-Null

$Csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$TestExe = Join-Path $DistDir 'gemini-approve-tests.exe'

$WpfRefDir = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF'
$UiaClient = Join-Path $WpfRefDir 'UIAutomationClient.dll'
$UiaTypes = Join-Path $WpfRefDir 'UIAutomationTypes.dll'
$WinBase = Join-Path $WpfRefDir 'WindowsBase.dll'

$Sources = @(
    (Join-Path $ScriptDir 'InterfaceModel.cs'),
    (Join-Path $ScriptDir 'ApprovalMachine.cs'),
    (Join-Path $ScriptDir 'UiaSession.cs'),
    (Join-Path $ScriptDir 'Tests.cs')
)

& $Csc '/nologo' '/optimize+' '/utf8output' '/codepage:65001' '/platform:x64' "/r:$UiaClient" "/r:$UiaTypes" "/r:$WinBase" '/r:System.Drawing.dll' '/target:exe' "/out:$TestExe" @Sources
if ($LASTEXITCODE -ne 0) { throw "Failed to compile tests (exit=$LASTEXITCODE)" }

& $TestExe
if ($LASTEXITCODE -ne 0) { throw "Tests failed (exit=$LASTEXITCODE)" }
Remove-Item -Force $TestExe -ErrorAction SilentlyContinue
