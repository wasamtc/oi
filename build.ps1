$ErrorActionPreference = "Stop"

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpfDir = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$outExe = Join-Path $root "oi.exe"

if (Get-Process -Name "oi" -ErrorAction SilentlyContinue) {
    throw "oi.exe is currently running. Stop oi.exe first (e.g. Stop-Process -Name oi -Force) before rebuilding."
}

$sources = @(
    (Join-Path $root "src\Models.cs"),
    (Join-Path $root "src\Win32Native.cs"),
    (Join-Path $root "src\SoundChime.cs"),
    (Join-Path $root "src\GlobalHotkeyMonitor.cs"),
    (Join-Path $root "src\OrcaUiaNavigator.cs"),
    (Join-Path $root "src\OrcaService.cs"),
    (Join-Path $root "src\TransitionShieldWindow.cs"),
    (Join-Path $root "src\PanelWindow.cs"),
    (Join-Path $root "src\IslandWindow.cs"),
    (Join-Path $root "src\Program.cs")
)

$refs = @(
    "/r:System.dll",
    "/r:System.Core.dll",
    "/r:System.Drawing.dll",
    "/r:System.Windows.Forms.dll",
    "/r:System.Web.Extensions.dll",
    "/r:System.Xaml.dll",
    "/r:$wpfDir\WindowsBase.dll",
    "/r:$wpfDir\PresentationCore.dll",
    "/r:$wpfDir\PresentationFramework.dll",
    "/r:$wpfDir\UIAutomationClient.dll",
    "/r:$wpfDir\UIAutomationTypes.dll"
)

& $csc /nologo /optimize+ /platform:x64 /target:winexe /utf8output /out:$outExe @refs @sources
if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

Write-Output "Built successfully: $outExe"
Get-Item $outExe | Select-Object Name, Length, LastWriteTime
