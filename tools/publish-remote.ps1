# 把 payload 发布到线上服务器（本地打包 + scp + 远端解包）
param(
    [Parameter(Mandatory)][string]$PayloadDir,
    [string]$Version = (Get-Date).ToString('yyyy.MM.dd.HHmm'),
    [string]$Domain = 'https://chuanpiao.ltd/gta6',
    [string]$Key = 'C:\Users\Administrator\.ssh\id_ed25519_ecs',
    [string]$Srv = 'root@116.62.43.112',
    [string]$RemoteFiles = '/opt/gta6/files'
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$repo = Split-Path $PSScriptRoot -Parent
$exe = Join-Path $repo 'src\GTA6Box.Cli\bin\Release\net8.0\gta6box.exe'
$work = 'E:\GTA6Box-work\m4-publish'
New-Item -ItemType Directory -Force -Path $work | Out-Null

Write-Host '[1/4] 生成 manifest（绝对 URL 指向线上域名）'
$manifest = Join-Path $work 'manifest.json'
$clientExe = 'D:\Apps\GTA6Box\dist\GTA6Box.exe'
# 客户端版本从 exe 自身读（构建时间戳），读不到才退回本次发布版本号
$clientVersion = $Version
try {
    $v = (Get-Item $clientExe).VersionInfo.ProductVersion
    if ($v -match '^\d{4}\.\d{2}\.\d{2}\.\d{4}') { $clientVersion = $v }
} catch { }
$clientArg = @()
if (Test-Path $clientExe) {
    $clientArg = @('--client-exe', $clientExe, '--client-version', $clientVersion, '--client-url-base', $Domain)
}
& $exe pack --src $PayloadDir --version $Version --out $manifest --base-url ($Domain + '/f/' + $Version) --exclude '*.log,*.md,*.torrent' @clientArg | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'pack 失败' }
$m = Get-Content $manifest -Raw | ConvertFrom-Json
Write-Host ('     ' + $m.files.Count + ' 个文件 / ' + [math]::Round($m.total_bytes/1MB,1) + ' MB')

Write-Host '[2/4] 打包 payload'
$tar = Join-Path $work ('payload-' + $Version + '.tar.gz')
if (Test-Path $tar) { Remove-Item $tar -Force }
tar -czf $tar -C $PayloadDir --exclude='*.log' --exclude='*.md' .
if ($LASTEXITCODE -ne 0) { throw 'tar 失败' }
Write-Host ('     ' + [math]::Round((Get-Item $tar).Length/1MB,1) + ' MB')

Write-Host '[3/4] 上传'
scp -i $Key $tar ($Srv + ':/tmp/gta6-payload.tar.gz')
scp -i $Key $manifest ($Srv + ':/tmp/gta6-manifest.json')
if (Test-Path $clientExe) {
    $remoteClient = $RemoteFiles + '/client/GTA6Box.exe'
    ssh -i $Key $Srv ("mkdir -p " + $RemoteFiles + "/client")
    scp -i $Key $clientExe ($Srv + ':' + $remoteClient)
    '     客户端已上传: ' + $remoteClient
}
if ($LASTEXITCODE -ne 0) { throw 'scp 失败' }

$remote = @'
set -euo pipefail
V=__VER__
F=__FILES__
mkdir -p $F/payload/$V
rm -rf $F/payload/$V/*
tar -xzf /tmp/gta6-payload.tar.gz -C $F/payload/$V
mv /tmp/gta6-manifest.json $F/manifest.json
rm -f /tmp/gta6-payload.tar.gz
du -sh $F/payload/$V
'@
$remote = $remote.Replace('__VER__', $Version).Replace('__FILES__', $RemoteFiles)
$b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($remote))
ssh -i $Key $Srv "echo $b64 | base64 -d > /tmp/gta6-pub.sh && bash /tmp/gta6-pub.sh"
if ($LASTEXITCODE -ne 0) { throw '远端解包失败' }

Write-Host '[4/4] 验证线上 manifest'
$live = Invoke-RestMethod -Uri ($Domain + '/api/latest') -TimeoutSec 20
Write-Host ('     latest=' + $live.latest + ' files=' + $live.files.Count)
Write-Host ('     url[0]=' + $live.files[0].url)
