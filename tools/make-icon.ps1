<#
    make-icon.ps1 —— 把一张 PNG 转成多尺寸 .ico

    用法：
        pwsh -File .\tools\make-icon.ps1 -Source .\Assets\Polaris.png -Output .\Assets\Polaris.ico

    为什么自己拼 ICO 而不是直接拿 PNG 当图标：
    - EXE 资源图标与任务栏图标需要 .ico（容器格式），PNG 不行；
    - 一个 .ico 要内含多个尺寸，否则 Windows 只会拉伸 256px 那一张，缩到 16px 会糊。

    为什么全部用 32bpp DIB 而不是 PNG 压缩条目：
    - 传统 GDI 加载器（LoadImage 等）对 PNG 条目支持不一致，
      WinUI 3 的 AppWindow.SetIcon 走的就是这条路径，用 DIB 最稳；
    - 目标系统是 Win10 1809+，32bpp + alpha 通道可以正常混合出透明边缘。
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $Source,
    [Parameter(Mandatory = $true)] [string] $Output,
    [int[]] $Sizes = @(16, 24, 32, 48, 64, 128, 256)
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

if (-not (Test-Path -LiteralPath $Source)) { throw "找不到源文件：$Source" }

$src = [System.Drawing.Image]::FromFile((Resolve-Path -LiteralPath $Source).Path)
try {
    $entries = @()

    foreach ($size in $Sizes) {
        $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
        $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
        $g.Clear([System.Drawing.Color]::Transparent)
        $g.DrawImage($src, 0, 0, $size, $size)
        $g.Dispose()

        $rect = New-Object System.Drawing.Rectangle(0, 0, $size, $size)
        $locked = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly,
            [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $stride = $locked.Stride
        $raw = New-Object byte[] ($stride * $size)
        [System.Runtime.InteropServices.Marshal]::Copy($locked.Scan0, $raw, 0, $raw.Length)
        $bmp.UnlockBits($locked)
        $bmp.Dispose()

        # --- XOR 颜色数据：自下而上，行内 BGRA ---
        $xor = New-Object byte[] ($size * $size * 4)
        for ($y = 0; $y -lt $size; $y++) {
            $srcRow = $size - 1 - $y
            [Array]::Copy($raw, $srcRow * $stride, $xor, $y * $size * 4, $size * 4)
        }

        # --- AND 掩码：完全透明的像素置 1，其余为 0（行按 4 字节对齐）---
        # 注意：PowerShell 的 [int] 对小数是四舍五入而不是截断，写成 [int]($x / 8) 会把
        # 3.875 进位成 4，导致位写到错误的字节甚至越界；这里用右移保证是整数除法。
        $maskStride = [int][Math]::Floor(($size + 31) / 32) * 4
        $and = New-Object byte[] ($maskStride * $size)
        for ($y = 0; $y -lt $size; $y++) {
            $srcRow = $size - 1 - $y
            for ($x = 0; $x -lt $size; $x++) {
                if ($raw[$srcRow * $stride + $x * 4 + 3] -eq 0) {
                    $and[$y * $maskStride + ($x -shr 3)] =
                    $and[$y * $maskStride + ($x -shr 3)] -bor (0x80 -shr ($x % 8))
                }
            }
        }

        # --- BITMAPINFOHEADER（高度是 XOR + AND 两份之和）---
        $header = New-Object byte[] 40
        [Array]::Copy([System.BitConverter]::GetBytes([uint32]40), 0, $header, 0, 4)
        [Array]::Copy([System.BitConverter]::GetBytes([int32]$size), 0, $header, 4, 4)
        [Array]::Copy([System.BitConverter]::GetBytes([int32]($size * 2)), 0, $header, 8, 4)
        [Array]::Copy([System.BitConverter]::GetBytes([uint16]1), 0, $header, 12, 2)
        [Array]::Copy([System.BitConverter]::GetBytes([uint16]32), 0, $header, 14, 2)
        [Array]::Copy([System.BitConverter]::GetBytes([uint32]0), 0, $header, 16, 4)
        [Array]::Copy([System.BitConverter]::GetBytes([uint32]($xor.Length + $and.Length)), 0, $header, 20, 4)

        $dib = New-Object byte[] (40 + $xor.Length + $and.Length)
        [Array]::Copy($header, 0, $dib, 0, 40)
        [Array]::Copy($xor, 0, $dib, 40, $xor.Length)
        [Array]::Copy($and, 0, $dib, 40 + $xor.Length, $and.Length)

        $entries += [pscustomobject]@{ Size = $size; Data = $dib }
        Write-Host "  生成 $size x $size（$($dib.Length) 字节）"
    }
}
finally {
    $src.Dispose()
}

# --- 拼 ICO 容器：ICONDIR + ICONDIRENTRY×N + 各图像数据 ---
$count = $entries.Count
$offset = 6 + 16 * $count

$ms = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter($ms)

$bw.Write([uint16]0)      # reserved
$bw.Write([uint16]1)      # type = 1（图标）
$bw.Write([uint16]$count)

foreach ($e in $entries) {
    $dim = if ($e.Size -ge 256) { 0 } else { $e.Size }   # 0 表示 256
    $bw.Write([byte]$dim)
    $bw.Write([byte]$dim)
    $bw.Write([byte]0)       # colorCount（32bpp 时为 0）
    $bw.Write([byte]0)       # reserved
    $bw.Write([uint16]1)     # planes
    $bw.Write([uint16]32)    # bitCount
    $bw.Write([uint32]$e.Data.Length)
    $bw.Write([uint32]$offset)
    $offset += $e.Data.Length
}

foreach ($e in $entries) { $bw.Write($e.Data) }

$bw.Flush()
$bytes = $ms.ToArray()
$bw.Dispose()
$ms.Dispose()

$outPath = [System.IO.Path]::GetFullPath($Output)
$outDir = [System.IO.Path]::GetDirectoryName($outPath)
if ($outDir -and -not (Test-Path -LiteralPath $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }
[System.IO.File]::WriteAllBytes($outPath, $bytes)

Write-Host "已写入 $outPath（$($bytes.Length) 字节，$count 个尺寸）"
