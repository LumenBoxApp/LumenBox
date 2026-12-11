#Requires -Version 5.1
<#
    Creates assets\LumenBox.ico (16-256 px, PNG entries) from assets\logo.png.
    Usage: powershell -ExecutionPolicy Bypass -File tools\Make-Icon.ps1
#>
param(
    [string]$Source = (Join-Path $PSScriptRoot '..\assets\logo.png'),
    [string]$Output = (Join-Path $PSScriptRoot '..\assets\LumenBox.ico')
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$Source = (Resolve-Path $Source).Path
$src = [Drawing.Image]::FromFile($Source)
try {
    $sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
    $pngs = foreach ($s in $sizes) {
        $bmp = New-Object Drawing.Bitmap $s, $s, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [Drawing.Graphics]::FromImage($bmp)
        $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::HighQuality
        $g.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.CompositingQuality = [Drawing.Drawing2D.CompositingQuality]::HighQuality
        $g.Clear([Drawing.Color]::Transparent)
        $g.DrawImage($src, 0, 0, $s, $s)
        $g.Dispose()
        $ms = New-Object IO.MemoryStream
        try {
            $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png)
            , $ms.ToArray()
        } finally {
            $ms.Dispose()
            $bmp.Dispose()
        }
    }
} finally { $src.Dispose() }

# ICO format: header, one 16-byte entry per size and the PNGs after it.
$out = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $out
try {
    $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($k = 0; $k -lt $sizes.Count; $k++) {
        $s = $sizes[$k]; $len = $pngs[$k].Length
        $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s }))); $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
        $w.Write([byte]0); $w.Write([byte]0); $w.Write([uint16]1); $w.Write([uint16]32)
        $w.Write([uint32]$len); $w.Write([uint32]$offset)
        $offset += $len
    }
    foreach ($p in $pngs) { $w.Write($p) }
    $w.Flush()
    [IO.File]::WriteAllBytes($Output, $out.ToArray())
} finally {
    $w.Dispose()
    $out.Dispose()
}
Write-Host "Icon created: $Output ($($sizes -join ', ') px)"
