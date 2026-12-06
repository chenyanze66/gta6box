Add-Type -AssemblyName System.Drawing
$src = 'D:\Apps\GTA6Box\src\GTA6Box.Client.App\Assets\panel-src.bin'
$img = [System.Drawing.Image]::FromFile($src)
'源: ' + $img.Width + 'x' + $img.Height
# 裁 21:9 横幅（1920x820），纵向取景压在人脸上
$W = 1920; $H = 820
$scale = [Math]::Max($W / $img.Width, $H / $img.Height)
$sw = [int]($W / $scale); $sh = [int]($H / $scale)
$sx = [int](($img.Width - $sw) / 2); $sy = [int](($img.Height - $sh) * 0.48)
$bmp = New-Object System.Drawing.Bitmap $W, $H
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
$g.DrawImage($img, (New-Object System.Drawing.Rectangle 0,0,$W,$H), (New-Object System.Drawing.Rectangle $sx,$sy,$sw,$sh), [System.Drawing.GraphicsUnit]::Pixel)
$g.Dispose(); $img.Dispose()
$enc = [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object { $_.MimeType -eq 'image/jpeg' }
$prm = New-Object System.Drawing.Imaging.EncoderParameters 1
$prm.Param[0] = New-Object System.Drawing.Imaging.EncoderParameter ([System.Drawing.Imaging.Encoder]::Quality), 86
$out = 'D:\Apps\GTA6Box\site\files\hero.jpg'
$bmp.Save($out, $enc, $prm); $bmp.Dispose()
'hero.jpg: ' + [math]::Round((Get-Item $out).Length/1KB,0) + ' KB  ' + $W + 'x' + $H
# 小屏用较小尺寸，省流量
$img2 = [System.Drawing.Image]::FromFile($src)
$W2 = 960; $H2 = 560; $scale2 = [Math]::Max($W2 / $img2.Width, $H2 / $img2.Height)
$sw2 = [int]($W2 / $scale2); $sh2 = [int]($H2 / $scale2)
$sx2 = [int](($img2.Width - $sw2) / 2); $sy2 = [int](($img2.Height - $sh2) * 0.38)
$b2 = New-Object System.Drawing.Bitmap $W2, $H2
$g2 = [System.Drawing.Graphics]::FromImage($b2)
$g2.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$g2.DrawImage($img2, (New-Object System.Drawing.Rectangle 0,0,$W2,$H2), (New-Object System.Drawing.Rectangle $sx2,$sy2,$sw2,$sh2), [System.Drawing.GraphicsUnit]::Pixel)
$g2.Dispose(); $img2.Dispose()
$out2 = 'D:\Apps\GTA6Box\site\files\hero-mobile.jpg'
$b2.Save($out2, $enc, $prm); $b2.Dispose()
'hero-mobile.jpg: ' + [math]::Round((Get-Item $out2).Length/1KB,0) + ' KB  ' + $W2 + 'x' + $H2