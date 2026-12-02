param([string]$OutDir)
# CurveScope icon (Scope concept): a glass lens shifts the curve down = Curve Optimizer. Curve: V(t) = base - rise * t^2.2 (voltage-frequency), CO = same curve shifted down.
Add-Type -AssemblyName PresentationCore
Add-Type -AssemblyName WindowsBase
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $OutDir | Out-Null

function C([string]$hex, [double]$a = 1) { $c = [System.Windows.Media.ColorConverter]::ConvertFromString($hex); $c.A = [byte]([math]::Round(255 * $a)); $c }
function Brush([string]$hex, [double]$a = 1) { $b = New-Object System.Windows.Media.SolidColorBrush (C $hex $a); $b.Freeze(); $b }
function P([double]$x, [double]$y) { New-Object System.Windows.Point $x, $y }
# stops: array of @(hex, alpha, offset)
function Lin($stops, $x1, $y1, $x2, $y2, [bool]$abs = $false) {
    $b = New-Object System.Windows.Media.LinearGradientBrush
    if ($abs) { $b.MappingMode = 'Absolute' }
    $b.StartPoint = P $x1 $y1; $b.EndPoint = P $x2 $y2
    foreach ($s in $stops) { $b.GradientStops.Add((New-Object System.Windows.Media.GradientStop (C $s[0] $s[1]), $s[2])) }
    $b.Freeze(); $b
}
function Rad($stops, $cx, $cy, $r) {
    $b = New-Object System.Windows.Media.RadialGradientBrush
    $b.Center = P $cx $cy; $b.GradientOrigin = P $cx $cy; $b.RadiusX = $r; $b.RadiusY = $r
    foreach ($s in $stops) { $b.GradientStops.Add((New-Object System.Windows.Media.GradientStop (C $s[0] $s[1]), $s[2])) }
    $b.Freeze(); $b
}
function Pen($brush, [double]$w) { $p = New-Object System.Windows.Media.Pen $brush, $w; $p.StartLineCap = 'Round'; $p.EndLineCap = 'Round'; $p.LineJoin = 'Round'; $p.Freeze(); $p }
function Geo($pts, [bool]$closed = $false) {
    $g = New-Object System.Windows.Media.StreamGeometry; $ctx = $g.Open()
    $ctx.BeginFigure($pts[0], $closed, $closed)
    $rest = New-Object 'System.Collections.Generic.List[System.Windows.Point]'
    for ($i = 1; $i -lt $pts.Count; $i++) { $rest.Add($pts[$i]) }
    $ctx.PolyLineTo($rest, $true, $true); $ctx.Close(); $g.Freeze(); $g
}
# superellipse |x|^5 + |y|^5 = 1 (squircle)
function Squircle([double]$cx, [double]$cy, [double]$r) {
    $pts = New-Object System.Collections.Generic.List[System.Windows.Point]
    for ($i = 0; $i -lt 360; $i++) {
        $a = 2 * [math]::PI * $i / 360; $c = [math]::Cos($a); $s = [math]::Sin($a)
        $x = [math]::Sign($c) * [math]::Pow([math]::Abs($c), 0.4); $y = [math]::Sign($s) * [math]::Pow([math]::Abs($s), 0.4)
        $pts.Add((P ($cx + $r * $x) ($cy + $r * $y)))
    }
    Geo $pts $true
}
function Curve([double]$x0, [double]$x1, [double]$base, [double]$rise, [double]$shift, [double]$n = 2.2) {
    $list = New-Object System.Collections.Generic.List[System.Windows.Point]
    for ($i = 0; $i -le 200; $i++) { $t = $i / 200.0; $list.Add((P ($x0 + ($x1 - $x0) * $t) ($base + $shift - $rise * [math]::Pow($t, $n)))) }
    , $list
}
function Ell($cx, $cy, $r) { $g = New-Object System.Windows.Media.EllipseGeometry (P $cx $cy), $r, $r; $g.Freeze(); $g }

# ---------- A: Scope (a glass lens that shifts the curve down = Curve Optimizer) ----------
function DrawA($dc, [bool]$tiny) {
    $sq = Squircle 128 128 120
    $dc.DrawGeometry((Lin @(@('#20263D', 1, 0), @('#0B0D17', 1, 1)) 0.15 0 0.85 1), $null, $sq)
    $dc.PushClip($sq)
    $dc.DrawEllipse((Rad @(@('#6D5BFF', 0.35, 0), @('#6D5BFF', 0, 1)) 0.5 0.5 0.5), $null, (P 139 149), 110, 110)
    $X0 = 18; $X1 = 238; $B = 172; $R = 150; $D = 36
    $stock = Curve $X0 $X1 $B $R 0
    $dc.DrawGeometry($null, (Pen (Lin @(@('#FFFFFF', 0.15, 0), @('#FFFFFF', 0.75, 1)) 0 0.5 1 0.5) ($(if ($tiny) { 16 } else { 8 }))), (Geo $stock))
    $lx = 139; $ly = 149; $lr = $(if ($tiny) { 74 } else { 66 })
    foreach ($k in 1..6) { $dc.DrawEllipse((Brush '#000000' 0.07), $null, (P $lx ($ly + 6 + $k)), ($lr + 2 + $k), ($lr + 2 + $k)) }
    $dc.DrawEllipse((Rad @(@("#33407A", 0.88, 0), @("#141A3A", 0.95, 1)) 0.4 0.35 0.8), $null, (P $lx $ly), $lr, $lr)
    $dc.PushClip((Ell $lx $ly $lr))
    $dc.DrawGeometry($null, (Pen (Brush '#FFFFFF' 0.16) ($(if ($tiny) { 10 } else { 4 }))), (Geo $stock))
    $co = Curve $X0 $X1 $B $R $D
    $grad = Lin @(@('#3FD0FF', 1, 0), @('#7C6CFF', 1, 0.55), @('#E15CFF', 1, 1)) 60 0 220 0 $true
    if (-not $tiny) { $dc.DrawGeometry($null, (Pen (Lin @(@('#5AD8FF', 0.25, 0), @('#C060FF', 0.25, 1)) 60 0 220 0 $true) 26), (Geo $co)) }
    $dc.DrawGeometry($null, (Pen $grad ($(if ($tiny) { 20 } else { 11 }))), (Geo $co))
    $dc.Pop()
    $rim = Lin @(@('#FFFFFF', 0.95, 0), @('#FFFFFF', 0.25, 0.55), @('#9FB3FF', 0.55, 1)) 0.15 0.05 0.85 0.95
    $dc.DrawEllipse($null, (Pen $rim ($(if ($tiny) { 12 } else { 6 }))), (P $lx $ly), $lr, $lr)
    if (-not $tiny) {
        $hl = New-Object System.Windows.Media.PathGeometry
        $f = New-Object System.Windows.Media.PathFigure; $f.StartPoint = P ($lx - 50) ($ly - 12)
        $f.Segments.Add((New-Object System.Windows.Media.ArcSegment (P ($lx - 10) ($ly - 52)), (New-Object System.Windows.Size 52, 52), 0, $false, 'Clockwise', $true))
        $hl.Figures.Add($f)
        $dc.DrawGeometry($null, (Pen (Brush '#FFFFFF' 0.45) 5), $hl)
    }
    $dc.Pop()
    $dc.DrawGeometry($null, (Pen (Lin @(@('#FFFFFF', 0.30, 0), @('#FFFFFF', 0.0, 0.5)) 0.5 0 0.5 1) 2), $sq)
}


function Png([int]$size) {
    $dv = New-Object System.Windows.Media.DrawingVisual; $dc = $dv.RenderOpen()
    $dc.PushTransform((New-Object System.Windows.Media.ScaleTransform ($size / 256.0), ($size / 256.0)))
    DrawA $dc ($size -le 32)
    $dc.Pop(); $dc.Close()
    $bmp = New-Object System.Windows.Media.Imaging.RenderTargetBitmap $size, $size, 96, 96, ([System.Windows.Media.PixelFormats]::Pbgra32); $bmp.Render($dv)
    $enc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder; $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bmp))
    $ms = New-Object IO.MemoryStream; $enc.Save($ms); , $ms.ToArray()
}
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = @{}
foreach ($s in $sizes) { $pngs[$s] = Png $s }
[IO.File]::WriteAllBytes((Join-Path $OutDir 'logo.png'), (Png 128))
$ms = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $ms
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
foreach ($s in $sizes) {
    $d = $pngs[$s]; $wb = $(if ($s -ge 256) { 0 } else { $s })
    $w.Write([byte]$wb); $w.Write([byte]$wb); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$d.Length); $w.Write([uint32]$offset)
    $offset += $d.Length
}
foreach ($s in $sizes) { $w.Write($pngs[$s]) }
$w.Flush(); [IO.File]::WriteAllBytes((Join-Path $OutDir 'CurveScope.ico'), $ms.ToArray())
"ok"
