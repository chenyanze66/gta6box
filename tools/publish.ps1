# 一键发布：payload -> 服务端目录 + manifest + 离线完整包
param(
    [string]$PayloadDir = 'D:\Apps\Darner',
    [string]$Version = (Get-Date).ToString('yyyy.MM.dd.HHmm'),
    [Parameter(Mandatory)][string]$FilesDir,
    [Parameter(Mandatory)][string]$BaseUrl,
    [string]$OutDir = 'E:\GTA6Box-work\publish',
    [string]$Exclude = '*.log,*.md,*.torrent',
    [string]$ExcludePath = 'VIctory-RTX/darner.exe',
    [switch]$SkipZip
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$repo = Split-Path $PSScriptRoot -Parent
Write-Host '[1/4] 构建'
dotnet build (Join-Path $repo 'GTA6Box.sln') -c Release --nologo -v q | Out-Null
if ($LASTEXITCODE -ne 0) { throw '构建失败' }
$exe = Join-Path $repo 'src\GTA6Box.Cli\bin\Release\net8.0\gta6box.exe'
$shell = Join-Path $repo 'src\GTA6Box.Client.App\bin\Release\net8.0-windows\gta6box-shell.exe'

Write-Host '[2/4] 生成 manifest'
$manifest = Join-Path $FilesDir 'manifest.json'
New-Item -ItemType Directory -Force -Path $FilesDir | Out-Null
& $exe pack --src $PayloadDir --version $Version --out $manifest --base-url $BaseUrl --exclude $Exclude --exclude-path $ExcludePath | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'pack 失败' }
$m = Get-Content $manifest -Raw | ConvertFrom-Json
Write-Host ('     ' + $m.files.Count + ' 个文件 / ' + [math]::Round($m.total_bytes/1MB,1) + ' MB')

Write-Host '[3/4] 复制 payload 到发布目录'
$payloadOut = Join-Path (Join-Path $FilesDir 'payload') $Version
New-Item -ItemType Directory -Force -Path $payloadOut | Out-Null
& robocopy $PayloadDir $payloadOut /E /NFL /NDL /NJH /NJS /NP /XF *.log *.md *.torrent | Out-Null
if ($LASTEXITCODE -ge 8) { throw ('robocopy 失败 ' + $LASTEXITCODE) }
$dropped = Join-Path $payloadOut 'VIctory-RTX\darner.exe'
if (Test-Path $dropped) { Remove-Item $dropped -Force }

if ($SkipZip) {
    Write-Host '[4/4] 跳过离线包'
} else {
    Write-Host '[4/4] 打离线完整包'
    New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
    $stage = Join-Path $OutDir ('.stage-' + $Version)
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Copy-Item $payloadOut (Join-Path $stage 'payload') -Recurse
    Copy-Item $manifest (Join-Path $stage 'manifest.json')
    Copy-Item $shell (Join-Path $stage 'gta6box-shell.exe')
    @(
        'GTA6Box 离线包 ' + $Version,
        '',
        '1. 把本目录放到任意位置（例如 D:\GTA6Box）',
        '2. 先把 payload 解到 D:\GTA6Box\versions\' + $Version,
        '3. 双击 gta6box-shell.exe（首次会显示面板，之后常驻托盘）',
        '',
        '服务端地址写在 data\config.json 的 Server 字段。'
    ) | Set-Content (Join-Path $stage 'README.txt') -Encoding UTF8
    $zip = Join-Path $OutDir ('GTA6Box-' + $Version + '-full.zip')
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -CompressionLevel Optimal
    Remove-Item $stage -Recurse -Force
    $zipSize = [math]::Round((Get-Item $zip).Length/1MB,1)
    Write-Host ('     离线包: ' + $zip + ' (' + $zipSize + ' MB)')
}

Write-Host ''
Write-Host '发布完成：'
Write-Host ('  manifest : ' + $manifest)
Write-Host ('  payload  : ' + $payloadOut)
Write-Host ('  base-url : ' + $BaseUrl)
