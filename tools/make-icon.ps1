# Generates src/DM40Companion/app.ico (16..256 px, PNG entries) and a preview PNG.
# Design: dark meter tile, screen with an orange trace (like the meter's chart),
# green beep waves below (the app's purpose: an audible continuity beep).
# Run: pwsh tools/make-icon.ps1
Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
$icoPath = Join-Path $root 'src/DM40Companion/app.ico'
$previewPath = Join-Path $root 'tools/app-icon-256.png'

function New-RoundRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    $p
}

function C([string]$hex) { [System.Drawing.ColorTranslator]::FromHtml($hex) }

function Render([int]$size) {
    $bmp = [System.Drawing.Bitmap]::new($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    $s = $size / 256.0
    $g.ScaleTransform($s, $s)
    $small = $size -le 24

    # Body: rounded tile with a subtle vertical gradient and an orange rim.
    $pad = if ($small) { 4 } else { 10 }
    $body = New-RoundRect $pad $pad (256 - 2 * $pad) (256 - 2 * $pad) 46
    $grad = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
        [System.Drawing.PointF]::new(0, 0), [System.Drawing.PointF]::new(0, 256),
        (C '#33373F'), (C '#16181C'))
    $g.FillPath($grad, $body)
    $rimW = if ($small) { 14 } else { 6 }
    $g.DrawPath([System.Drawing.Pen]::new((C '#FF8A1F'), $rimW), $body)

    # Screen.
    if ($small) { $sx = 34; $sy = 46; $sw = 188; $sh = 164 }
    else        { $sx = 36; $sy = 40; $sw = 184; $sh = 120 }
    $scr = New-RoundRect $sx $sy $sw $sh 14
    $g.FillPath([System.Drawing.SolidBrush]::new((C '#08090B')), $scr)
    if (-not $small) {
        $g.DrawPath([System.Drawing.Pen]::new((C '#4A505B'), 3), $scr)
        # Faint grid, like the meter's chart.
        $gp = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(45, 255, 255, 255), 2)
        foreach ($i in 1..3) { $xx = $sx + $sw * $i / 4; $g.DrawLine($gp, $xx, $sy + 8, $xx, $sy + $sh - 8) }
        $g.DrawLine($gp, $sx + 8, $sy + $sh / 2, $sx + $sw - 8, $sy + $sh / 2)
    }

    # Orange trace: flat (open), a drop to zero (probes touch = beep), back up.
    $xStart = $sx + 14; $xEnd = $sx + $sw - 14
    $top = $sy + $sh * 0.28; $bot = $sy + $sh * 0.76
    # (In PowerShell the comma binds tighter than *, so compute x first.)
    $xw = $xEnd - $xStart
    $pts = [System.Drawing.PointF[]]@(
        [System.Drawing.PointF]::new($xStart, $top)
        [System.Drawing.PointF]::new($xStart + $xw * 0.30, $top)
        [System.Drawing.PointF]::new($xStart + $xw * 0.36, $bot)
        [System.Drawing.PointF]::new($xStart + $xw * 0.64, $bot)
        [System.Drawing.PointF]::new($xStart + $xw * 0.70, $top)
        [System.Drawing.PointF]::new($xEnd, $top)
    )
    $tw = if ($small) { 22 } elseif ($size -le 48) { 13 } else { 9 }
    $tp = [System.Drawing.Pen]::new((C '#FF8A1F'), $tw)
    $tp.LineJoin = 'Round'; $tp.StartCap = 'Round'; $tp.EndCap = 'Round'
    $g.DrawLines($tp, $pts)

    if (-not $small) {
        # Green beep: a dot with sound waves, centred under the screen.
        $green = C '#3DDC84'
        $cx = 128; $cy = 206
        $g.FillEllipse([System.Drawing.SolidBrush]::new($green), $cx - 11, $cy - 11, 22, 22)
        $wp = [System.Drawing.Pen]::new($green, $(if ($size -le 48) { 12 } else { 9 }))
        $wp.StartCap = 'Round'; $wp.EndCap = 'Round'
        foreach ($r in 28, 48) {
            $g.DrawArc($wp, $cx - $r, $cy - $r, 2 * $r, 2 * $r, -35, 70)
            $g.DrawArc($wp, $cx - $r, $cy - $r, 2 * $r, 2 * $r, 145, 70)
        }
    }

    $g.Dispose()
    $bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = foreach ($sz in $sizes) {
    $b = Render $sz
    $ms = [System.IO.MemoryStream]::new()
    $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    if ($sz -eq 256) { $b.Save($previewPath, [System.Drawing.Imaging.ImageFormat]::Png) }
    $b.Dispose()
    , $ms.ToArray()
}

# ICO container with PNG entries.
$out = [System.IO.MemoryStream]::new()
$w = [System.IO.BinaryWriter]::new($out)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $w.Write($p) }
$w.Flush()
[System.IO.File]::WriteAllBytes($icoPath, $out.ToArray())
"Wrote $icoPath and $previewPath"
