# Draws the GPU control hub icon (blue rounded square, white hub node linked to three machine nodes) and writes
# src\Hub.App\Assets\hub.ico (16-256 px, PNG entries) + a 256 px preview PNG, and the tray's state icons hub-inuse.ico
# (amber dot) and hub-game.ico (red dot; the card dots' colours). Windows' own System.Drawing, no downloads.
param([string]$Out = (Join-Path $PSScriptRoot '..\src\Hub.App\Assets'))
Add-Type -AssemblyName System.Drawing
$sizes = 16, 20, 24, 32, 40, 48, 64, 256

function Draw([int]$s, $dot = $null) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'; $g.Clear([System.Drawing.Color]::Transparent)
    $f = $s / 256.0
    # rounded square, top-left lighter blue to bottom-right deeper blue
    $r = 56 * $f; $pad = 8 * $f; $w = $s - 2 * $pad
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($pad, $pad, 2 * $r, 2 * $r, 180, 90)
    $path.AddArc($pad + $w - 2 * $r, $pad, 2 * $r, 2 * $r, 270, 90)
    $path.AddArc($pad + $w - 2 * $r, $pad + $w - 2 * $r, 2 * $r, 2 * $r, 0, 90)
    $path.AddArc($pad, $pad + $w - 2 * $r, 2 * $r, 2 * $r, 90, 90)
    $path.CloseFigure()
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.PointF]::new(0, 0)), ([System.Drawing.PointF]::new($s, $s)),
        ([System.Drawing.Color]::FromArgb(255, 64, 156, 255)), ([System.Drawing.Color]::FromArgb(255, 20, 84, 196))
    $g.FillPath($bg, $path)
    # three machine nodes around a centre hub
    $c = 128 * $f
    $nodes = @(@(128, 60), @(66, 176), @(190, 176)) | ForEach-Object { ,@(($_[0] * $f), ($_[1] * $f)) }
    $lineW = [Math]::Max(1.5, 14 * $f)
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(235, 255, 255, 255)), $lineW
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
    foreach ($n in $nodes) { $g.DrawLine($pen, $c, $c, $n[0], $n[1]) }
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
    $blue = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 20, 84, 196))
    $nr = [Math]::Max(2.2, 26 * $f)
    foreach ($n in $nodes) { $g.FillEllipse($white, $n[0] - $nr, $n[1] - $nr, 2 * $nr, 2 * $nr) }
    $hr = [Math]::Max(3, 38 * $f)
    $g.FillEllipse($white, $c - $hr, $c - $hr, 2 * $hr, 2 * $hr)
    if ($s -ge 32) { $ir = 16 * $f; $g.FillEllipse($blue, $c - $ir, $c - $ir, 2 * $ir, 2 * $ir) }
    if ($dot) {
        # a state dot, bottom right, with a dark rim so it reads on light and dark taskbars
        $dr = [Math]::Max(3.5, 0.23 * $s); $rim = [Math]::Max(1, 0.06 * $s)
        $cx = $s - $dr - $rim; $cy = $s - $dr - $rim
        $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 32, 32, 32))), $cx - $dr - $rim, $cy - $dr - $rim, 2 * ($dr + $rim), 2 * ($dr + $rim))
        $g.FillEllipse((New-Object System.Drawing.SolidBrush $dot), $cx - $dr, $cy - $dr, 2 * $dr, 2 * $dr)
    }
    $g.Dispose()
    return $bmp
}

function Write-Ico([string]$name, [int[]]$list, $dot = $null) {
    $pngs = foreach ($s in $list) {
        $b = Draw $s $dot; $ms = New-Object System.IO.MemoryStream
        $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        if ($s -eq 256 -and -not $dot) { $b.Save((Join-Path $Out 'hub-256.png'), [System.Drawing.Imaging.ImageFormat]::Png) }
        $b.Dispose(); ,$ms.ToArray()
    }
    $ico = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter $ico
    $bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$list.Count)
    $offset = 6 + 16 * $list.Count
    for ($i = 0; $i -lt $list.Count; $i++) {
        $s = $list[$i]; $d = if ($s -ge 256) { 0 } else { $s }
        $bw.Write([byte]$d); $bw.Write([byte]$d); $bw.Write([byte]0); $bw.Write([byte]0)
        $bw.Write([UInt16]1); $bw.Write([UInt16]32); $bw.Write([UInt32]$pngs[$i].Length); $bw.Write([UInt32]$offset)
        $offset += $pngs[$i].Length
    }
    foreach ($p in $pngs) { $bw.Write($p) }
    $bw.Flush()
    [System.IO.File]::WriteAllBytes((Join-Path $Out $name), $ico.ToArray())
    "wrote $(Join-Path $Out $name) ($($ico.Length) bytes, $($list.Count) sizes)"
}

Write-Ico 'hub.ico' $sizes
$tray = 16, 20, 24, 32, 40, 48
Write-Ico 'hub-inuse.ico' $tray ([System.Drawing.Color]::FromArgb(255, 0xF0, 0xA0, 0x30))
Write-Ico 'hub-game.ico' $tray ([System.Drawing.Color]::FromArgb(255, 0xE0, 0x50, 0x50))
