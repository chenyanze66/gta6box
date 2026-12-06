Add-Type -AssemblyName System.Drawing
$icoPath = 'D:\Apps\GTA6Box\src\GTA6Box.Client.App\Assets\app.ico'
$siteFiles = 'D:\Apps\GTA6Box\site\files'
New-Item -ItemType Directory -Force -Path $siteFiles | Out-Null
# 32 / 180 / 192 PNG
foreach ($spec in @(@{S=32; N='favicon-32.png'}, @{S=180; N='apple-touch-icon.png'}, @{S=192; N='icon-192.png'})) {
  $ico = New-Object System.Drawing.Icon($icoPath, $spec.S, $spec.S)
  $bmp = $ico.ToBitmap()
  $bmp.Save((Join-Path $siteFiles $spec.N), [System.Drawing.Imaging.ImageFormat]::Png)
  $bmp.Dispose(); $ico.Dispose()
}
# 紧凑 favicon.ico：16/32/48 三帧（DIB）
function Get-DibFrame($bmp) {
  $w = $bmp.Width; $h = $bmp.Height
  $ms = New-Object System.IO.MemoryStream; $bw = New-Object System.IO.BinaryWriter($ms)
  $bw.Write([UInt32]40); $bw.Write([Int32]$w); $bw.Write([Int32]($h*2))
  $bw.Write([UInt16]1); $bw.Write([UInt16]32); $bw.Write([UInt32]0)
  $bw.Write([UInt32]($w*$h*4)); $bw.Write([Int32]0); $bw.Write([Int32]0)
  $bw.Write([UInt32]0); $bw.Write([UInt32]0)
  for ($y = $h-1; $y -ge 0; $y--) { for ($x = 0; $x -lt $w; $x++) {
    $c = $bmp.GetPixel($x,$y); $bw.Write([byte]$c.B); $bw.Write([byte]$c.G); $bw.Write([byte]$c.R); $bw.Write([byte]$c.A) } }
  $zero = New-Object byte[] ([int][math]::Ceiling($w/32.0)*4)
  for ($y = 0; $y -lt $h; $y++) { $bw.Write($zero) }
  $bw.Flush(); $d = $ms.ToArray(); $bw.Dispose(); $ms.Dispose(); return $d
}
$frames = @()
foreach ($s in @(16,32,48)) {
  $ico = New-Object System.Drawing.Icon($icoPath, $s, $s); $bmp = $ico.ToBitmap()
  $frames += ,@{ Size = $s; Data = (Get-DibFrame $bmp) }
  $bmp.Dispose(); $ico.Dispose()
}
$out = Join-Path $siteFiles 'favicon.ico'
$fs = [System.IO.File]::Create($out); $bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$frames.Count)
$offset = 6 + 16 * $frames.Count
foreach ($f in $frames) {
  $bw.Write([byte]$f.Size); $bw.Write([byte]$f.Size); $bw.Write([byte]0); $bw.Write([byte]0)
  $bw.Write([UInt16]1); $bw.Write([UInt16]32)
  $bw.Write([UInt32]$f.Data.Length); $bw.Write([UInt32]$offset); $offset += $f.Data.Length
}
foreach ($f in $frames) { $bw.Write([byte[]]$f.Data) }
$bw.Flush(); $bw.Dispose(); $fs.Dispose()
Get-ChildItem $siteFiles -Filter '*icon*' | ForEach-Object { '  ' + $_.Name + '  ' + [math]::Round($_.Length/1KB,1) + ' KB' }
Get-Item $out | ForEach-Object { '  ' + $_.Name + '  ' + [math]::Round($_.Length/1KB,1) + ' KB' }