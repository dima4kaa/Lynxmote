# Rebuild the Graphite artwork with Windows PowerShell. No runtime WPF dependency.
# Each size is rendered from the same vector, including the small Windows tray frames.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
$artwork = [Windows.Markup.XamlReader]::Parse(@'
<Canvas xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" Width="240" Height="240">
  <Rectangle Width="240" Height="240" RadiusX="52" RadiusY="52" Fill="#161B2B" Stroke="#364364" StrokeThickness="3"/>
  <Path Data="M31 28 Q30 22 36 25 L56 37 Q59 39 61 43 L66 53 L92 81 Q95 84 100 84 H140 Q145 84 148 81 L174 53 L179 43 Q181 39 184 37 L204 25 Q210 22 209 28 L199 53 Q196 58 193 59 L188 63 Q198 100 187 116 L212 144 Q217 150 210 153 L192 159 L201 173 Q205 180 197 182 L178 188 L163 206 Q158 213 148 213 H92 Q82 213 77 206 L62 188 L43 182 Q35 180 39 173 L48 159 L30 153 Q23 150 28 144 L53 116 Q42 100 52 63 L47 59 Q44 58 41 53 Z">
    <Path.Fill>
      <LinearGradientBrush StartPoint="0.5,0" EndPoint="0.5,1">
        <GradientStop Color="#88A4FF" Offset="0"/>
        <GradientStop Color="#5C7CFA" Offset="0.64"/>
        <GradientStop Color="#506CE5" Offset="1"/>
      </LinearGradientBrush>
    </Path.Fill>
  </Path>
  <Path Data="M80 114 L108 139 L80 164" Stroke="White" StrokeThickness="16" StrokeStartLineCap="Round" StrokeEndLineCap="Round" StrokeLineJoin="Round"/>
  <Line X1="125" Y1="164" X2="165" Y2="164" Stroke="#93FFDB" StrokeThickness="15" StrokeStartLineCap="Round" StrokeEndLineCap="Round"/>
</Canvas>
'@)
$size = [Windows.Size]::new($artwork.Width, $artwork.Height)
$cursor = $artwork.Children | Where-Object { $_ -is [Windows.Shapes.Line] }
$cursorY = $cursor.Y1
$sizes = 16, 20, 24, 28, 32, 36, 40, 44, 48, 64, 96, 128, 256
$frames = foreach ($px in $sizes) {
    # Snap a one-pixel cursor to the centre of a pixel row, otherwise it
    # blends with the blue face across two rows at 100% taskbar scale.
    $scale = $px / $artwork.Width
    $y = if ($cursor.StrokeThickness * $scale -lt 2) {
        ([Math]::Floor($cursorY * $scale) + 0.5) / $scale
    } else { $cursorY }
    $cursor.Y1 = $cursor.Y2 = $y
    $artwork.Measure($size)
    $artwork.Arrange([Windows.Rect]::new($size))
    $artwork.UpdateLayout()
    $dpi = 96 * $scale
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($px, $px, $dpi, $dpi, [Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($artwork)
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    # Store every frame at 96 dpi so XAML can size the bitmap independently.
    $pixels = [byte[]]::new($px * $px * 4)
    $bitmap.CopyPixels($pixels, $px * 4, 0)
    $source = [Windows.Media.Imaging.BitmapSource]::Create($px, $px, 96, 96, $bitmap.Format, $null, $pixels, $px * 4)
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($source))
    $buffer = [IO.MemoryStream]::new()
    $encoder.Save($buffer)
    [PSCustomObject]@{ Pixels = $px; Png = $buffer.ToArray() }
    $buffer.Dispose()
}

$stream = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($stream)
try {
    # ICONDIR followed by one ICONDIRENTRY per PNG. A zero width/height encodes 256.
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($frame in $frames) {
        $writer.Write([byte]($frame.Pixels % 256))
        $writer.Write([byte]($frame.Pixels % 256))
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([int]$frame.Png.Length)
        $writer.Write([int]$offset)
        $offset += $frame.Png.Length
    }
    foreach ($frame in $frames) { $writer.Write($frame.Png) }
    [IO.File]::WriteAllBytes((Join-Path $PSScriptRoot '..\Lynxmote.App\Assets\app.ico'), $stream.ToArray())
} finally {
    $writer.Dispose()
}
