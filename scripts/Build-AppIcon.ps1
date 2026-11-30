# Run with Windows PowerShell -STA. Uses WPF only; no external graphics tools.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore,PresentationFramework,WindowsBase
$assets = Join-Path (Split-Path $PSScriptRoot -Parent) 'src\FtpUploader\Assets'
$inputStream = [IO.File]::OpenRead((Join-Path $assets 'AppIcon.xaml'))
try { $resources = [Windows.Markup.XamlReader]::Load($inputStream) } finally { $inputStream.Dispose() }
$drawing = $resources['AppIcon']
function Render-Png([int]$Size) {
    $visual = New-Object Windows.Media.DrawingVisual
    $context = $visual.RenderOpen()
    $context.DrawImage($drawing, (New-Object Windows.Rect(0,0,$Size,$Size)))
    $context.Close()
    $bitmap = New-Object Windows.Media.Imaging.RenderTargetBitmap($Size,$Size,96,96,[Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $memory = New-Object IO.MemoryStream
    try { $encoder.Save($memory); return ,$memory.ToArray() } finally { $memory.Dispose() }
}
$sizes = @(16,20,24,32,40,48,64,128,256)
$frames = @($sizes | ForEach-Object { ,(Render-Png $_) })
[IO.File]::WriteAllBytes((Join-Path $assets 'app-icon.png'), (Render-Png 256))
$output = [IO.File]::Create((Join-Path $assets 'app-icon.ico'))
$writer = New-Object IO.BinaryWriter($output)
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
    $offset = [uint32](6 + 16 * $sizes.Count)
    for ($i=0; $i -lt $sizes.Count; $i++) {
        $edge = if ($sizes[$i] -eq 256) { 0 } else { $sizes[$i] }
        $writer.Write([byte]$edge); $writer.Write([byte]$edge); $writer.Write([byte]0); $writer.Write([byte]0)
        $writer.Write([uint16]1); $writer.Write([uint16]32); $writer.Write([uint32]$frames[$i].Length); $writer.Write($offset)
        $offset += $frames[$i].Length
    }
    foreach ($frame in $frames) { $writer.Write([byte[]]$frame) }
} finally { $writer.Dispose(); $output.Dispose() }
Write-Output 'Generated app-icon.png and app-icon.ico (16 through 256 pixels) from AppIcon.xaml.'
