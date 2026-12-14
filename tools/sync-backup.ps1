# 服务器只留「最新 + 初版」，其余先备份到本机再删除
param(
    [string]$Domain = 'https://chuanpiao.ltd/gta6',
    [string]$Baseline = '1.2.0',
    [string]$BackupRoot = 'D:\GTA6Box-backup',
    [string]$Key = 'C:\Users\Administrator\.ssh\id_ed25519_ecs',
    [string]$Srv = 'root@116.62.43.112',
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

function Remote([string]$cmd) { (ssh -i $Key $Srv $cmd) -join [Environment]::NewLine }
function RemoteLines([string]$cmd) {
    @(ssh -i $Key $Srv $cmd) | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' }
}

$tok = (ssh -i $Key $Srv 'grep GTA6_ADMIN_TOKEN /opt/gta6/.env | cut -d= -f2').Trim()
if (-not $tok) { throw 'no admin token' }
$o = Invoke-WebRequest ($Domain.TrimEnd('/') + '/api/versions') -Headers @{'X-Admin-Token'=$tok} -UseBasicParsing
$j = [Text.Encoding]::UTF8.GetString($o.RawContentStream.ToArray()) | ConvertFrom-Json
$latest = $j.latest
# A19: server keeps latest + two previous dated versions + baseline; mirror that here
$dated = @($j.items | ForEach-Object { $_.version } | Where-Object { $_ -match '^\d{4}\.\d{2}\.\d{2}\.\d{4}$' } | Sort-Object -Descending)
$recent = @($dated | Where-Object { $_ -ne $latest } | Select-Object -First 2)
$keep = @(@($latest, $Baseline) + $recent) | Where-Object { $_ } | Select-Object -Unique
'最新: ' + $latest + '   初版: ' + $Baseline
'保留: ' + ($keep -join ', ')
if ($DryRun) { '（dry-run：只列出，不动文件）' }
New-Item -ItemType Directory -Force -Path $BackupRoot | Out-Null

# ---- payload ----
$remoteVersions = @(RemoteLines 'ls -1 /opt/gta6/files/payload')
'--- payload: ' + ($remoteVersions -join ', ')
foreach ($v in $remoteVersions) {
    if ($keep -contains $v) { '  保留 ' + $v; continue }
    $remoteSize = [int64]((Remote ("du -sb /opt/gta6/files/payload/$v | cut -f1")).Trim())
    $remoteCount = [int]((Remote ("find /opt/gta6/files/payload/$v -type f | wc -l")).Trim())
    '  备份 ' + $v + '  (' + $remoteCount + ' 文件 / ' + [math]::Round($remoteSize/1MB,1) + ' MB)'
    if ($DryRun) { continue }
    $localDir = Join-Path $BackupRoot ('payload\' + $v)
    if (Test-Path $localDir) { Remove-Item $localDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path (Split-Path $localDir) | Out-Null
    scp -i $Key -r ($Srv + ':/opt/gta6/files/payload/' + $v) $localDir | Out-Null
    $localSize = (Get-ChildItem $localDir -Recurse -File | Measure-Object Length -Sum).Sum
    $localCount = @(Get-ChildItem $localDir -Recurse -File).Count
    if ($localCount -ne $remoteCount) { throw ('备份文件数不符 ' + $v + ': ' + $localCount + ' vs ' + $remoteCount) }
    Remote ('rm -rf /opt/gta6/files/payload/' + $v) | Out-Null
    '    -> 已备份并删除（本地校验 ' + $localCount + ' 文件 / ' + [math]::Round($localSize/1MB,1) + ' MB）'
}

# ---- client ----
$remoteClients = @(RemoteLines 'ls -1 /opt/gta6/files/client')
'--- client: ' + ($remoteClients -join ', ')
$latestClientName = [IO.Path]::GetFileName($j.client.url)
foreach ($f in $remoteClients) {
    if ($f -eq $latestClientName) { '  保留 ' + $f; continue }
    '  备份 ' + $f
    if ($DryRun) { continue }
    $localDir = Join-Path $BackupRoot 'client'
    New-Item -ItemType Directory -Force -Path $localDir | Out-Null
    scp -i $Key ($Srv + ':/opt/gta6/files/client/' + $f) (Join-Path $localDir $f) | Out-Null
    $local = Get-Item (Join-Path $localDir $f)
    $remoteSize = [int64](Remote ("stat -c%s /opt/gta6/files/client/$f"))
    if ($local.Length -ne $remoteSize) { throw ('备份大小不符 ' + $f) }
    Remote ('rm -f /opt/gta6/files/client/' + $f) | Out-Null
    '    -> 已备份并删除'
}

'--- 服务器现状'
Remote 'du -sh /opt/gta6/files/payload/* /opt/gta6/files/client/* 2>/dev/null; du -sh /opt/gta6/files'
'--- 本机备份'
if (Test-Path $BackupRoot) {
    Get-ChildItem $BackupRoot -Directory | ForEach-Object {
        $s = (Get-ChildItem $_.FullName -Recurse -File | Measure-Object Length -Sum)
        '  ' + $_.Name + '  ' + $s.Count + ' 文件  ' + [math]::Round($s.Sum/1MB,1) + ' MB'
    }
}
