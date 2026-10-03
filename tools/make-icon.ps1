# Regenerates app.ico: the FreeLLMAPI mark (brand dot inside a broken routing ring) drawn
# full bleed with a steel-navy border, at every size Windows asks for up to 256 px.
# Explorer centres a smaller frame instead of scaling it up, so the big sizes must exist.
#   pwsh -NoProfile -File tools\make-icon.ps1 [-Out app.ico] [-Preview preview.png]
param(
    [string]$Out = (Join-Path $PSScriptRoot '..\app.ico'),
    [string]$Preview
)
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'

# Geometry in a 64-unit box.
function Render([int]$s) {
    $k = $s / 64.0
    $bmp = New-Object System.Drawing.Bitmap($s, $s, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.CompositingQuality = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)

    # Rounded square filling the whole frame; the border is skipped below 20 px (tray size).
    $r = [Math]::Max(3.0, 13 * $k)
    $bw = if ($s -ge 20) { [Math]::Max(1.0, 2 * $k) } else { 0 }
    $inset = $bw / 2
    $w = $s - $bw
    $d = 2 * $r
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($inset, $inset, $d, $d, 180, 90)
    $path.AddArc($inset + $w - $d, $inset, $d, $d, 270, 90)
    $path.AddArc($inset + $w - $d, $inset + $w - $d, $d, $d, 0, 90)
    $path.AddArc($inset, $inset + $w - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    $g.FillPath((New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 9, 9, 11))), $path)
    if ($bw -gt 0) {
        $g.DrawPath((New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 0x4a, 0x56, 0x70), $bw)), $path)
    }

    # Broken routing ring, gap at the top right.
    $c = $s / 2.0
    $rr = 19.5 * $k
    $ring = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 0xa1, 0xa1, 0xaa), [Math]::Max(1.6, 6 * $k))
    $g.DrawArc($ring, [single]($c - $rr), [single]($c - $rr), [single](2 * $rr), [single](2 * $rr), -4, 276)

    # Brand dot.
    $dr = 11 * $k
    $g.FillEllipse((New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 250, 250, 250))),
        [single]($c - $dr), [single]($c - $dr), [single](2 * $dr), [single](2 * $dr))
    $g.Dispose()
    return $bmp
}

# 32-bpp DIB frame: BITMAPINFOHEADER (double height), bottom-up BGRA rows, then the AND mask.
function DibBytes([System.Drawing.Bitmap]$bmp) {
    $s = $bmp.Width
    $data = $bmp.LockBits((New-Object System.Drawing.Rectangle(0, 0, $s, $s)), 'ReadOnly',
        [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $px = New-Object byte[] ($s * $s * 4)
    [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $px, 0, $px.Length)
    $bmp.UnlockBits($data)
    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter($ms)
    $bw.Write([int]40); $bw.Write([int]$s); $bw.Write([int]($s * 2)); $bw.Write([int16]1); $bw.Write([int16]32)
    1..6 | ForEach-Object { $bw.Write([int]0) }
    for ($y = $s - 1; $y -ge 0; $y--) { $bw.Write($px, $y * $s * 4, $s * 4) }
    $stride = [int]([Math]::Ceiling($s / 32.0) * 4)
    for ($y = $s - 1; $y -ge 0; $y--) {
        $row = New-Object byte[] $stride
        for ($x = 0; $x -lt $s; $x++) {
            if ($px[($y * $s + $x) * 4 + 3] -eq 0) { $row[$x -shr 3] = $row[$x -shr 3] -bor (0x80 -shr ($x -band 7)) }
        }
        $bw.Write($row)
    }
    $bw.Flush()
    return , $ms.ToArray()   # the comma keeps PowerShell from unrolling the byte[]
}

$frames = foreach ($s in 16, 20, 24, 32, 40, 48, 64, 72, 96, 128, 256) {
    $bmp = Render $s
    if ($s -ge 256) {
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bytes = $ms.ToArray()
    } else { $bytes = DibBytes $bmp }
    $bmp.Dispose()
    [pscustomobject]@{ Size = $s; Bytes = [byte[]]$bytes }
}

$Out = [System.IO.Path]::GetFullPath($Out)
$w = New-Object System.IO.BinaryWriter([System.IO.File]::Create($Out))
$w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$frames.Count)
$offset = 6 + 16 * $frames.Count
foreach ($f in $frames) {
    $b = if ($f.Size -ge 256) { 0 } else { $f.Size }
    $w.Write([byte]$b); $w.Write([byte]$b); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([int16]1); $w.Write([int16]32); $w.Write([int]$f.Bytes.Length); $w.Write([int]$offset)
    $offset += $f.Bytes.Length
}
foreach ($f in $frames) { $w.Write($f.Bytes) }
$w.Close()
"wrote $Out ($((Get-Item $Out).Length) bytes)"

if ($Preview) {
    $sheet = New-Object System.Drawing.Bitmap(760, 300)
    $g = [System.Drawing.Graphics]::FromImage($sheet)
    $g.Clear([System.Drawing.Color]::FromArgb(255, 24, 22, 44))
    $x = 10
    foreach ($s in 16, 24, 32, 48, 64, 96, 128, 256) {
        $g.DrawIcon((New-Object System.Drawing.Icon($Out, $s, $s)), (New-Object System.Drawing.Rectangle($x, 20, $s, $s)))
        $x += $s + 10
    }
    $sheet.Save([System.IO.Path]::GetFullPath($Preview))
}
