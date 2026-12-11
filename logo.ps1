$ErrorActionPreference = "Stop"
# 程序化生成 PeakCSR 专属图标 (1024x1024 4x 超采样渲染后缩放至 256x256)
Add-Type -AssemblyName System.Drawing

$root = $PSScriptRoot
$S = 1024
$outPath = Join-Path $root "icon.png"

$bmp = New-Object System.Drawing.Bitmap($S, $S)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
$g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
$g.Clear([System.Drawing.Color]::Transparent)

function New-RoundRectPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2.0
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc(($x + $w - $d), $y, $d, $d, 270, 90)
    $p.AddArc(($x + $w - $d), ($y + $h - $d), $d, $d, 0, 90)
    $p.AddArc($x, ($y + $h - $d), $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function Get-BestFontFamily([string[]]$candidates) {
    foreach ($name in $candidates) {
        try {
            $ff = New-Object System.Drawing.FontFamily($name)
            return $ff
        }
        catch { }
    }
    return [System.Drawing.FontFamily]::GenericSansSerif
}

function Draw-StarFlare([System.Drawing.Graphics]$gfx, [float]$cx, [float]$cy, [float]$outerR, [float]$innerR, [System.Drawing.Color]$coreColor, [System.Drawing.Color]$glowColor) {
    # 径向柔光
    $glowPath = New-Object System.Drawing.Drawing2D.GraphicsPath
    $glowR = $outerR * 2.2
    $glowPath.AddEllipse(($cx - $glowR), ($cy - $glowR), ($glowR * 2), ($glowR * 2))
    $glowBrush = New-Object System.Drawing.Drawing2D.PathGradientBrush($glowPath)
    $glowBrush.CenterColor = $glowColor
    $glowBrush.SurroundColors = [System.Drawing.Color[]]@([System.Drawing.Color]::FromArgb(0, $glowColor.R, $glowColor.G, $glowColor.B))
    $gfx.FillPath($glowBrush, $glowPath)
    $glowBrush.Dispose()
    $glowPath.Dispose()

    # 四角星芒
    $pts = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF($cx, ($cy - $outerR))),
        (New-Object System.Drawing.PointF(($cx + $innerR), ($cy - $innerR))),
        (New-Object System.Drawing.PointF(($cx + $outerR), $cy)),
        (New-Object System.Drawing.PointF(($cx + $innerR), ($cy + $innerR))),
        (New-Object System.Drawing.PointF($cx, ($cy + $outerR))),
        (New-Object System.Drawing.PointF(($cx - $innerR), ($cy + $innerR))),
        (New-Object System.Drawing.PointF(($cx - $outerR), $cy)),
        (New-Object System.Drawing.PointF(($cx - $innerR), ($cy - $innerR)))
    )
    $starBrush = New-Object System.Drawing.SolidBrush($coreColor)
    $gfx.FillPolygon($starBrush, $pts)
    $starBrush.Dispose()
}

function Draw-DuelSword(
    [System.Drawing.Graphics]$gfx,
    [System.Drawing.PointF]$tip,
    [System.Drawing.PointF]$pommel,
    [System.Drawing.Color]$accentColor
) {
    $dx = $pommel.X - $tip.X
    $dy = $pommel.Y - $tip.Y
    $len = [Math]::Sqrt($dx * $dx + $dy * $dy)
    $ux = $dx / $len
    $uy = $dy / $len
    $px = -$uy
    $py = $ux

    $guardT = 0.69
    $gx = $tip.X + $dx * $guardT
    $gy = $tip.Y + $dy * $guardT
    $halfW = 24.0
    $shoulderX = $tip.X + $dx * 0.13
    $shoulderY = $tip.Y + $dy * 0.13

    # 阴影层
    $shadowOff = 10.0
    $shadowBlade = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF(($tip.X + $shadowOff), ($tip.Y + $shadowOff))),
        (New-Object System.Drawing.PointF(($shoulderX + $px * $halfW + $shadowOff), ($shoulderY + $py * $halfW + $shadowOff))),
        (New-Object System.Drawing.PointF(($gx + $px * ($halfW * 0.88) + $shadowOff), ($gy + $py * ($halfW * 0.88) + $shadowOff))),
        (New-Object System.Drawing.PointF(($gx - $px * ($halfW * 0.88) + $shadowOff), ($gy - $py * ($halfW * 0.88) + $shadowOff))),
        (New-Object System.Drawing.PointF(($shoulderX - $px * $halfW + $shadowOff), ($shoulderY - $py * $halfW + $shadowOff)))
    )
    $shadowBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(115, 4, 10, 20))
    $gfx.FillPolygon($shadowBrush, $shadowBlade)
    $shadowBrush.Dispose()

    # 剑刃左半 (高光面)
    $bladeLight = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF($tip.X, $tip.Y)),
        (New-Object System.Drawing.PointF(($shoulderX + $px * $halfW), ($shoulderY + $py * $halfW))),
        (New-Object System.Drawing.PointF(($gx + $px * ($halfW * 0.88)), ($gy + $py * ($halfW * 0.88)))),
        (New-Object System.Drawing.PointF($gx, $gy))
    )
    $lightBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $tip,
        (New-Object System.Drawing.PointF($gx, $gy)),
        [System.Drawing.Color]::FromArgb(255, 250, 253, 255),
        [System.Drawing.Color]::FromArgb(255, 198, 218, 240)
    )
    $gfx.FillPolygon($lightBrush, $bladeLight)
    $lightBrush.Dispose()

    # 剑刃右半 (冷钢阴面)
    $bladeDark = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF($tip.X, $tip.Y)),
        (New-Object System.Drawing.PointF($gx, $gy)),
        (New-Object System.Drawing.PointF(($gx - $px * ($halfW * 0.88)), ($gy - $py * ($halfW * 0.88)))),
        (New-Object System.Drawing.PointF(($shoulderX - $px * $halfW), ($shoulderY - $py * $halfW)))
    )
    $darkBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $tip,
        (New-Object System.Drawing.PointF($gx, $gy)),
        [System.Drawing.Color]::FromArgb(255, 178, 202, 230),
        [System.Drawing.Color]::FromArgb(255, 108, 136, 172)
    )
    $gfx.FillPolygon($darkBrush, $bladeDark)
    $darkBrush.Dispose()

    # 剑刃外缘能量锋芒
    $bladeOutline = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF($tip.X, $tip.Y)),
        (New-Object System.Drawing.PointF(($shoulderX + $px * $halfW), ($shoulderY + $py * $halfW))),
        (New-Object System.Drawing.PointF(($gx + $px * ($halfW * 0.88)), ($gy + $py * ($halfW * 0.88)))),
        (New-Object System.Drawing.PointF(($gx - $px * ($halfW * 0.88)), ($gy - $py * ($halfW * 0.88)))),
        (New-Object System.Drawing.PointF(($shoulderX - $px * $halfW), ($shoulderY - $py * $halfW)))
    )
    $glowEdgePen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(110, $accentColor.R, $accentColor.G, $accentColor.B), 13)
    $glowEdgePen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $gfx.DrawPolygon($glowEdgePen, $bladeOutline)
    $glowEdgePen.Dispose()

    $sharpEdgePen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(230, $accentColor.R, $accentColor.G, $accentColor.B), 4.5)
    $sharpEdgePen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $gfx.DrawPolygon($sharpEdgePen, $bladeOutline)
    $sharpEdgePen.Dispose()

    # 中脊细高光
    $spinePen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(215, 255, 255, 255), 3.5)
    $gfx.DrawLine($spinePen, $tip.X, $tip.Y, $gx, $gy)
    $spinePen.Dispose()

    # 握柄 (深木棕 + 缠带高光)
    $hx = $gx + $ux * 14.0
    $hy = $gy + $uy * 14.0
    $hwid = 16.0
    $handle = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF(($hx + $px * $hwid), ($hy + $py * $hwid))),
        (New-Object System.Drawing.PointF(($hx - $px * $hwid), ($hy - $py * $hwid))),
        (New-Object System.Drawing.PointF(($pommel.X - $px * ($hwid * 0.85)), ($pommel.Y - $py * ($hwid * 0.85)))),
        (New-Object System.Drawing.PointF(($pommel.X + $px * ($hwid * 0.85)), ($pommel.Y + $py * ($hwid * 0.85))))
    )
    $handleBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 58, 42, 34))
    $gfx.FillPolygon($handleBrush, $handle)
    $handleBrush.Dispose()

    $wrapPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(150, 145, 108, 72), 4.5)
    foreach ($t in @(0.28, 0.50, 0.72)) {
        $wx = $hx + ($pommel.X - $hx) * $t
        $wy = $hy + ($pommel.Y - $hy) * $t
        $gfx.DrawLine($wrapPen, ($wx + $px * $hwid), ($wy + $py * $hwid), ($wx - $px * $hwid), ($wy - $py * $hwid))
    }
    $wrapPen.Dispose()

    # 金属渐变护手 (带尖角翼形)
    $gh = 74.0
    $gt = 20.0
    $guard = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF(($gx + $px * $gh - $ux * 6.0), ($gy + $py * $gh - $uy * 6.0))),
        (New-Object System.Drawing.PointF(($gx + $ux * 4.0), ($gy + $uy * 4.0))),
        (New-Object System.Drawing.PointF(($gx - $px * $gh - $ux * 6.0), ($gy - $py * $gh - $uy * 6.0))),
        (New-Object System.Drawing.PointF(($gx - $px * ($gh * 0.86) + $ux * $gt), ($gy - $py * ($gh * 0.86) + $uy * $gt))),
        (New-Object System.Drawing.PointF(($gx + $ux * ($gt + 8.0)), ($gy + $uy * ($gt + 8.0)))),
        (New-Object System.Drawing.PointF(($gx + $px * ($gh * 0.86) + $ux * $gt), ($gy + $py * ($gh * 0.86) + $uy * $gt)))
    )
    $goldBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(($gx + $px * $gh), ($gy + $py * $gh))),
        (New-Object System.Drawing.PointF(($gx - $px * $gh), ($gy - $py * $gh))),
        [System.Drawing.Color]::FromArgb(255, 255, 232, 130),
        [System.Drawing.Color]::FromArgb(255, 204, 132, 24)
    )
    $gfx.FillPolygon($goldBrush, $guard)
    $guardPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(220, 74, 44, 12), 4.0)
    $guardPen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $gfx.DrawPolygon($guardPen, $guard)
    $guardPen.Dispose()
    $goldBrush.Dispose()

    # 护手中心能量宝石
    $gemR = 11.0
    $gemBrush = New-Object System.Drawing.SolidBrush($accentColor)
    $gfx.FillEllipse($gemBrush, ($gx + $ux * 10.0 - $gemR), ($gy + $uy * 10.0 - $gemR), ($gemR * 2), ($gemR * 2))
    $gemBrush.Dispose()

    # 柄头金球
    $pomR = 23.0
    $pomBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(($pommel.X - $pomR), ($pommel.Y - $pomR))),
        (New-Object System.Drawing.PointF(($pommel.X + $pomR), ($pommel.Y + $pomR))),
        [System.Drawing.Color]::FromArgb(255, 255, 236, 145),
        [System.Drawing.Color]::FromArgb(255, 188, 114, 18)
    )
    $gfx.FillEllipse($pomBrush, ($pommel.X - $pomR), ($pommel.Y - $pomR), ($pomR * 2), ($pomR * 2))
    $pomPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(210, 70, 40, 10), 4.0)
    $gfx.DrawEllipse($pomPen, ($pommel.X - $pomR), ($pommel.Y - $pomR), ($pomR * 2), ($pomR * 2))
    $pomPen.Dispose()
    $pomBrush.Dispose()
}

# =========================================================
# 1. 徽章外框与极夜深蓝渐变底板
# =========================================================
$pad = 24.0
$badgePath = New-RoundRectPath $pad $pad ($S - $pad * 2) ($S - $pad * 2) 186.0

$bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.PointF(0, $pad)),
    (New-Object System.Drawing.PointF(0, ($S - $pad))),
    [System.Drawing.Color]::FromArgb(255, 24, 52, 92),
    [System.Drawing.Color]::FromArgb(255, 7, 14, 28)
)
$bgBlend = New-Object System.Drawing.Drawing2D.ColorBlend
$bgBlend.Colors = [System.Drawing.Color[]]@(
    [System.Drawing.Color]::FromArgb(255, 30, 66, 116),
    [System.Drawing.Color]::FromArgb(255, 14, 28, 54),
    [System.Drawing.Color]::FromArgb(255, 6, 12, 24)
)
$bgBlend.Positions = [float[]]@(0.0, 0.56, 1.0)
$bgBrush.InterpolationColors = $bgBlend
$g.FillPath($bgBrush, $badgePath)
$bgBrush.Dispose()

# 后续内部元素全部裁切在圆角底板内
$g.SetClip($badgePath)

# =========================================================
# 2. 中心夏尔巴青辉光 + 竞速光束 + 星点
# =========================================================
$auraPath = New-Object System.Drawing.Drawing2D.GraphicsPath
$auraPath.AddEllipse(112, -20, 800, 720)
$auraBrush = New-Object System.Drawing.Drawing2D.PathGradientBrush($auraPath)
$auraBrush.CenterColor = [System.Drawing.Color]::FromArgb(115, 51, 230, 255)
$auraBrush.SurroundColors = [System.Drawing.Color[]]@([System.Drawing.Color]::FromArgb(0, 20, 80, 150))
$g.FillPath($auraBrush, $auraPath)
$auraBrush.Dispose()
$auraPath.Dispose()

# 极光斜向速度光束
$rayBrush1 = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(20, 130, 235, 255))
$g.FillPolygon($rayBrush1, [System.Drawing.PointF[]]@(
    (New-Object System.Drawing.PointF(160, 0)),
    (New-Object System.Drawing.PointF(360, 0)),
    (New-Object System.Drawing.PointF(680, 700)),
    (New-Object System.Drawing.PointF(480, 700))
))
$rayBrush2 = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(16, 255, 217, 51))
$g.FillPolygon($rayBrush2, [System.Drawing.PointF[]]@(
    (New-Object System.Drawing.PointF(690, 0)),
    (New-Object System.Drawing.PointF(830, 0)),
    (New-Object System.Drawing.PointF(540, 700)),
    (New-Object System.Drawing.PointF(400, 700))
))
$rayBrush1.Dispose()
$rayBrush2.Dispose()

# 点缀微星
$starDotBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(170, 220, 246, 255))
foreach ($pt in @(
    @(150, 150, 7), @(220, 96, 5), @(330, 138, 6), @(710, 118, 7),
    @(830, 165, 5), @(885, 240, 6), @(135, 265, 5), @(790, 225, 4)
)) {
    $g.FillEllipse($starDotBrush, $pt[0], $pt[1], $pt[2], $pt[2])
}
$starDotBrush.Dispose()

# =========================================================
# 3. 远景副峰与中央立体雪峰
# =========================================================
$farLeftBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.PointF(260, 290)),
    (New-Object System.Drawing.PointF(260, 665)),
    [System.Drawing.Color]::FromArgb(185, 78, 126, 182),
    [System.Drawing.Color]::FromArgb(220, 22, 42, 74)
)
$g.FillPolygon($farLeftBrush, [System.Drawing.PointF[]]@(
    (New-Object System.Drawing.PointF(40, 665)),
    (New-Object System.Drawing.PointF(262, 286)),
    (New-Object System.Drawing.PointF(465, 665))
))
$farLeftBrush.Dispose()

$farRightBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.PointF(760, 315)),
    (New-Object System.Drawing.PointF(760, 665)),
    [System.Drawing.Color]::FromArgb(175, 66, 112, 166),
    [System.Drawing.Color]::FromArgb(220, 18, 36, 66)
)
$g.FillPolygon($farRightBrush, [System.Drawing.PointF[]]@(
    (New-Object System.Drawing.PointF(555, 665)),
    (New-Object System.Drawing.PointF(766, 310)),
    (New-Object System.Drawing.PointF(985, 665))
))
$farRightBrush.Dispose()

# 主峰整体 (阳面暖象牙白 -> 冰蓝底色)
$mainPeakPts = [System.Drawing.PointF[]]@(
    (New-Object System.Drawing.PointF(212, 668)),
    (New-Object System.Drawing.PointF(512, 134)),
    (New-Object System.Drawing.PointF(812, 668))
)
$peakLightBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.PointF(512, 134)),
    (New-Object System.Drawing.PointF(512, 668)),
    [System.Drawing.Color]::FromArgb(255, 250, 246, 232),
    [System.Drawing.Color]::FromArgb(255, 194, 212, 232)
)
$g.FillPolygon($peakLightBrush, $mainPeakPts)
$peakLightBrush.Dispose()

# 主峰右侧岩石阴面 (折线山脊增加雕塑感)
$ridgeShadePts = [System.Drawing.PointF[]]@(
    (New-Object System.Drawing.PointF(512, 134)),
    (New-Object System.Drawing.PointF(812, 668)),
    (New-Object System.Drawing.PointF(528, 668)),
    (New-Object System.Drawing.PointF(492, 470)),
    (New-Object System.Drawing.PointF(542, 330))
)
$peakShadeBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.PointF(512, 134)),
    (New-Object System.Drawing.PointF(780, 668)),
    [System.Drawing.Color]::FromArgb(145, 58, 96, 148),
    [System.Drawing.Color]::FromArgb(200, 26, 48, 84)
)
$g.FillPolygon($peakShadeBrush, $ridgeShadePts)
$peakShadeBrush.Dispose()

# 冰川雪线锯齿高光
$snowCapPts = [System.Drawing.PointF[]]@(
    (New-Object System.Drawing.PointF(512, 134)),
    (New-Object System.Drawing.PointF(424, 290)),
    (New-Object System.Drawing.PointF(464, 326)),
    (New-Object System.Drawing.PointF(512, 274)),
    (New-Object System.Drawing.PointF(556, 326)),
    (New-Object System.Drawing.PointF(600, 290))
)
$snowCapBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(245, 255, 255, 255))
$g.FillPolygon($snowCapBrush, $snowCapPts)
$snowCapBrush.Dispose()

# 主峰轮廓细亮边
$peakRimPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(145, 255, 255, 255), 5.0)
$peakRimPen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
$g.DrawLines($peakRimPen, [System.Drawing.PointF[]]@(
    (New-Object System.Drawing.PointF(212, 668)),
    (New-Object System.Drawing.PointF(512, 134)),
    (New-Object System.Drawing.PointF(812, 668))
))
$peakRimPen.Dispose()

# 峰顶登顶荣耀星芒
Draw-StarFlare $g 512 134 44 10 ([System.Drawing.Color]::FromArgb(255, 255, 248, 200)) ([System.Drawing.Color]::FromArgb(165, 51, 230, 255))

# =========================================================
# 4. 1v1 交叉双刃 (左冰蓝 Sherpa vs 右炽金 Alpinist)
# =========================================================
Draw-DuelSword $g (New-Object System.Drawing.PointF(286, 268)) (New-Object System.Drawing.PointF(692, 608)) ([System.Drawing.Color]::FromArgb(255, 51, 230, 255))
Draw-DuelSword $g (New-Object System.Drawing.PointF(738, 268)) (New-Object System.Drawing.PointF(332, 608)) ([System.Drawing.Color]::FromArgb(255, 255, 196, 48))

# 交叉点轻微火花高光
Draw-StarFlare $g 512 438 28 7 ([System.Drawing.Color]::FromArgb(230, 255, 255, 255)) ([System.Drawing.Color]::FromArgb(120, 255, 217, 51))

# =========================================================
# 5. 底部电竞排位铭牌区
# =========================================================
$plateRect = New-Object System.Drawing.RectangleF(0, 646, $S, 378)
$plateBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.PointF(0, 646)),
    (New-Object System.Drawing.PointF(0, $S)),
    [System.Drawing.Color]::FromArgb(238, 9, 18, 36),
    [System.Drawing.Color]::FromArgb(255, 5, 10, 22)
)
$g.FillRectangle($plateBrush, $plateRect)
$plateBrush.Dispose()

# 分隔流光横线 (青 -> 金 -> 青)
$divBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.PointF(70, 646)),
    (New-Object System.Drawing.PointF(954, 646)),
    [System.Drawing.Color]::FromArgb(0, 51, 230, 255),
    [System.Drawing.Color]::FromArgb(0, 51, 230, 255)
)
$divBlend = New-Object System.Drawing.Drawing2D.ColorBlend
$divBlend.Colors = [System.Drawing.Color[]]@(
    [System.Drawing.Color]::FromArgb(0, 51, 230, 255),
    [System.Drawing.Color]::FromArgb(230, 51, 230, 255),
    [System.Drawing.Color]::FromArgb(255, 255, 217, 72),
    [System.Drawing.Color]::FromArgb(230, 51, 230, 255),
    [System.Drawing.Color]::FromArgb(0, 51, 230, 255)
)
$divBlend.Positions = [float[]]@(0.0, 0.22, 0.5, 0.78, 1.0)
$divBrush.InterpolationColors = $divBlend
$divPen = New-Object System.Drawing.Pen($divBrush, 7.0)
$g.DrawLine($divPen, 70, 648, 954, 648)
$divPen.Dispose()
$divBrush.Dispose()

# 主字标 "PCSR" (真矢量路径描边 + 金属黄金渐变)
$titleFontFamily = Get-BestFontFamily @("Impact", "Bahnschrift", "Arial Black")
$sf = New-Object System.Drawing.StringFormat
$sf.Alignment = [System.Drawing.StringAlignment]::Center
$sf.LineAlignment = [System.Drawing.StringAlignment]::Center

$titlePath = New-Object System.Drawing.Drawing2D.GraphicsPath
$titleRect = New-Object System.Drawing.RectangleF(0, 668, $S, 186)
$titlePath.AddString("PCSR", $titleFontFamily, [int][System.Drawing.FontStyle]::Regular, [float]190.0, $titleRect, $sf)

# 文字投影
$g.TranslateTransform(0, 9)
$titleShadowBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(160, 0, 0, 0))
$g.FillPath($titleShadowBrush, $titlePath)
$titleShadowBrush.Dispose()
$g.ResetTransform()

# 深海蓝外描边
$titleOutlinePen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 10, 24, 48), 22.0)
$titleOutlinePen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
$g.DrawPath($titleOutlinePen, $titlePath)
$titleOutlinePen.Dispose()

# 黄金渐变填充
$titleFillBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.PointF(0, 675)),
    (New-Object System.Drawing.PointF(0, 845)),
    [System.Drawing.Color]::FromArgb(255, 255, 244, 178),
    [System.Drawing.Color]::FromArgb(255, 245, 158, 28)
)
$titleBlend = New-Object System.Drawing.Drawing2D.ColorBlend
$titleBlend.Colors = [System.Drawing.Color[]]@(
    [System.Drawing.Color]::FromArgb(255, 255, 248, 196),
    [System.Drawing.Color]::FromArgb(255, 255, 212, 74),
    [System.Drawing.Color]::FromArgb(255, 232, 138, 20)
)
$titleBlend.Positions = [float[]]@(0.0, 0.52, 1.0)
$titleFillBrush.InterpolationColors = $titleBlend
$g.FillPath($titleFillBrush, $titlePath)
$titleFillBrush.Dispose()
$titlePath.Dispose()

# 副标药丸 "1v1 RANKED"
$pillW = 390.0
$pillH = 58.0
$pillX = ($S - $pillW) / 2.0
$pillY = 868.0
$pillPath = New-RoundRectPath $pillX $pillY $pillW $pillH ($pillH / 2.0)
$pillBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.PointF($pillX, $pillY)),
    (New-Object System.Drawing.PointF(($pillX + $pillW), ($pillY + $pillH))),
    [System.Drawing.Color]::FromArgb(255, 51, 230, 255),
    [System.Drawing.Color]::FromArgb(255, 28, 148, 242)
)
$g.FillPath($pillBrush, $pillPath)
$pillBrush.Dispose()

$subFontFamily = Get-BestFontFamily @("Bahnschrift", "Segoe UI", "Arial")
$subFont = New-Object System.Drawing.Font($subFontFamily, 34, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
$subTextBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 8, 20, 40))
$g.DrawString("1v1 RANKED", $subFont, $subTextBrush, (New-Object System.Drawing.RectangleF($pillX, ($pillY + 2), $pillW, $pillH)), $sf)
$subTextBrush.Dispose()
$subFont.Dispose()
$pillPath.Dispose()
$sf.Dispose()

# 顶部微弱玻璃高光反光
$glossPath = New-Object System.Drawing.Drawing2D.GraphicsPath
$glossPath.AddEllipse(-120, -290, 1264, 520)
$glossBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.PointF(0, 24)),
    (New-Object System.Drawing.PointF(0, 230)),
    [System.Drawing.Color]::FromArgb(46, 255, 255, 255),
    [System.Drawing.Color]::FromArgb(0, 255, 255, 255)
)
$g.FillPath($glossBrush, $glossPath)
$glossBrush.Dispose()
$glossPath.Dispose()

# 取消裁切以绘制最外层精致双边框
$g.ResetClip()

# =========================================================
# 6. 双层流光外框 + 暗金细内框
# =========================================================
$innerPad = 48.0
$innerPath = New-RoundRectPath $innerPad $innerPad ($S - $innerPad * 2) ($S - $innerPad * 2) 164.0
$innerPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(95, 255, 214, 102), 4.0)
$g.DrawPath($innerPen, $innerPath)
$innerPen.Dispose()
$innerPath.Dispose()

$outerBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.PointF(0, $pad)),
    (New-Object System.Drawing.PointF($S, ($S - $pad))),
    [System.Drawing.Color]::FromArgb(255, 68, 224, 255),
    [System.Drawing.Color]::FromArgb(255, 36, 108, 240)
)
$outerBlend = New-Object System.Drawing.Drawing2D.ColorBlend
$outerBlend.Colors = [System.Drawing.Color[]]@(
    [System.Drawing.Color]::FromArgb(255, 86, 234, 255),
    [System.Drawing.Color]::FromArgb(255, 42, 126, 248),
    [System.Drawing.Color]::FromArgb(255, 255, 204, 72)
)
$outerBlend.Positions = [float[]]@(0.0, 0.62, 1.0)
$outerBrush.InterpolationColors = $outerBlend
$outerPen = New-Object System.Drawing.Pen($outerBrush, 24.0)
$g.DrawPath($outerPen, $badgePath)
$outerPen.Dispose()
$outerBrush.Dispose()
$badgePath.Dispose()

$g.Dispose()

# =========================================================
# 7. 缩放到 256x256 输出
# =========================================================
$final = New-Object System.Drawing.Bitmap(256, 256)
$fg = [System.Drawing.Graphics]::FromImage($final)
$fg.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$fg.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
$fg.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$fg.Clear([System.Drawing.Color]::Transparent)
$fg.DrawImage($bmp, 0, 0, 256, 256)
$fg.Dispose()

$final.Save($outPath, [System.Drawing.Imaging.ImageFormat]::Png)
$final.Dispose()
$bmp.Dispose()

Write-Host "[PeakCSR] Logo generated: $outPath (256x256)" -ForegroundColor Green
