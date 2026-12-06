Add-Type -AssemblyName System.Drawing
$assetRoot = Join-Path $PSScriptRoot '../windows/src/Axes.Desktop/Assets'
foreach ($name in @('axes', 'axes-tray')) {
    $sourceName = if ($name -eq 'axes') { 'axes-app' } else { $name }
    $source = [Drawing.Image]::FromFile((Join-Path $assetRoot "$sourceName.png"))
    try {
        $frames = foreach ($size in @(16, 24, 32, 48, 64, 128, 256)) {
            $bitmap = [Drawing.Bitmap]::new($size, $size, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
            $graphics = [Drawing.Graphics]::FromImage($bitmap)
            $stream = [IO.MemoryStream]::new()
            try {
                $graphics.Clear([Drawing.Color]::Transparent)
                $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                $graphics.DrawImage($source, [Drawing.Rectangle]::new(0, 0, $size, $size))
                $bitmap.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
                [pscustomobject]@{ Size = $size; Bytes = $stream.ToArray() }
            }
            finally { $stream.Dispose(); $graphics.Dispose(); $bitmap.Dispose() }
        }
        $writer = [IO.BinaryWriter]::new([IO.File]::Create((Join-Path $assetRoot "$name.ico")))
        try {
            $writer.Write([uint16]0)
            $writer.Write([uint16]1)
            $writer.Write([uint16]$frames.Count)
            $offset = 6 + 16 * $frames.Count
            foreach ($frame in $frames) {
                $dimension = if ($frame.Size -eq 256) { 0 } else { $frame.Size }
                $writer.Write([byte]$dimension)
                $writer.Write([byte]$dimension)
                $writer.Write([byte]0)
                $writer.Write([byte]0)
                $writer.Write([uint16]1)
                $writer.Write([uint16]32)
                $writer.Write([uint32]$frame.Bytes.Length)
                $writer.Write([uint32]$offset)
                $offset += $frame.Bytes.Length
            }
            foreach ($frame in $frames) { $writer.Write([byte[]]$frame.Bytes) }
        }
        finally { $writer.Dispose() }
    }
    finally { $source.Dispose() }
}
