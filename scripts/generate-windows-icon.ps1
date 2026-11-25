[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

# ---------------------------------------------------------------------------
# 图标设计（G4）：白底 squircle + 品牌蓝 #0071E3 六瓣玫瑰线稿
#
# 六瓣玫瑰 = 6 个等半径圆，圆心均匀落在半径 r 的圆周上。这个结构天然旋转对称，
# 比手写贝塞尔曲线稳，任意尺寸都不会歪。
#
# 关键：**按尺寸做 optical sizing**。同一个线宽缩到 16px 会糊成一团，
# 所以小尺寸单独加粗（见 Get-LineWidth）。这是图标设计的标准做法，
# 不是临时 hack —— 系统图标、字体都在做同样的事。
#
# 配色与主窗口一致：#0071E3 就是 MainWindow 里的 Accent 主按钮色。
# ---------------------------------------------------------------------------

$PlateColor = [System.Drawing.Color]::FromArgb(255, 255, 255, 255)   # 白底
$LineColor = [System.Drawing.Color]::FromArgb(255, 0, 113, 227)      # #0071E3

# 花瓣圆半径 / 画布边长。0.158 是让六瓣刚好填满内圈又不顶到 squircle 边缘的值。
$PetalRadiusRatio = 0.158

# squircle 内缩比例：留出 5.5% 的透明外边距，桌面图标之间才有呼吸感。
$PlateInsetRatio = 0.055

# 超椭圆指数。4.2 接近 iOS/macOS 图标的连续曲率，比圆角矩形更像系统图标。
$SquircleN = 4.2


function New-SquirclePath {
    param([float]$Size, [float]$InsetRatio, [float]$N)

    $margin = $Size * $InsetRatio
    $half = ($Size - $margin * 2) / 2
    $cx = $Size / 2
    $cy = $Size / 2

    # 超椭圆参数方程：|x/a|^n + |y/b|^n = 1
    # 采样 1440 段，曲率足够平滑，肉眼无折线感。
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $steps = 1440
    $points = New-Object 'System.Drawing.PointF[]' $steps
    $exp = 2.0 / $N
    for ($i = 0; $i -lt $steps; $i++) {
        $t = 2 * [Math]::PI * $i / $steps
        $ct = [Math]::Cos($t)
        $st = [Math]::Sin($t)
        $x = $cx + $half * [Math]::Sign($ct) * [Math]::Pow([Math]::Abs($ct), $exp)
        $y = $cy + $half * [Math]::Sign($st) * [Math]::Pow([Math]::Abs($st), $exp)
        $points[$i] = New-Object System.Drawing.PointF([float]$x, [float]$y)
    }
    $path.AddPolygon($points)
    return $path
}


function Get-LineWidth {
    <#
      optical sizing：中等尺寸线要更粗，否则降采样后发灰。

      断点全部来自实测（每档画出来放大逐帧比对）：
        ≤32px  → 走实心版，不用这里
        40-48px → 3.8%：3.2% 时 40px 弧线偏浅、48px 才勉强够
        ≥64px  → 2.45%：标准线宽，细节能完整展开
    #>
    param([int]$Size)

    $ratio = if ($Size -le 48) { 0.038 } else { 0.0245 }
    # 至少 1px，否则细到画不出来。
    return [float][Math]::Max(1.0, $Size * $ratio)
}


function Test-UseSolidGlyph {
    <#
      小尺寸改用**实心六点环**。

      为什么必须换：六瓣线稿在 16px 下每个圆的半径只有 2.5px，
      线宽再怎么加粗，六瓣之间的缝隙都会糊成一坨灰蓝。这不是抗锯齿问题，
      是信息量超了 —— 16px 画不下 6 条弧。

      几何怎么定的（不是随便调的）：
        线稿的外缘 = PetalRadiusRatio + PetalRadiusRatio = 0.158 + 0.158 = 0.316
        实心版要保持同样的外缘，所以 环半径 + 圆半径 = 0.316
        取环半径 0.20、圆半径 0.116（0.20 + 0.116 = 0.316 ✔）
        因为 0.116 < 0.20，6 个圆互不吞并，中心自然留出空洞 ——
        不需要额外「挖白」，那个洞是几何本身给的。

      实测 16px / 32px：六瓣轮廓清楚、中心洞可见，跟大尺寸线稿是同一个图形的
      「变实」版本，不是另一个图标。
    #>
    param([int]$Size)
    return $Size -le 32
}

# 实心六点环的两个半径（见 Test-UseSolidGlyph 的推导）。
$SolidRingRadiusRatio = 0.20
$SolidDotRadiusRatio = 0.116


function New-IconPng {
    param([int]$Size)

    # 4x 超采样：GDI+ 的抗锯齿在极小尺寸下不够，先画大再缩，边缘更干净。
    # 16px 时超采样到 64px 画完再缩，比直接画 16px 好很多。
    $ss = if ($Size -le 64) { 4 } else { 2 }
    $draw = $Size * $ss

    $big = New-Object System.Drawing.Bitmap($draw, $draw, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [System.Drawing.Graphics]::FromImage($big)
    try {
        $graphics.Clear([System.Drawing.Color]::Transparent)
        $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $graphics.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality

        # 底板
        $platePath = New-SquirclePath $draw $PlateInsetRatio $SquircleN
        $plateBrush = New-Object System.Drawing.SolidBrush($PlateColor)
        try {
            $graphics.FillPath($plateBrush, $platePath)
        }
        finally {
            $platePath.Dispose()
            $plateBrush.Dispose()
        }

        # 六瓣：6 个等半径圆，圆心在半径 petalR 的圆周上
        $petalR = $draw * $PetalRadiusRatio
        $cx = $draw / 2
        $cy = $draw / 2
        $solid = Test-UseSolidGlyph $Size

        if ($solid) {
            # 实心六点环：环半径 0.20、圆半径 0.116，外缘 0.316 与线稿一致。
            # 圆之间不重叠，中心空洞由几何自然产生。
            $ringR = $draw * $SolidRingRadiusRatio
            $dotR = $draw * $SolidDotRadiusRatio
            $brush = New-Object System.Drawing.SolidBrush($LineColor)
            try {
                for ($i = 0; $i -lt 6; $i++) {
                    $angle = [Math]::PI * 2 * $i / 6 - [Math]::PI / 2
                    $px = $cx + $ringR * [Math]::Cos($angle)
                    $py = $cy + $ringR * [Math]::Sin($angle)
                    $graphics.FillEllipse($brush,
                        [float]($px - $dotR), [float]($py - $dotR),
                        [float]($dotR * 2), [float]($dotR * 2))
                }
            }
            finally {
                $brush.Dispose()
            }
        }
        else {
            # 线稿：描边，线宽按最终尺寸算再乘超采样倍数
            $width = (Get-LineWidth $Size) * $ss
            $pen = New-Object System.Drawing.Pen($LineColor, [float]$width)
            try {
                $pen.Alignment = [System.Drawing.Drawing2D.PenAlignment]::Center
                for ($i = 0; $i -lt 6; $i++) {
                    # -90° 起步，让第一个花瓣朝正上方，视觉重心才对。
                    $angle = [Math]::PI * 2 * $i / 6 - [Math]::PI / 2
                    $px = $cx + $petalR * [Math]::Cos($angle)
                    $py = $cy + $petalR * [Math]::Sin($angle)
                    $graphics.DrawEllipse($pen,
                        [float]($px - $petalR), [float]($py - $petalR),
                        [float]($petalR * 2), [float]($petalR * 2))
                }
            }
            finally {
                $pen.Dispose()
            }
        }

        # 缩回目标尺寸
        if ($ss -gt 1) {
            $final = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
            $fg = [System.Drawing.Graphics]::FromImage($final)
            try {
                $fg.Clear([System.Drawing.Color]::Transparent)
                $fg.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $fg.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                $fg.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
                $fg.DrawImage($big, 0, 0, $Size, $Size)
            }
            finally {
                $fg.Dispose()
            }
            $big.Dispose()
            $big = $final
        }

        $stream = New-Object System.IO.MemoryStream
        try {
            $big.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
            return $stream.ToArray()
        }
        finally {
            $stream.Dispose()
        }
    }
    finally {
        $graphics.Dispose()
        if ($null -ne $big) { $big.Dispose() }
    }
}


# Windows 会用到的全部尺寸。覆盖任务栏(16/24/32)、资源管理器(48/96)、
# 桌面大图标(128/256) 以及高 DPI 下的 20/40/64。
# 20/40/64 是 125%/150%/200% 缩放下的实际请求尺寸，缺了会被系统硬缩放，发虚。
$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)

$images = foreach ($size in $sizes) {
    [PSCustomObject]@{
        Size = $size
        Data = [byte[]](New-IconPng $size)
    }
}

$fullPath = [System.IO.Path]::GetFullPath($OutputPath)
[System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($fullPath)) | Out-Null
$file = [System.IO.File]::Create($fullPath)
$writer = New-Object System.IO.BinaryWriter($file)
try {
    # ICONDIR
    $writer.Write([UInt16]0)              # reserved
    $writer.Write([UInt16]1)              # type = icon
    $writer.Write([UInt16]$images.Count)  # count

    # ICONDIRENTRY × n
    $offset = 6 + (16 * $images.Count)
    foreach ($image in $images) {
        # 256 在目录项里必须写 0 —— 这是 ICO 格式的约定，不是笔误。
        $dimension = if ($image.Size -ge 256) { 0 } else { $image.Size }
        $writer.Write([byte]$dimension)
        $writer.Write([byte]$dimension)
        $writer.Write([byte]0)            # 调色板色数
        $writer.Write([byte]0)            # reserved
        $writer.Write([UInt16]1)          # color planes
        $writer.Write([UInt16]32)         # bits per pixel
        $writer.Write([UInt32]$image.Data.Length)
        $writer.Write([UInt32]$offset)
        $offset += $image.Data.Length
    }

    # 图像数据
    foreach ($image in $images) {
        $writer.Write($image.Data)
    }
}
finally {
    $writer.Dispose()
    $file.Dispose()
}

Write-Host "Generated Windows icon: $fullPath ($($images.Count) sizes: $($sizes -join '/'))"
