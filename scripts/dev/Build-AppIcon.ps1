# 生成应用图标：炭黑底板 + 两条字幕条（琥珀在上、淡青在下），输出多尺寸 PNG 压缩的 .ico 和预览 PNG。
# 用法：.\scripts\dev\Build-AppIcon.ps1            # 写入 src\Video2Subtitle.App\Assets\
#       .\scripts\dev\Build-AppIcon.ps1 -Preview   # 另存 samples\shots\icon-preview.png（各尺寸并排，深/浅底各一行）
param([switch] $Preview)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$assets = Join-Path $root 'src\Video2Subtitle.App\Assets'
$sizes = 16, 20, 24, 32, 40, 48, 64, 96, 128, 256

function New-RoundRect([single] $x, [single] $y, [single] $w, [single] $h, [single] $r) {
    $p = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $r = [Math]::Min($r, [Math]::Min($w, $h) / 2)
    $d = $r * 2
    if ($d -le 0) { $p.AddRectangle([System.Drawing.RectangleF]::new($x, $y, $w, $h)); return $p }
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function ConvertFrom-Hex([string] $hex, [int] $alpha = 255) {
    $c = [System.Drawing.ColorTranslator]::FromHtml($hex)
    [System.Drawing.Color]::FromArgb($alpha, $c)
}

# 以 256 为设计网格，按尺寸缩放；小尺寸单独加粗字幕条并对齐像素，保证 16px 下仍清楚。
function New-IconBitmap([int] $s) {
    $bmp = [System.Drawing.Bitmap]::new($s, $s, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    $k = $s / 256.0

    # 底板：炭黑圆角方块 + 一圈细亮边（深色任务栏上也能看出轮廓）
    $inset = [Math]::Max(0.5, 8 * $k)
    $tile = New-RoundRect $inset $inset ($s - 2 * $inset) ($s - 2 * $inset) (52 * $k)
    $g.FillPath([System.Drawing.SolidBrush]::new((ConvertFrom-Hex '#17191F')), $tile)
    $penW = [Math]::Max(1.0, 3 * $k)
    $g.DrawPath([System.Drawing.Pen]::new((ConvertFrom-Hex '#3A3E48'), $penW), $tile)

    # 底板本身就是银幕：上方留暗，两条字幕条落在下三分之一
    $barH = [Math]::Max(2.0, [Math]::Round(22 * $k))
    if ($s -le 24) { $barH = [Math]::Max(2.0, [Math]::Round($s / 8.0)) }
    $gap = [Math]::Max(1.0, [Math]::Round(14 * $k))
    $y1 = [Math]::Round(($s -ge 32 ? 150 : 140) * $k)
    $y2 = $y1 + $barH + $gap
    $w1 = [Math]::Round(148 * $k); $w2 = [Math]::Round(92 * $k)
    $x1 = [Math]::Round(($s - $w1) / 2); $x2 = [Math]::Round(($s - $w2) / 2)
    $g.FillPath([System.Drawing.SolidBrush]::new((ConvertFrom-Hex '#F2B33D')), (New-RoundRect $x1 $y1 $w1 $barH ($barH / 2)))
    $g.FillPath([System.Drawing.SolidBrush]::new((ConvertFrom-Hex '#9ED7E3')), (New-RoundRect $x2 $y2 $w2 $barH ($barH / 2)))

    $g.Dispose()
    return $bmp
}

$pngs = foreach ($s in $sizes) {
    $bmp = New-IconBitmap $s
    $ms = [System.IO.MemoryStream]::new()
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    if ($s -eq 256) { $bmp.Save((Join-Path $assets 'AppIcon.png'), [System.Drawing.Imaging.ImageFormat]::Png) }
    $bmp.Dispose()
    , $ms.ToArray()
}

# ICO：ICONDIR + ICONDIRENTRY[] + PNG 数据
$ico = [System.IO.MemoryStream]::new()
$w = [System.IO.BinaryWriter]::new($ico)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $data = $pngs[$i]
    $w.Write([byte]($s -ge 256 ? 0 : $s)); $w.Write([byte]($s -ge 256 ? 0 : $s))
    $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$data.Length); $w.Write([uint32]$offset)
    $offset += $data.Length
}
foreach ($data in $pngs) { $w.Write($data) }
$w.Flush()
[System.IO.File]::WriteAllBytes((Join-Path $assets 'AppIcon.ico'), $ico.ToArray())
"已写入 $(Join-Path $assets 'AppIcon.ico')（$($sizes -join '/')）"

if ($Preview) {
    $pad = 16; $rowH = 256 + 2 * $pad
    $totalW = [int](($sizes | Measure-Object -Sum).Sum + $pad * ($sizes.Count + 1))
    $sheet = [System.Drawing.Bitmap]::new($totalW, $rowH * 2)
    $g = [System.Drawing.Graphics]::FromImage($sheet)
    $g.Clear((ConvertFrom-Hex '#202020'))
    $g.FillRectangle([System.Drawing.SolidBrush]::new((ConvertFrom-Hex '#F3F3F3')), 0, $rowH, $totalW, $rowH)
    foreach ($row in 0, 1) {
        $x = $pad
        foreach ($s in $sizes) {
            $bmp = New-IconBitmap $s
            $g.DrawImageUnscaled($bmp, $x, $row * $rowH + $pad + (256 - $s))
            $bmp.Dispose(); $x += $s + $pad
        }
    }
    $g.Dispose()
    $out = Join-Path $root 'samples\shots'
    New-Item -ItemType Directory -Force $out | Out-Null
    $sheet.Save((Join-Path $out 'icon-preview.png'), [System.Drawing.Imaging.ImageFormat]::Png)
    $sheet.Dispose()
    "预览：$(Join-Path $out 'icon-preview.png')"
}
