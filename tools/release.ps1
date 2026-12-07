# 一次性发布：客户端 + 运行环境，同一个版本号
# 用法: tools\release.ps1 -PayloadDir D:\Apps\Larp-payload
param(
    [Parameter(Mandatory)][string]$PayloadDir,
    # 可选：AMD 显卡用的运行环境目录
    [string]$PayloadDirAmd,
    [string]$Version = (Get-Date).ToString('yyyy.MM.dd.HHmm'),
    [string]$Server = 'https://chuanpiao.ltd/gta6',
    [string]$AdminBase = 'https://chuanpiao.ltd/gta6-ops-k7m3x9',
    [string]$Key = 'C:\Users\Administrator\.ssh\id_ed25519_ecs',
    [string]$Srv = 'root@116.62.43.112',
    [string]$SiteFiles = '/opt/memory-sync/nav-site/gta6box/files',
    [switch]$SkipBuild
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$repo = Split-Path $PSScriptRoot -Parent
$dist = Join-Path $repo 'dist\GTA6Box.exe'

if (-not $SkipBuild) {
    Write-Host '[1/6] 构建客户端'
    $out = Join-Path $env:TEMP ('gta6-release-' + $Version)
    if (Test-Path $out) { Remove-Item $out -Recurse -Force }
    dotnet publish (Join-Path $repo 'src\GTA6Box.Client.App\GTA6Box.Client.App.csproj') -c Release -r win-x64 `
        --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true -o $out --nologo -v q | Out-Null
    Copy-Item (Join-Path $out 'gta6box-shell.exe') $dist -Force
}
$ver = (Get-Item $dist).VersionInfo.ProductVersion
if ($ver -notmatch '^\d{4}\.\d{2}\.\d{2}\.\d{4}$') { throw "客户端版本号不合法: $ver" }
$Version = $ver
Write-Host ('     版本: ' + $Version)

Write-Host '[2/6] 打包运行环境'
$zip = Join-Path $env:TEMP ('payload-' + $Version + '.zip')
if (Test-Path $zip) { Remove-Item $zip -Force }
Push-Location $PayloadDir
& 'C:\Program Files\7-Zip\7z.exe' a -tzip -mx=1 $zip '*' -r | Out-Null
Pop-Location
Write-Host ('     ' + [math]::Round((Get-Item $zip).Length/1MB,1) + ' MB')

$tok = (ssh -i $Key $Srv 'grep GTA6_ADMIN_TOKEN /opt/gta6/.env | cut -d= -f2').Trim()
if (-not $tok) { throw '取不到 admin token' }

Write-Host '[3/6] 上传运行环境（同号）'
$r1 = curl.exe -sS --max-time 900 -X POST -H ('X-Admin-Token: ' + $tok) `
    -H 'Content-Type: application/octet-stream' --data-binary ('@' + $zip) `
    ($AdminBase + '/api/admin/upload/payload-archive?version=' + $Version)
$j1 = $r1 | ConvertFrom-Json
if (-not $j1.ok) { throw ('运行环境上传失败: ' + $r1) }
Write-Host ('     ' + $j1.files + ' 文件 / ' + [math]::Round($j1.bytes/1MB,1) + ' MB, zip ' + [math]::Round($j1.archive.size/1MB,1) + ' MB')

Write-Host '[4/6] 上传客户端（同号）'
$r2 = curl.exe -sS --max-time 300 -X POST -H ('X-Admin-Token: ' + $tok) `
    -H 'Content-Type: application/octet-stream' --data-binary ('@' + $dist) `
    ($AdminBase + '/api/admin/upload/client?version=' + $Version)
$j2 = $r2 | ConvertFrom-Json
if (-not $j2.ok) { throw ('客户端上传失败: ' + $r2) }
Write-Host ('     ' + [math]::Round($j2.size/1MB,1) + ' MB，已通知 ' + $j2.kicked + ' 台设备')

if ($PayloadDirAmd) {
    Write-Host '[4.5/6] 打包并上传 AMD 运行环境'
    $zipAmd = Join-Path $env:TEMP ('payload-amd-' + $Version + '.zip')
    if (Test-Path $zipAmd) { Remove-Item $zipAmd -Force }
    Push-Location $PayloadDirAmd
    & 'C:\Program Files\7-Zip\7z.exe' a -tzip -mx=1 $zipAmd '*' -r | Out-Null
    Pop-Location
    $rAmd = curl.exe -sS --max-time 900 -X POST -H ('X-Admin-Token: ' + $tok) -H 'Content-Type: application/octet-stream' --data-binary ('@' + $zipAmd) ($AdminBase + '/api/admin/upload/payload-archive?version=' + $Version + '&variant=amd')
    $jAmd = $rAmd | ConvertFrom-Json
    if (-not $jAmd.ok) { throw ('AMD 运行环境上传失败: ' + $rAmd) }
    Write-Host ('     ' + $jAmd.files + ' 文件, zip ' + [math]::Round($jAmd.archive.size/1MB,1) + ' MB')
}
Write-Host '[5/6] 全员放行 + 官网同步'
$null = Invoke-WebRequest ($AdminBase + '/api/rollout') -Method Post -Headers @{'X-Admin-Token'=$tok} `
    -ContentType 'application/json' -Body ([Text.Encoding]::UTF8.GetBytes('{"mode":"all","percent":100}')) -UseBasicParsing
scp -i $Key $dist ($Srv + ':' + $SiteFiles + '/GTA6Box.exe')
ssh -i $Key $Srv ('chmod 644 ' + $SiteFiles + '/GTA6Box.exe')

Write-Host '[6/6] 校验'
$m = curl.exe -s --max-time 20 ($Server + '/api/latest') | ConvertFrom-Json
if ($m.latest -ne $Version -or $m.client.version -ne $Version) {
    throw ('版本没对齐: latest=' + $m.latest + ' client=' + $m.client.version)
}
Write-Host ('     manifest latest=' + $m.latest + '  client=' + $m.client.version + '  mode=' + $m.mode)
Write-Host ('     压缩包 ' + [math]::Round($m.archive.size/1MB,1) + ' MB / 客户端 ' + [math]::Round($m.client.size/1MB,1) + ' MB')
Write-Host '发布完成'