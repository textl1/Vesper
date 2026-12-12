# Делает src\Jarvis.App\vesper.ico: тёмный круг + циановые кольца (дизайн из make_icon.py).
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
$out  = Join-Path $root 'src\Jarvis.App\vesper.ico'

function Draw-Icon([int]$size) {
    $bmp = New-Object Drawing.Bitmap $size, $size
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([Drawing.Color]::Transparent)
    $k = $size / 64.0
    $cyan = [Drawing.Color]::FromArgb(255, 39, 199, 255)
    $dark = [Drawing.Color]::FromArgb(255, 12, 18, 30)
    $w1 = [Math]::Max(2, [int](4 * $k))
    $w2 = [Math]::Max(2, [int](3 * $k))
    $g.FillEllipse((New-Object Drawing.SolidBrush $dark), 3*$k, 3*$k, 58*$k, 58*$k)
    $g.DrawEllipse((New-Object Drawing.Pen $cyan, $w1), 3*$k, 3*$k, 58*$k, 58*$k)
    $g.DrawEllipse((New-Object Drawing.Pen $cyan, $w2), 20*$k, 20*$k, 24*$k, 24*$k)
    $g.FillEllipse((New-Object Drawing.SolidBrush $cyan), 27*$k, 27*$k, 10*$k, 10*$k)
    $g.Dispose()
    return $bmp
}

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$images = @()
foreach ($s in $sizes) {
    $bmp = Draw-Icon $s
    $ms = New-Object IO.MemoryStream
    $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    $images += ,@($s, $ms.ToArray())
    $ms.Dispose()
}

$fs = [IO.File]::Create($out)
$bw = New-Object IO.BinaryWriter $fs
$bw.Write([uint16]0)                 # reserved
$bw.Write([uint16]1)                 # type: icon
$bw.Write([uint16]$images.Count)     # count
$offset = 6 + 16 * $images.Count
foreach ($pair in $images) {
    $s = [int]$pair[0]; $bytes = [byte[]]$pair[1]
    if ($s -ge 256) { $bw.Write([byte]0); $bw.Write([byte]0) }
    else { $bw.Write([byte]$s); $bw.Write([byte]$s) }
    $bw.Write([byte]0)                # palette colors
    $bw.Write([byte]0)                # reserved
    $bw.Write([uint16]1)              # planes
    $bw.Write([uint16]32)             # bits per pixel
    $bw.Write([uint32]$bytes.Length)  # size of image data
    $bw.Write([uint32]$offset)        # offset
    $offset += $bytes.Length
}
foreach ($pair in $images) { $bw.Write([byte[]]$pair[1]) }
$bw.Close(); $fs.Close()
Write-Output "vesper.ico готов: $out"
