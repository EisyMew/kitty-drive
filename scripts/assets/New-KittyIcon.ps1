# Original cloud kitten mark. No additional font or downloaded assets required.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$target = (Resolve-Path (Join-Path $PSScriptRoot '..\..\KittyDrive.WinUI\Assets')).Path
function New-KittyFrame([int]$Size) {
    $image = [System.Drawing.Bitmap]::new($Size, $Size)
    $g = [System.Drawing.Graphics]::FromImage($image)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.ScaleTransform($Size / 256, $Size / 256)
    $rounded = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $rounded.AddArc(5,5,116,116,180,90)
    $rounded.AddArc(135,5,116,116,270,90)
    $rounded.AddArc(135,135,116,116,0,90)
    $rounded.AddArc(5,135,116,116,90,90)
    $rounded.CloseFigure()
    $blue = [System.Drawing.Drawing2D.LinearGradientBrush]::new([Drawing.Rectangle]::new(0,0,256,256),
        [Drawing.Color]::FromArgb(33,182,245),[Drawing.Color]::FromArgb(65,67,211),65.0)
    $g.FillPath($blue,$rounded)
    $head = [Drawing.Drawing2D.GraphicsPath]::new()
    $head.AddBezier(72,192,24,192,21,123,61,114)
    $head.AddBezier(61,114,60,89,60,52,71,52)
    $head.AddBezier(71,52,81,52,99,68,110,78)
    $head.AddBezier(110,78,122,75,134,75,146,78)
    $head.AddBezier(146,78,157,68,175,52,185,52)
    $head.AddBezier(185,52,196,52,196,89,195,114)
    $head.AddBezier(195,114,235,123,232,192,184,192)
    $head.CloseFigure()
    $g.FillPath([Drawing.Brushes]::White,$head)
    $pen = [Drawing.Pen]::new([Drawing.Color]::FromArgb(44,107,222),10)
    $pen.StartCap = 'Round'
    $pen.EndCap = 'Round'
    $g.DrawBezier($pen,81,135,86,122,97,122,102,135)
    $g.DrawBezier($pen,154,135,159,122,170,122,175,135)
    if ($Size -ge 24) {
        $pen.Width = 7
        $g.DrawBezier($pen,111,150,115,157,124,157,128,150)
        $g.DrawBezier($pen,128,150,132,157,141,157,145,150)
    }
    $memory = [IO.MemoryStream]::new()
    $image.Save($memory, [Drawing.Imaging.ImageFormat]::Png)
    $result = $memory.ToArray()
    foreach($item in @($g,$image,$memory,$pen,$blue,$head,$rounded)){ $item.Dispose() }
    return ,$result
}
$sizes = @(16,20,24,32,40,48,64,96,128,256)
$stream = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($stream)
$writer.Write([UInt16]0)
$writer.Write([UInt16]1)
$writer.Write([UInt16]$sizes.Count)
$offset = 6 + $sizes.Count * 16
$frames = [Collections.Generic.List[byte[]]]::new()
foreach ($n in $sizes) {
    $png = New-KittyFrame $n
    $writer.Write([byte]($n % 256))
    $writer.Write([byte]($n % 256))
    $writer.Write([UInt16]0)
    $writer.Write([UInt16]1)
    $writer.Write([UInt16]32)
    $writer.Write([UInt32]$png.Length)
    $writer.Write([UInt32]$offset)
    $offset += $png.Length
    $frames.Add($png)
    if ($n -eq 256) { [IO.File]::WriteAllBytes((Join-Path $target 'Kitty.png'),$png) }
}
foreach($frame in $frames){$writer.Write($frame)}
[IO.File]::WriteAllBytes((Join-Path $target 'Kitty.ico'),$stream.ToArray())
$writer.Dispose()
$stream.Dispose()
