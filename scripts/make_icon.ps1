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

if (-not ("IconBuilder" -as [type])) {
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

public static class IconBuilder
{
    public static int Build(string srcPath, string dstIcoPath)
    {
        int[] sizes = new[] { 16, 32, 48, 256 };
        var images = new List<byte[]>();

        byte[] raw = File.ReadAllBytes(srcPath);
        using (var srcMs = new MemoryStream(raw))
        using (var srcImg = Image.FromStream(srcMs))
        {
            foreach (int sz in sizes)
            {
                using (var bmp = new Bitmap(sz, sz, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.SmoothingMode = SmoothingMode.HighQuality;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(srcImg, 0, 0, sz, sz);
                    }
                    using (var pngMs = new MemoryStream())
                    {
                        bmp.Save(pngMs, ImageFormat.Png);
                        images.Add(pngMs.ToArray());
                    }
                }
            }
        }

        using (var outMs = new MemoryStream())
        using (var bw = new BinaryWriter(outMs))
        {
            bw.Write((ushort)0);              // Reserved
            bw.Write((ushort)1);              // Type = ICO
            bw.Write((ushort)sizes.Length);   // Image count

            int offset = 6 + (16 * sizes.Length);
            for (int i = 0; i < sizes.Length; i++)
            {
                byte dim = sizes[i] == 256 ? (byte)0 : (byte)sizes[i];
                bw.Write(dim);                // Width
                bw.Write(dim);                // Height
                bw.Write((byte)0);            // ColorCount
                bw.Write((byte)0);            // Reserved
                bw.Write((ushort)1);          // Planes
                bw.Write((ushort)32);         // BitCount
                bw.Write((uint)images[i].Length);
                bw.Write((uint)offset);
                offset += images[i].Length;
            }

            foreach (var imgBytes in images)
            {
                bw.Write(imgBytes, 0, imgBytes.Length);
            }

            bw.Flush();
            byte[] finalBytes = outMs.ToArray();
            File.WriteAllBytes(dstIcoPath, finalBytes);
            return finalBytes.Length;
        }
    }
}
"@
}

$sizeBytes = [IconBuilder]::Build($DestJpg, $DestIco)
Write-Host "Generated valid multi-size Windows icon: $DestIco ($sizeBytes bytes)" -ForegroundColor Green

# Also generate crisp 55x55 BMP for Inno Setup header (replaces default blue CD-box icon)
$DestBmp = Join-Path $AssetsDir "installer_logo.bmp"
$srcBytes = [System.IO.File]::ReadAllBytes($DestJpg)
$ms = New-Object System.IO.MemoryStream(,$srcBytes)
$img = [System.Drawing.Image]::FromStream($ms)
try {
    $bmp = New-Object System.Drawing.Bitmap(55, 55, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.DrawImage($img, 0, 0, 55, 55)
    $g.Dispose()
    $bmp.Save($DestBmp, [System.Drawing.Imaging.ImageFormat]::Bmp)
    $bmp.Dispose()
} finally {
    $img.Dispose()
    $ms.Dispose()
}
