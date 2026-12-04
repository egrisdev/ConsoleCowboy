# Generates the installer's pictures from Logo.xaml: installer/Banner.bmp (top of the inner pages, 493x58)
# and installer/Dialog.bmp (welcome and finish pages, 493x312; their text starts about 180 px in).
# Usage: pwsh -STA tools/make-installer-art.ps1

Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase
$logo = [Windows.Markup.XamlReader]::Parse((Get-Content -Raw (Join-Path $PSScriptRoot '..\src\ConsoleCowboy\Assets\Logo.xaml')))['Logo']
$navy = [Windows.Media.BrushConverter]::new().ConvertFrom('#16213E')

function Save-Bmp([int]$Width, [int]$Height, [scriptblock]$Draw, [string]$Name) {
    $visual = New-Object Windows.Media.DrawingVisual
    $dc = $visual.RenderOpen()
    $dc.DrawRectangle([Windows.Media.Brushes]::White, $null, [Windows.Rect]::new(0, 0, $Width, $Height))
    & $Draw $dc
    $dc.Close()
    $bmp = New-Object Windows.Media.Imaging.RenderTargetBitmap $Width, $Height, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($visual)
    $enc = New-Object Windows.Media.Imaging.BmpBitmapEncoder # 24-bit, which Windows Installer shows reliably
    $enc.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create(
        [Windows.Media.Imaging.FormatConvertedBitmap]::new($bmp, [Windows.Media.PixelFormats]::Bgr24, $null, 0)))
    $out = Join-Path $PSScriptRoot "..\installer\$Name"
    $fs = [IO.File]::Create($out); $enc.Save($fs); $fs.Close()
    Write-Host "Wrote $out"
}

# Banner: the page title sits on the left, so Tex goes on the right.
Save-Bmp 493 58 { param($dc) $dc.DrawImage($logo, [Windows.Rect]::new(425, 5, 48, 48)) } 'Banner.bmp'

# Dialog: a navy band on the left with Tex and the name; the page text is on the white part.
Save-Bmp 493 312 {
    param($dc)
    $dc.DrawRectangle($navy, $null, [Windows.Rect]::new(0, 0, 164, 312))
    $dc.DrawImage($logo, [Windows.Rect]::new(26, 70, 112, 112))
    $text = [Windows.Media.FormattedText]::new('Console Cowboy', [Globalization.CultureInfo]::InvariantCulture,
        [Windows.FlowDirection]::LeftToRight, [Windows.Media.Typeface]::new('Segoe UI Semibold'), 15, [Windows.Media.Brushes]::White, 1.0)
    $dc.DrawText($text, [Windows.Point]::new((164 - $text.Width) / 2, 196))
} 'Dialog.bmp'
