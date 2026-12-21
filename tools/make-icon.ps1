# Generates src/ClaudeUsageTray/Assets/AppIcon.ico: a glass tile with a gradient gauge ring.
# Usage: pwsh tools/make-icon.ps1
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'
$out = Join-Path $PSScriptRoot '..\src\ClaudeUsageTray\Assets\AppIcon.ico'
$sizes = 16, 20, 24, 32, 40, 48, 64, 256

function New-RoundRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

$pngs = foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)

    $pad = [Math]::Max(0.5, $s * 0.04)
    $tile = New-RoundRect $pad $pad ($s - 2 * $pad) ($s - 2 * $pad) ($s * 0.24)
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF 0, 0), (New-Object System.Drawing.PointF $s, $s), ([System.Drawing.Color]::FromArgb(255, 44, 32, 74)), ([System.Drawing.Color]::FromArgb(255, 18, 20, 38))
    $g.FillPath($bg, $tile)

    # glossy top sheen
    $sheenRect = New-Object System.Drawing.RectangleF $pad, $pad, ($s - 2 * $pad), (($s - 2 * $pad) * 0.55)
    $sheen = New-Object System.Drawing.Drawing2D.LinearGradientBrush $sheenRect, ([System.Drawing.Color]::FromArgb(70, 255, 255, 255)), ([System.Drawing.Color]::FromArgb(0, 255, 255, 255)), 90
    $g.SetClip($tile)
    $g.FillRectangle($sheen, $sheenRect)
    $g.ResetClip()
    if ($s -ge 24) {
        $edge = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(90, 255, 255, 255)), ([Math]::Max(1, $s / 64))
        $g.DrawPath($edge, $tile)
    }

    # gauge ring
    $stroke = [Math]::Max(1.6, $s * 0.11)
    $inset = $s * 0.24
    $rr = New-Object System.Drawing.RectangleF $inset, $inset, ($s - 2 * $inset), ($s - 2 * $inset)
    $track = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(60, 255, 255, 255)), $stroke
    $g.DrawEllipse($track, $rr)
    $ringBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rr, ([System.Drawing.Color]::FromArgb(255, 255, 138, 101)), ([System.Drawing.Color]::FromArgb(255, 196, 132, 252)), 45
    $arc = New-Object System.Drawing.Pen $ringBrush, $stroke
    $arc.StartCap = 'Round'; $arc.EndCap = 'Round'
    $g.DrawArc($arc, $rr, -90, 250)

    # center spark
    $c = $s / 2; $sp = $s * 0.075
    $dot = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(235, 255, 255, 255))
    $g.FillEllipse($dot, $c - $sp, $c - $sp, 2 * $sp, 2 * $sp)

    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    , $ms.ToArray()
}

$fs = [System.IO.File]::Create($out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $pngs[$i].Length
    $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$len); $bw.Write([uint32]$offset)
    $offset += $len
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Close()
"Wrote $out"

# 256 px PNG for Windows notifications (AppNotificationManager wants an image file, not an .ico).
$png = Join-Path (Split-Path $out) 'AppIcon.png'
[System.IO.File]::WriteAllBytes($png, $pngs[-1])
"Wrote $png"
