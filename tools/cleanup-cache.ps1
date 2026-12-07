# 清理客户端缓存：半截下载、解压临时目录、旧版本目录
# 用法：
#   tools\cleanup-cache.ps1                    只看不删（打印可回收空间）
#   tools\cleanup-cache.ps1 -Apply             执行清理
#   tools\cleanup-cache.ps1 -Root D:\GTA6Box -Apply   指定安装目录
param([string]$Root = 'D:\GTA6Box', [switch]$Apply)
$ErrorActionPreference = 'SilentlyContinue'
$cur = (Get-Content (Join-Path $Root 'current.txt') -Raw).Trim()
Write-Host ('安装目录: ' + $Root)
Write-Host ('当前版本: ' + $cur)

$freed = 0
# 1) 半截下载：data\update\*.part / *.zip
$upd = Join-Path $Root 'data\update'
if (Test-Path $upd) {
    Get-ChildItem $upd -File | Where-Object { $_.Name -like '*.part' -or $_.Name -like '*.zip' } | ForEach-Object {
        if ($_.Name -notlike ($cur + '.zip*')) {
            $freed += $_.Length
            Write-Host ('  半截下载 ' + $_.Name + '  ' + [math]::Round($_.Length/1MB,1) + ' MB')
            if ($Apply) { Remove-Item $_.FullName -Force }
        }
    }
}

# 2) 解压临时目录 versions\<ver>.tmp
$vers = Join-Path $Root 'versions'
if (Test-Path $vers) {
    Get-ChildItem $vers -Directory | Where-Object { $_.Name -like '*.tmp' } | ForEach-Object {
        $sz = (Get-ChildItem $_.FullName -Recurse -File | Measure-Object Length -Sum).Sum
        $freed += $sz
        Write-Host ('  解压临时 ' + $_.Name + '  ' + [math]::Round($sz/1MB,1) + ' MB')
        if ($Apply) { Remove-Item $_.FullName -Recurse -Force }
    }
}

# 3) 旧版本目录：保留当前版 + 上一个
if (Test-Path $vers) {
    $dirs = Get-ChildItem $vers -Directory | Where-Object { $_.Name -notlike '*.tmp' } | Sort-Object Name -Descending
    $keep = @($dirs | Select-Object -First 2 | ForEach-Object { $_.Name })
    if ($cur) { $keep += $cur }
    $dirs | Where-Object { $keep -notcontains $_.Name } | ForEach-Object {
        $sz = (Get-ChildItem $_.FullName -Recurse -File | Measure-Object Length -Sum).Sum
        $freed += $sz
        Write-Host ('  旧版本 ' + $_.Name + '  ' + [math]::Round($sz/1MB,1) + ' MB')
        if ($Apply) { Remove-Item $_.FullName -Recurse -Force }
    }
}

if ($freed -eq 0) { Write-Host '没有可清理的内容' }
elseif ($Apply) { Write-Host ('已释放 ' + [math]::Round($freed/1MB,1) + ' MB') }
else { Write-Host ('可释放 ' + [math]::Round($freed/1MB,1) + ' MB（加 -Apply 执行）') }
