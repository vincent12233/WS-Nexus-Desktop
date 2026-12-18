#requires -Version 7.4
# Render the same native-resolution logo for the executable, setup and Windows notifications.
Add-Type -AssemblyName System.Drawing
$root = Split-Path -Parent $PSScriptRoot
$mark = Get-Content "$root/next/ui/brand.jsx" -Raw
$paths = [regex]::Matches($mark, '<path fill="([^"]+)" d="([^"]+)"/>')
if ($paths.Count -ne 3) { throw 'Unexpected brand markup' }
$frames = [ordered]@{}
foreach ($size in 16,20,24,28,32,40,48,64,96,128,256) {
    $bitmap = [Drawing.Bitmap]::new($size,$size)
    $g = [Drawing.Graphics]::FromImage($bitmap)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'Half'
    $g.ScaleTransform($size/40, $size/40)
    $tile = [Drawing.Drawing2D.GraphicsPath]::new()
    $tile.AddArc(0,0,18,18,180,90)
    $tile.AddArc(22,0,18,18,270,90)
    $tile.AddArc(22,22,18,18,0,90)
    $tile.AddArc(0,22,18,18,90,90)
    $tile.CloseFigure()
    $navy = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#20294d'))
    $g.FillPath($navy,$tile)
    $g.TranslateTransform(4,8)
    foreach ($path in $paths) {
        $paint = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml($path.Groups[1].Value))
        $d = $path.Groups[2].Value
        if ($d -notmatch '^M(\d+) (\d+) (\d+) (\d+)H(\d+)L(\d+) (\d+)Z$') { throw "Unsupported stripe $d" }
        $points = [Drawing.PointF[]]@(
            [Drawing.PointF]::new($Matches[1],$Matches[2])
            [Drawing.PointF]::new($Matches[3],$Matches[4])
            [Drawing.PointF]::new($Matches[5],$Matches[4])
            [Drawing.PointF]::new($Matches[6],$Matches[7])
        )
        $g.FillPolygon($paint,$points)
        $paint.Dispose()
    }
    $stream = [IO.MemoryStream]::new()
    $bitmap.Save($stream,[Drawing.Imaging.ImageFormat]::Png)
    $frames.Add($size,$stream.ToArray())
    if ($size -eq 128) { [IO.File]::WriteAllBytes("$root/Assets/NotificationLogo.png",$stream.ToArray()) }
    $stream.Dispose(); $navy.Dispose(); $tile.Dispose(); $g.Dispose(); $bitmap.Dispose()
}
$writer = [IO.BinaryWriter]::new([IO.File]::Create("$root/Assets/WSNexus.ico"))
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($entry in $frames.GetEnumerator()) {
        $side = [byte]($entry.Key % 256)
        $writer.Write($side); $writer.Write($side); $writer.Write([uint16]0)
        $writer.Write([uint16]1); $writer.Write([uint16]32)
        $writer.Write([int]$entry.Value.Length); $writer.Write([int]$offset)
        $offset += $entry.Value.Length
    }
    foreach ($bytes in $frames.Values) { $writer.Write([byte[]]$bytes) }
} finally { $writer.Dispose() }
