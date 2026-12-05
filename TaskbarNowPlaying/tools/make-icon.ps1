# app.ico を作る（角丸の四角＋グラデーション＋白いイコライザーの棒）
# 使い方: powershell -File tools\make-icon.ps1 [-Preview preview.png]
param([string]$Out = "$PSScriptRoot\..\app.ico", [string]$Preview)
Add-Type -AssemblyName System.Drawing

function New-RoundRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-IconBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)

    $m = [Math]::Max(0.5, $size * 0.04)          # 外側の余白
    $s = $size - 2 * $m
    $bg = New-RoundRect $m $m $s $s ($s * 0.24)
    $rect = New-Object System.Drawing.RectangleF $m, $m, $s, $s
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(255, 0x6A, 0x5C, 0xFF)), ([System.Drawing.Color]::FromArgb(255, 0xFF, 0x5C, 0x9A)), 45.0
    $g.FillPath($grad, $bg)

    # 上側にうっすらハイライト
    if ($size -ge 32) {
        $hl = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(60, 255, 255, 255)), ([System.Drawing.Color]::FromArgb(0, 255, 255, 255)), 90.0
        $g.FillPath($hl, $bg)
    }

    # イコライザーの棒（3本 / 16px は太めに）
    $heights = @(0.42, 0.72, 0.55)
    $n = $heights.Count
    $areaW = $s * 0.56; $areaH = $s * 0.56
    $bw = $areaW / ($n * 1.0 + ($n - 1) * 0.55)
    if ($size -le 20) { $bw = [Math]::Max(2.6, $bw) }
    $gap = ($areaW - $bw * $n) / ($n - 1)
    $x0 = $m + ($s - $areaW) / 2
    $bottom = $m + $s / 2 + $areaH / 2
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
    for ($i = 0; $i -lt $n; $i++) {
        $bh = $areaH * $heights[$i]
        $bx = $x0 + $i * ($bw + $gap)
        $bar = New-RoundRect $bx ($bottom - $bh) $bw $bh ([Math]::Min($bw / 2, $bh / 2))
        $g.FillPath($white, $bar)
    }
    $g.Dispose()
    return $bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$pngs = foreach ($sz in $sizes) {
    $b = New-IconBitmap $sz
    $ms = New-Object IO.MemoryStream
    $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $b.Dispose()
    , $ms.ToArray()
}

# ICO（PNG 埋め込み）を書き出す
$fs = [IO.File]::Create((Resolve-Path -LiteralPath (Split-Path $Out) | % Path) + "\" + (Split-Path $Out -Leaf))
$w = New-Object IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]; $len = $pngs[$i].Length
    $w.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz }))); $w.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
    $w.Write([byte]0); $w.Write([byte]0); $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$len); $w.Write([uint32]$offset)
    $offset += $len
}
foreach ($p in $pngs) { $w.Write($p) }
$w.Dispose()
"icon: $Out"

if ($Preview) {
    # 各サイズを並べた確認用画像（暗い背景と明るい背景）
    $pv = New-Object System.Drawing.Bitmap 520, 200
    $g = [System.Drawing.Graphics]::FromImage($pv)
    $g.FillRectangle((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(32, 32, 32))), 0, 0, 520, 100)
    $g.FillRectangle((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(243, 243, 243))), 0, 100, 520, 100)
    $x = 10
    foreach ($sz in 16, 20, 24, 32, 48, 64) {
        $b = New-IconBitmap $sz
        $g.DrawImageUnscaled($b, $x, 50 - $sz / 2); $g.DrawImageUnscaled($b, $x, 150 - $sz / 2)
        $x += $sz + 16; $b.Dispose()
    }
    $big = New-IconBitmap 96; $g.DrawImageUnscaled($big, $x + 10, 2); $g.DrawImageUnscaled($big, $x + 10, 102)
    $g.Dispose(); $pv.Save($Preview); "preview: $Preview"
}
