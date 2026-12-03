$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$fw = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
$csc = Join-Path $fw "csc.exe"
$distDir = Join-Path $root "dist"
$assetsDir = Join-Path $root "assets"
$icoPath = Join-Path $assetsDir "app.ico"
$outExe = Join-Path $distDir "DeskBox.exe"

if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

New-Item -ItemType Directory -Force -Path $distDir | Out-Null
New-Item -ItemType Directory -Force -Path $assetsDir | Out-Null

# Generate crisp multi-resolution Scheme-A "Bento Aurora" application icon (256, 64, 48, 32, 16px PNG-in-ICO)
Add-Type -AssemblyName System.Drawing

function New-RoundedRectPathF([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $d = [Math]::Min($r * 2.0, [Math]::Min($w, $h))
    $gp = New-Object System.Drawing.Drawing2D.GraphicsPath
    $gp.AddArc($x, $y, $d, $d, 180, 90)
    $gp.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $gp.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $gp.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $gp.CloseFigure()
    return $gp
}

function Render-DeskBoxIconBitmap([int]$size) {
    # Render at 512x512 master resolution then downsample with HighQualityBicubic for razor-sharp edges at every size
    $masterSize = 512
    $master = New-Object System.Drawing.Bitmap $masterSize, $masterSize, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($master)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    # Pure white soft-rounded squircle base with subtle icy hairline rim
    $pad = 18.0
    $boxW = $masterSize - $pad * 2.0
    $squircle = New-RoundedRectPathF $pad $pad $boxW $boxW ($boxW * 0.24)
    $whiteBr = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.RectangleF($pad, $pad, $boxW, $boxW)),
        [System.Drawing.Color]::FromArgb(255, 255, 255, 255),
        [System.Drawing.Color]::FromArgb(255, 244, 248, 255),
        45.0)
    $rimPen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(215, 210, 224, 242), 5.0)
    $g.FillPath($whiteBr, $squircle)
    $g.DrawPath($rimPen, $squircle)
    $whiteBr.Dispose()
    $rimPen.Dispose()
    $squircle.Dispose()

    # Inner normalized [0..100] Bento coordinate transform (centered 68% area)
    $innerSize = $masterSize * 0.68
    $ox = ($masterSize - $innerSize) / 2.0
    $oy = ($masterSize - $innerSize) / 2.0
    $sc = $innerSize / 100.0

    $tiles = @(
        @(8,  10, 54, 38, 12, '#2563EB', '#38BDF8'),  # Top-Left Main Box
        @(68, 10, 26, 54, 12, '#38BDF8', '#2DD4BF'),  # Top-Right Sticky Note
        @(8,  56, 24, 34, 11, '#4F46E5', '#A855F7'),  # Bottom-Left Tile
        @(38, 56, 24, 34, 11, '#06B6D4', '#818CF8'),  # Bottom-Mid Tile
        @(68, 70, 26, 20, 10, '#8B5CF6', '#EC4899')   # Bottom-Right Accent Pill
    )

    foreach ($t in $tiles) {
        $tx = [float]($ox + $t[0] * $sc)
        $ty = [float]($oy + $t[1] * $sc)
        $tw = [float]($t[2] * $sc)
        $th = [float]($t[3] * $sc)
        $tr = [float]($t[4] * $sc)
        $c1 = [System.Drawing.ColorTranslator]::FromHtml($t[5])
        $c2 = [System.Drawing.ColorTranslator]::FromHtml($t[6])
        $gp = New-RoundedRectPathF $tx $ty $tw $th $tr
        $br = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
            (New-Object System.Drawing.RectangleF($tx, $ty, $tw, $th)), $c1, $c2, 45.0)
        $g.FillPath($br, $gp)
        $br.Dispose()
        $gp.Dispose()
    }
    $g.Dispose()

    if ($size -eq $masterSize) { return $master }

    $outBmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $og = [System.Drawing.Graphics]::FromImage($outBmp)
    $og.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $og.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $og.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $og.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
    $og.Clear([System.Drawing.Color]::Transparent)
    $og.DrawImage($master, 0, 0, $size, $size)
    $og.Dispose()
    $master.Dispose()
    return $outBmp
}

# Save 512px PNG master for promos/docs
$master512 = Render-DeskBoxIconBitmap 512
$master512.Save((Join-Path $assetsDir "app_icon_512.png"), [System.Drawing.Imaging.ImageFormat]::Png)
$master512.Dispose()

# Build multi-resolution PNG-in-ICO (256, 64, 48, 32, 16)
$iconSizes = @(256, 64, 48, 32, 16)
$pngBlobs = @()
foreach ($sz in $iconSizes) {
    $bmp = Render-DeskBoxIconBitmap $sz
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngBlobs += ,($ms.ToArray())
    $ms.Dispose()
    $bmp.Dispose()
}

$fs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0)                 # Reserved
$bw.Write([UInt16]1)                 # Type: ICO
$bw.Write([UInt16]$iconSizes.Count)  # Image count

$offset = [UInt32](6 + 16 * $iconSizes.Count)
for ($i = 0; $i -lt $iconSizes.Count; $i++) {
    $sz = $iconSizes[$i]
    $dimByte = if ($sz -ge 256) { [byte]0 } else { [byte]$sz }
    $blob = $pngBlobs[$i]
    $bw.Write($dimByte)              # Width (0 = 256)
    $bw.Write($dimByte)              # Height (0 = 256)
    $bw.Write([byte]0)               # Colors
    $bw.Write([byte]0)               # Reserved
    $bw.Write([UInt16]1)             # Planes
    $bw.Write([UInt16]32)            # BitCount
    $bw.Write([UInt32]$blob.Length)  # SizeInBytes
    $bw.Write([UInt32]$offset)       # ImageOffset
    $offset += [UInt32]$blob.Length
}
foreach ($blob in $pngBlobs) {
    $bw.Write($blob)
}
$bw.Close()
$fs.Close()

$srcFiles = Get-ChildItem (Join-Path $root "src") -Filter "*.cs" | ForEach-Object { $_.FullName }

$refs = @(
    "$fw\System.dll",
    "$fw\System.Core.dll",
    "$fw\System.Drawing.dll",
    "$fw\System.Windows.Forms.dll",
    "$fw\System.Xaml.dll",
    "$fw\System.Web.Extensions.dll",
    "$fw\WPF\PresentationCore.dll",
    "$fw\WPF\PresentationFramework.dll",
    "$fw\WPF\WindowsBase.dll"
)

$argsList = @(
    "/nologo",
    "/target:winexe",
    "/platform:x64",
    "/optimize+",
    "/utf8output",
    "/win32manifest:`"$(Join-Path $root 'app.manifest')`"",
    "/win32icon:`"$icoPath`"",
    "/out:`"$outExe`""
)
foreach ($r in $refs) {
    $argsList += "/reference:`"$r`""
}
foreach ($s in $srcFiles) {
    $argsList += "`"$s`""
}

Write-Host "Compiling DeskBox.exe..."
& $csc @argsList
if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

$fi = Get-Item $outExe
$hash = (Get-FileHash $outExe -Algorithm SHA256).Hash
Write-Host "Build succeeded!"
Write-Host "Output: $($fi.FullName)"
Write-Host "Size:   $([Math]::Round($fi.Length / 1KB, 1)) KB"
Write-Host "SHA256: $hash"

# Also compile universal AMD + Intel DeskBoxSensor.exe (embeds verified AMDFamily17.bin + IntelMSR.bin)
$sensorSrc = Join-Path $root "src_sensor\DeskBoxSensor.cs"
$amdBin = Join-Path $assetsDir "AMDFamily17.bin"
$intelBin = Join-Path $assetsDir "IntelMSR.bin"
$outSensor = Join-Path $distDir "DeskBoxSensor.exe"
if ((Test-Path $sensorSrc) -and (Test-Path $amdBin)) {
    Write-Host "Compiling DeskBoxSensor.exe..."
    $sensorArgs = @(
        "/nologo",
        "/target:winexe",
        "/platform:x64",
        "/optimize+",
        "/utf8output",
        "/resource:$amdBin,AMDFamily17.bin"
    )
    if (Test-Path $intelBin) {
        $sensorArgs += "/resource:$intelBin,IntelMSR.bin"
    }
    $sensorArgs += @(
        "/reference:$fw\System.dll",
        "/reference:$fw\System.Core.dll",
        "/reference:$fw\System.ServiceProcess.dll",
        "/out:$outSensor",
        "$sensorSrc"
    )
    & $csc @sensorArgs
    if ($LASTEXITCODE -ne 0) {
        throw "DeskBoxSensor compilation failed with exit code $LASTEXITCODE"
    }
    $sfi = Get-Item $outSensor
    Write-Host "Sensor: $($sfi.FullName) ($([Math]::Round($sfi.Length / 1KB, 1)) KB)"
}
