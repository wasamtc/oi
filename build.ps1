param(
    [switch]$InstallStartMenu
)

$ErrorActionPreference = "Stop"

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpfDir = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$outExe = Join-Path $root "oi.exe"

if (Get-Process -Name "oi" -ErrorAction SilentlyContinue) {
    throw "oi.exe is currently running. Stop oi.exe first (e.g. Stop-Process -Name oi -Force) before rebuilding."
}

function New-RoundedRectPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $d = $r * 2
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-OiIconFile([string]$iconPath) {
    Add-Type -AssemblyName System.Drawing
    $sizes = @(16, 32, 48, 64, 256)
    $pngs = @()
    foreach ($size in $sizes) {
        $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.Clear([System.Drawing.Color]::Transparent)

        $s = $size / 32.0
        $path = New-RoundedRectPath (2.0 * $s) (6.0 * $s) (28.0 * $s) (20.0 * $s) (10.0 * $s)
        $bgBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(248, 20, 24, 34))
        $borderPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(165, 255, 255, 255), [float]([Math]::Max(1.0, 1.4 * $s)))
        $g.FillPath($bgBrush, $path)
        $g.DrawPath($borderPen, $path)

        $green = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 34, 197, 94))
        $cyan = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 56, 189, 248))
        $g.FillEllipse($green, [float](7.5 * $s), [float](12.2 * $s), [float](7.6 * $s), [float](7.6 * $s))
        $g.FillEllipse($cyan, [float](17.0 * $s), [float](12.2 * $s), [float](7.6 * $s), [float](7.6 * $s))

        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $pngs += ,($ms.ToArray())

        $ms.Dispose(); $green.Dispose(); $cyan.Dispose(); $borderPen.Dispose(); $bgBrush.Dispose(); $path.Dispose(); $g.Dispose(); $bmp.Dispose()
    }

    $fs = [System.IO.File]::Open($iconPath, [System.IO.FileMode]::Create)
    $bw = New-Object System.IO.BinaryWriter($fs)
    try {
        $bw.Write([UInt16]0)
        $bw.Write([UInt16]1)
        $bw.Write([UInt16]$sizes.Count)

        $offset = 6 + (16 * $sizes.Count)
        for ($i = 0; $i -lt $sizes.Count; $i++) {
            $sz = $sizes[$i]
            $b = $pngs[$i]
            $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
            $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
            $bw.Write([byte]0)
            $bw.Write([byte]0)
            $bw.Write([UInt16]1)
            $bw.Write([UInt16]32)
            $bw.Write([UInt32]$b.Length)
            $bw.Write([UInt32]$offset)
            $offset += $b.Length
        }
        for ($i = 0; $i -lt $sizes.Count; $i++) {
            $bw.Write($pngs[$i])
        }
    }
    finally {
        $bw.Dispose()
        $fs.Dispose()
    }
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

$tmpIcon = Join-Path $env:TEMP ("oi_build_" + [Guid]::NewGuid().ToString("N") + ".ico")
try {
    New-OiIconFile $tmpIcon
    & $csc /nologo /optimize+ /platform:x64 /target:winexe /utf8output "/win32icon:$tmpIcon" /out:$outExe @refs @sources
    if ($LASTEXITCODE -ne 0) {
        throw "Compilation failed with exit code $LASTEXITCODE"
    }
}
finally {
    if (Test-Path $tmpIcon) { Remove-Item $tmpIcon -Force -ErrorAction SilentlyContinue }
}

Write-Output "Built successfully: $outExe"
Get-Item $outExe | Select-Object Name, Length, LastWriteTime

if ($InstallStartMenu) {
    $startMenuDir = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs"
    $lnkPath = Join-Path $startMenuDir "oi.lnk"
    $wsh = New-Object -ComObject WScript.Shell
    $sc = $wsh.CreateShortcut($lnkPath)
    $sc.TargetPath = $outExe
    $sc.WorkingDirectory = $root
    $sc.IconLocation = "$outExe,0"
    $sc.Description = "oi - Orca Dynamic Island & Status Bar"
    $sc.Save()
    Write-Output "Installed Start Menu shortcut: $lnkPath"
}
