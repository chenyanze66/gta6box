# 安装根校验：顶层只允许一个主 exe，其它 exe 一律视为测试产物落错位置。
# 触发背景：2026-12-12 20:52 旧壳产物 gta6box-shell.exe 落进 D:\GTA6Box，20:58 程序自建了指向它的桌面快捷方式。
# 退出码 = 多出来的 exe 数量（0 = 干净）。
param(
    [string]$Root = 'D:\GTA6Box',
    [string]$MainExe = 'GTA6Box.exe'
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

if (-not (Test-Path $Root)) {
    Write-Host ('[install] 安装根不存在：' + $Root)
    exit 0
}

$exes = @(Get-ChildItem $Root -File -Filter *.exe -ErrorAction SilentlyContinue)
Write-Host ('[install] 安装根 ' + $Root + ' 顶层 exe 共 ' + $exes.Count + ' 个')
foreach ($e in $exes) {
    $mark = '  允许'
    if ($e.Name -ne $MainExe) { $mark = '  多余' }
    Write-Host ('  ' + $mark + '  ' + $e.Name + '  ' + $e.Length + ' B  ' + $e.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss'))
}

$main = @($exes | Where-Object { $_.Name -eq $MainExe })
if ($main.Count -eq 0) {
    Write-Host ('[install] 缺主 exe ' + $MainExe)
    exit 1
}

# 主 exe 判据不按体积（旧壳 67MB、WPF self-contained 148MB，体积会变）：认 PE 头 MZ
function Test-Pe([string]$path) {
    try {
        $fs = [IO.File]::OpenRead($path)
        try {
            $hdr = New-Object byte[] 2
            $null = $fs.Read($hdr, 0, 2)
        } finally { $fs.Dispose() }
        return ($hdr[0] -eq 0x4D -and $hdr[1] -eq 0x5A)
    } catch { return $false }
}
if (-not (Test-Pe $main[0].FullName)) {
    Write-Host ('[install] 主 exe 不是有效 PE：' + $main[0].FullName)
    exit 1
}
Write-Host ('[install] 主 exe PE 头有效：' + $MainExe + ' ' + $main[0].Length + ' B')

$extra = @($exes | Where-Object { $_.Name -ne $MainExe })
if ($extra.Count -gt 0) {
    Write-Host ('[install] 安装根有多余 exe：' + (($extra | ForEach-Object { $_.Name }) -join ', '))
    Write-Host '[install] 测试/预览产物不许落在安装根；请清掉后再发布'
    exit $extra.Count
}
Write-Host '[install] 安装根干净：顶层只有主 exe'
exit 0
