$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
function New-CameraIconBytes([int]$size) {
    $bm = [System.Drawing.Bitmap]::new($size,$size)
    $g = [Drawing.Graphics]::FromImage($bm)
    $g.SmoothingMode = 'AntiAlias'
    $g.ScaleTransform($size/192,$size/192)
    $path = [Drawing.Drawing2D.GraphicsPath]::new()
    $path.AddArc(0,0,90,90,180,90)
    $path.AddArc(101,0,90,90,270,90)
    $path.AddArc(101,101,90,90,0,90)
    $path.AddArc(0,101,90,90,90,90)
    $path.CloseFigure()
    $bg=[Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#204ED4'))
    $g.FillPath($bg,$path)
    $shape=[Drawing.Drawing2D.GraphicsPath]::new()
    $shape.AddArc(29,58,25,25,180,90)
    $shape.AddLine(64,58,75,41)
    $shape.AddLine(117,41,128,58)
    $shape.AddArc(138,58,25,25,270,90)
    $shape.AddArc(138,120,25,25,0,90)
    $shape.AddArc(29,120,25,25,90,90)
    $shape.CloseFigure()
    $pen = [Drawing.Pen]::new([Drawing.Color]::White,10)
    $pen.LineJoin='Round'
    $g.DrawPath($pen,$shape)
    $g.DrawEllipse($pen,69,74,54,54)
    $accent=[Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#70F6CD'))
    $g.FillEllipse($accent,133,71,14,14)
    $m=[IO.MemoryStream]::new()
    $bm.Save($m,[Drawing.Imaging.ImageFormat]::Png)
    $result=$m.ToArray()
    foreach ($obj in @($m,$g,$pen,$path,$shape,$bg,$accent,$bm)) { $obj.Dispose() }
    return ,$result
}
[IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'icon.png'),(New-CameraIconBytes 192))
$ico=[IO.BinaryWriter]::new([IO.File]::Create((Join-Path $PSScriptRoot 'app.ico')))
$sizes = 16,24,32,48,64,128,256
$ico.Write([int16]0); $ico.Write([int16]1); $ico.Write([int16]$sizes.Length)
$offset=6+16*$sizes.Length
$arr=[Collections.ArrayList]::new()
foreach($s in $sizes) {
    $data=New-CameraIconBytes $s
    [void]$arr.Add($data)
    $ico.Write([byte]($s%256)); $ico.Write([byte]($s%256)); $ico.Write([int16]0)
    $ico.Write([int16]1); $ico.Write([int16]32); $ico.Write([int]$data.Length); $ico.Write([int]$offset)
    $offset += $data.Length
}
foreach($data in $arr) { $ico.Write([byte[]]$data) }
$ico.Dispose()
