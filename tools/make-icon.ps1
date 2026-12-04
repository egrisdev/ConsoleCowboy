# Generates src/ConsoleCowboy/Assets/ConsoleCowboy.ico (PNG-compressed, multi-resolution) from Logo.xaml.
# Usage: pwsh -STA tools/make-icon.ps1
param([string]$Out = (Join-Path $PSScriptRoot '..\src\ConsoleCowboy\Assets\ConsoleCowboy.ico'))

Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256

$logo = [Windows.Markup.XamlReader]::Parse((Get-Content -Raw (Join-Path $PSScriptRoot '..\src\ConsoleCowboy\Assets\Logo.xaml')))['Logo']

# In small sizes the logo's lines are too thin, and the smile is a smudge.
$small = [Windows.Markup.XamlReader]::Parse(@'
<DrawingImage xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"><DrawingImage.Drawing><DrawingGroup>
  <GeometryDrawing Brush="Transparent" Geometry="M0,0 H16 V16 H0 Z"/>
  <GeometryDrawing Brush="#16213E">
    <GeometryDrawing.Pen><Pen Brush="#7F94D6" Thickness="0.8"/></GeometryDrawing.Pen>
    <GeometryDrawing.Geometry><RectangleGeometry Rect="1.5,4,13,11.5" RadiusX="2.5" RadiusY="2.5"/></GeometryDrawing.Geometry>
  </GeometryDrawing>
  <GeometryDrawing Geometry="M4.5,9.5 L6.5,11 4.5,12.5 M8.5,12.5 H11.5">
    <GeometryDrawing.Pen><Pen Brush="#4BE3A4" Thickness="1.2" StartLineCap="Round" EndLineCap="Round" LineJoin="Round"/></GeometryDrawing.Pen>
  </GeometryDrawing>
  <GeometryDrawing Brush="#D89A4E" Geometry="M4.5,4.5 C4.5,1.5 5.3,0.3 6.5,0.5 C7.3,0.7 8.7,0.7 9.5,0.5 C10.7,0.3 11.5,1.5 11.5,4.5 Z"/>
  <GeometryDrawing Brush="#C07F35" Geometry="M0,4 C2,5 5,5.2 8,5.2 C11,5.2 14,5 16,4 C15.5,6 12,6.8 8,6.8 C4,6.8 0.5,6 0,4 Z"/>
</DrawingGroup></DrawingImage.Drawing></DrawingImage>
'@)

$pngs = foreach ($s in $sizes) {
    $visual = New-Object Windows.Media.DrawingVisual
    $dc = $visual.RenderOpen()
    $dc.DrawImage($(if ($s -le 24) { $small } else { $logo }), [Windows.Rect]::new(0, 0, $s, $s))
    $dc.Close()
    $bmp = New-Object Windows.Media.Imaging.RenderTargetBitmap $s, $s, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($visual)
    $enc = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bmp))
    $ms = New-Object System.IO.MemoryStream
    $enc.Save($ms)
    , $ms.ToArray()
}

New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
$fs = [System.IO.File]::Create($Out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]
    $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32)
    $bw.Write([UInt32]$pngs[$i].Length); $bw.Write([UInt32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Dispose()
Write-Host "Wrote $Out"
