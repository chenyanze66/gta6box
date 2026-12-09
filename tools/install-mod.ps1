# 通用 MOD 安装器：把 zip 或目录装进当前 larp 版本的 mods，带备份与校验
param([Parameter(Mandatory=$true)][string]$Source, [string]$Root = 'D:\GTA6Box')
$ErrorActionPreference = 'Stop'
$cur = (Get-Content (Join-Path $Root 'current.txt') -Raw).Trim()
$dst = Join-Path $Root ('versions\' + $cur)
if (-not (Test-Path $dst)) { throw ('版本目录不存在: ' + $dst) }
$mods = Join-Path $dst 'mods'
New-Item -ItemType Directory -Force -Path $mods | Out-Null
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$backup = Join-Path $Root ('mods-backup\' + $stamp)
New-Item -ItemType Directory -Force -Path $backup | Out-Null
$work = $Source
if (Test-Path $Source -PathType Leaf) {
    $work = Join-Path $env:TEMP ('mod-' + $stamp)
    if (Test-Path $work) { Remove-Item $work -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $work | Out-Null
    & 'C:\Program Files\7-Zip\7z.exe' x $Source ('-o' + $work) -y | Out-Null
    Write-Host ('已解包到 ' + $work)
}
$suspect = Get-ChildItem $work -Recurse -File -Include *.exe,*.bat,*.cmd,*.ps1,*.vbs -ErrorAction SilentlyContinue
if ($suspect) { Write-Host '包含可执行文件，请先确认来源：'; $suspect | ForEach-Object { Write-Host ('  ' + $_.FullName.Replace($work,'')) } }
if (Test-Path $mods) { Copy-Item (Join-Path $mods '*') $backup -Recurse -Force -ErrorAction SilentlyContinue }
$binSrc = Join-Path $work 'bin'
if (Test-Path $binSrc) { Copy-Item (Join-Path $binSrc '*') (Join-Path $dst 'bin') -Recurse -Force; Write-Host '已复制 bin' }
$modSrc = Join-Path $work 'mods'
if (Test-Path $modSrc) { Copy-Item (Join-Path $modSrc '*') $mods -Recurse -Force; Write-Host '已复制 mods' }
else { Copy-Item (Join-Path $work '*') $mods -Recurse -Force; Write-Host '已复制全部到 mods' }
Write-Host ('完成。目标版本 ' + $cur)
Write-Host ('备份位置 ' + $backup)