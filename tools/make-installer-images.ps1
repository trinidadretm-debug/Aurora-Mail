# Genera las imágenes del asistente de Inno Setup a partir del icono de Aurora Mail
# (installer\wizard-large-*.bmp: panel izquierdo de bienvenida/fin; installer\wizard-small-*.bmp: esquina superior).
Add-Type -AssemblyName System.Drawing
$root = Split-Path $PSScriptRoot
$icon = [System.Drawing.Image]::FromFile("$root\src\AuroraMail\Assets\aurora.png")   # 256×256
$out = "$root\installer"

function New-Large([int]$scale) {
    $w = 164 * $scale / 100; $h = 314 * $scale / 100
    $bmp = New-Object System.Drawing.Bitmap $w, $h, ([System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.InterpolationMode = 'HighQualityBicubic'; $g.TextRenderingHint = 'AntiAliasGridFit'
    $rect = New-Object System.Drawing.Rectangle 0, 0, $w, $h
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(255, 18, 21, 27)), ([System.Drawing.Color]::FromArgb(255, 42, 38, 92)), 70
    $g.FillRectangle($bg, $rect)
    # Halo suave detrás del icono
    $glow = New-Object System.Drawing.Drawing2D.GraphicsPath
    $gs = [int]($w * 0.95); $glow.AddEllipse([int](($w - $gs) / 2), [int]($h * 0.18), $gs, $gs)
    $pg = New-Object System.Drawing.Drawing2D.PathGradientBrush $glow
    $pg.CenterColor = [System.Drawing.Color]::FromArgb(110, 139, 156, 255); $pg.SurroundColors = @([System.Drawing.Color]::FromArgb(0, 139, 156, 255))
    $g.FillPath($pg, $glow)
    $is = [int]($w * 0.56); $g.DrawImage($icon, [int](($w - $is) / 2), [int]($h * 0.27), $is, $is)
    $f1 = New-Object System.Drawing.Font "Segoe UI Semibold", (17 * $scale / 100), ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
    $f2 = New-Object System.Drawing.Font "Segoe UI", (10.5 * $scale / 100), ([System.Drawing.FontStyle]::Regular), ([System.Drawing.GraphicsUnit]::Pixel)
    $sf = New-Object System.Drawing.StringFormat; $sf.Alignment = 'Center'
    $g.DrawString("Aurora Mail", $f1, [System.Drawing.Brushes]::White, (New-Object System.Drawing.RectangleF 0, ($h * 0.66), $w, ($h * 0.1)), $sf)
    $g.DrawString("Correo para Windows 11", $f2, (New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 180, 186, 220))), (New-Object System.Drawing.RectangleF 0, ($h * 0.735), $w, ($h * 0.1)), $sf)
    $bmp.Save("$out\wizard-large-$scale.bmp", [System.Drawing.Imaging.ImageFormat]::Bmp); $g.Dispose(); $bmp.Dispose()
}

function New-Small([int]$scale) {
    $s = 55 * $scale / 100
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.InterpolationMode = 'HighQualityBicubic'
    $g.Clear([System.Drawing.Color]::White)   # fondo de la cabecera del asistente
    $pad = [int]($s * 0.06); $g.DrawImage($icon, $pad, $pad, $s - 2 * $pad, $s - 2 * $pad)
    $bmp.Save("$out\wizard-small-$scale.bmp", [System.Drawing.Imaging.ImageFormat]::Bmp); $g.Dispose(); $bmp.Dispose()
}

foreach ($sc in 100, 150, 200) { New-Large $sc; New-Small $sc }
$icon.Dispose()
Get-ChildItem "$out\wizard-*.bmp" | ForEach-Object { "{0}  {1:N0} KB" -f $_.Name, ($_.Length / 1KB) }
