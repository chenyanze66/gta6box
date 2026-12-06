Add-Type -AssemblyName System.Drawing
$src = 'D:\Apps\GTA6Box\src\GTA6Box.Client.App\Assets\panel-src.bin'
$img = [System.Drawing.Image]::FromFile($src)
# 画面用 4:3 竖裁（照片放在右侧，不铺满）
$W = 1200; $H = 900
$scale = [Math]::Max($W / $img.Width, $H / $img.Height)
$sw = [int]($W / $scale); $sh = [int]($H / $scale)
$sx = [int](($img.Width - $sw) / 2); $sy = [int](($img.Height - $sh) * 0.42)
$bmp = New-Object System.Drawing.Bitmap $W, $H
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
$g.DrawImage($img, (New-Object System.Drawing.Rectangle 0,0,$W,$H), (New-Object System.Drawing.Rectangle $sx,$sy,$sw,$sh), [System.Drawing.GraphicsUnit]::Pixel)
$g.Dispose(); $img.Dispose()
$enc = [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object { $_.MimeType -eq 'image/jpeg' }
$prm = New-Object System.Drawing.Imaging.EncoderParameters 1
$prm.Param[0] = New-Object System.Drawing.Imaging.EncoderParameter ([System.Drawing.Imaging.Encoder]::Quality), 88
$out = 'D:\Apps\GTA6Box\site\files\hero-art.jpg'
$bmp.Save($out, $enc, $prm); $bmp.Dispose()
'hero-art.jpg: ' + [math]::Round((Get-Item $out).Length/1KB,0) + ' KB ' + $W + 'x' + $H