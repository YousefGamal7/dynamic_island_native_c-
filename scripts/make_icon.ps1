$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $PSScriptRoot
$AssetsDir = Join-Path $ProjectRoot "Assets"
New-Item -ItemType Directory -Force -Path $AssetsDir | Out-Null

$SrcJpg = "C:\Users\youse\.gemini\antigravity\brain\df996ca3-f560-4f5f-a90d-4b2f4e44f2ec\dynamic_notch_icon_1796162441754.jpg"
$DestJpg = Join-Path $AssetsDir "app_icon.jpg"
$DestIco = Join-Path $AssetsDir "app_icon.ico"

if (Test-Path $SrcJpg) {
    Copy-Item -Path $SrcJpg -Destination $DestJpg -Force
}

if (-not (Test-Path $DestJpg)) {
    Write-Host "Source icon not found at $DestJpg" -ForegroundColor Yellow
    exit 1
}

Add-Type -AssemblyName System.Drawing
$srcBytes = [System.IO.File]::ReadAllBytes($DestJpg)
$srcStream = New-Object System.IO.MemoryStream(,$srcBytes)
$srcImg = [System.Drawing.Image]::FromStream($srcStream)
try {
    $sizes = @(16, 32, 48, 256)
    $pngList = New-Object System.Collections.Generic.List[byte[]]

    foreach ($sz in $sizes) {
        $bmp = New-Object System.Drawing.Bitmap($sz, $sz)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.DrawImage($srcImg, 0, 0, $sz, $sz)
        $g.Dispose()

        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        $pngList.Add($ms.ToArray())
        $ms.Dispose()
    }

    $outMs = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter($outMs)
    $bw.Write([UInt16]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]$sizes.Count)

    $offset = 6 + (16 * $sizes.Count)
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $sz = $sizes[$i]
        $bytes = $pngList[$i]
        $bw.Write([byte](if ($sz -eq 256) { 0 } else { $sz }))
        $bw.Write([byte](if ($sz -eq 256) { 0 } else { $sz }))
        $bw.Write([byte]0)
        $bw.Write([byte]0)
        $bw.Write([UInt16]1)
        $bw.Write([UInt16]32)
        $bw.Write([UInt32]$bytes.Length)
        $bw.Write([UInt32]$offset)
        $offset += $bytes.Length
    }
    foreach ($bytes in $pngList) {
        $bw.Write($bytes)
    }
    $bw.Flush()
    [System.IO.File]::WriteAllBytes($DestIco, $outMs.ToArray())
    $bw.Dispose()
    $outMs.Dispose()
    Write-Host "Generated multi-size Windows icon: $DestIco" -ForegroundColor Green
}
finally {
    $srcImg.Dispose()
    $srcStream.Dispose()
}
