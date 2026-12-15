$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$sizes = @(16, 20, 24, 32, 48)
$images = @()
foreach ($size in $sizes) {
    # Four-times supersampling keeps the small check legible without external artwork.
    $scale = 4
    $extent = $size * $scale
    $large = New-Object System.Drawing.Bitmap($extent, $extent)
    $graphics = [System.Drawing.Graphics]::FromImage($large)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $brush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(47, 125, 70))
    $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, [single]($extent * 0.11))
    $small = $null
    $smallGraphics = $null
    $stream = New-Object System.IO.MemoryStream
    try {
        $graphics.Clear([System.Drawing.Color]::Transparent)
        $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $inset = [single]($extent * 0.055)
        $diameter = [single]($extent * 0.38)
        $right = [single]($extent - $inset - $diameter)
        $path.AddArc($inset, $inset, $diameter, $diameter, 180, 90)
        $path.AddArc($right, $inset, $diameter, $diameter, 270, 90)
        $path.AddArc($right, $right, $diameter, $diameter, 0, 90)
        $path.AddArc($inset, $right, $diameter, $diameter, 90, 90)
        $path.CloseFigure()
        $graphics.FillPath($brush, $path)
        $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
        $points = [System.Drawing.PointF[]]@(
            (New-Object System.Drawing.PointF([single]($extent * 0.26), [single]($extent * 0.51))),
            (New-Object System.Drawing.PointF([single]($extent * 0.43), [single]($extent * 0.68))),
            (New-Object System.Drawing.PointF([single]($extent * 0.75), [single]($extent * 0.33)))
        )
        $graphics.DrawLines($pen, $points)
        $small = New-Object System.Drawing.Bitmap($size, $size)
        $smallGraphics = [System.Drawing.Graphics]::FromImage($small)
        $smallGraphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $smallGraphics.DrawImage($large, 0, 0, $size, $size)
        $small.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
        $images += ,($stream.ToArray())
    } finally {
        if ($null -ne $smallGraphics) { $smallGraphics.Dispose() }
        if ($null -ne $small) { $small.Dispose() }
        $stream.Dispose(); $pen.Dispose(); $brush.Dispose(); $path.Dispose(); $graphics.Dispose(); $large.Dispose()
    }
}
$destination = Join-Path (Split-Path $PSScriptRoot -Parent) 'assets\AiKeypad.ico'
$file = [System.IO.File]::Create($destination)
$writer = New-Object System.IO.BinaryWriter($file)
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($index = 0; $index -lt $sizes.Count; $index++) {
        $writer.Write([byte]$sizes[$index]); $writer.Write([byte]$sizes[$index])
        $writer.Write([byte]0); $writer.Write([byte]0)
        $writer.Write([uint16]1); $writer.Write([uint16]32)
        $writer.Write([uint32]$images[$index].Length); $writer.Write([uint32]$offset)
        $offset += $images[$index].Length
    }
    foreach ($image in $images) { $writer.Write([byte[]]$image) }
} finally { $writer.Dispose(); $file.Dispose() }
Write-Output ('Generated own multi-size icon: ' + $destination)
