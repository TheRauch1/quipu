<#
.SYNOPSIS
  Regenerates src\Quipu\quipu.ico, the icon embedded in Quipu.exe (Explorer, Start menu, taskbar).
  Draws the same badge as the tray icon (TrayContext.DrawBitmap): a rounded violet-to-orange square with a white "Q".
  Small sizes are stored as classic 32-bit DIBs, which every part of the Windows shell renders;
  only the 256 px entry is PNG-compressed.

.EXAMPLE
  .\tools\make-icon.ps1
#>
param([string]$Out = (Join-Path $PSScriptRoot "..\src\Quipu\quipu.ico"))
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

function New-Badge([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.ScaleTransform($size / 32.0, $size / 32.0)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAlias
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $r = 9
    $path.AddArc(0, 0, $r * 2, $r * 2, 180, 90)
    $path.AddArc(31 - $r * 2, 0, $r * 2, $r * 2, 270, 90)
    $path.AddArc(31 - $r * 2, 31 - $r * 2, $r * 2, $r * 2, 0, 90)
    $path.AddArc(0, 31 - $r * 2, $r * 2, $r * 2, 90, 90)
    $path.CloseFigure()
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.Rectangle 0, 0, 32, 32),
        ([System.Drawing.Color]::FromArgb(124, 92, 255)), ([System.Drawing.Color]::FromArgb(255, 122, 89)), 45.0
    $g.FillPath($brush, $path)
    $font = New-Object System.Drawing.Font "Segoe UI", 17, ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
    $text = $g.MeasureString("Q", $font)
    $g.DrawString("Q", $font, [System.Drawing.Brushes]::White, [single]((32 - $text.Width) / 2 + 1), [single]((32 - $text.Height) / 2))
    $font.Dispose(); $brush.Dispose(); $path.Dispose(); $g.Dispose()
    return $bmp
}

# one icon directory entry's image data: 32-bit DIB (BGRA, bottom-up) + empty AND mask, or PNG for 256 px
function Get-Entry([int]$size) {
    $bmp = New-Badge $size
    try {
        $ms = New-Object System.IO.MemoryStream
        if ($size -ge 256) {
            $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
            return , $ms.ToArray()
        }
        $rect = New-Object System.Drawing.Rectangle 0, 0, $size, $size
        $data = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $stride = $data.Stride
        $pixels = New-Object byte[] ($stride * $size)
        [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $pixels, 0, $pixels.Length)
        $bmp.UnlockBits($data)

        $maskRow = [int]([math]::Ceiling($size / 32.0) * 4)
        $w = New-Object System.IO.BinaryWriter $ms
        $w.Write([int]40); $w.Write([int]$size); $w.Write([int]($size * 2))      # BITMAPINFOHEADER, height counts XOR + AND
        $w.Write([int16]1); $w.Write([int16]32); $w.Write([int]0)
        $w.Write([int]($size * $size * 4 + $maskRow * $size)); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0)
        for ($y = $size - 1; $y -ge 0; $y--) { $w.Write($pixels, $y * $stride, $size * 4) }
        $w.Write((New-Object byte[] ($maskRow * $size)))
        $w.Flush()
        return , $ms.ToArray()
    }
    finally { $bmp.Dispose() }
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$entries = foreach ($s in $sizes) { , (Get-Entry $s) }

$ico = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $ico
$w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([int16]1); $w.Write([int16]32)
    $w.Write([int]$entries[$i].Length); $w.Write([int]$offset)
    $offset += $entries[$i].Length
}
foreach ($e in $entries) { $w.Write($e) }
$w.Flush()
[IO.File]::WriteAllBytes([IO.Path]::GetFullPath($Out), $ico.ToArray())
Write-Host ("Wrote {0} ({1:N0} bytes, {2} sizes)" -f [IO.Path]::GetFullPath($Out), $ico.Length, $sizes.Count)
