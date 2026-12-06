# 通过 HTTP 上传 payload / 客户端（不用 scp，走管理接口）
param(
    [Parameter(Mandatory)][ValidateSet('payload','client')][string]$Type,
    [Parameter(Mandatory)][string]$Path,
    [string]$Version = '',
    [string]$Domain = 'https://chuanpiao.ltd/gta6',
    [string]$Token = '',
    [string]$Key = 'C:\Users\Administrator\.ssh\id_ed25519_ecs',
    [string]$Srv = 'root@116.62.43.112'
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

if (-not (Test-Path $Path)) { throw ('文件不存在: ' + $Path) }
if (-not $Token) {
    $Token = (ssh -i $Key $Srv 'grep ADMIN_TOKEN /opt/gta6/.env | cut -d= -f2').Trim()
    if (-not $Token) { throw '拿不到管理 token' }
}

$file = Get-Item $Path
$uri = $Domain.TrimEnd('/') + '/api/admin/upload/' + $Type
if ($Version) { $uri += '?version=' + [uri]::EscapeDataString($Version) }
'上传 ' + $Type + ': ' + $file.Name + ' (' + [math]::Round($file.Length/1MB,1) + ' MB) -> ' + $uri

$bytes = [IO.File]::ReadAllBytes($file.FullName)
$resp = Invoke-WebRequest -Uri $uri -Method Post -Headers @{ 'X-Admin-Token' = $Token } -ContentType 'application/octet-stream' -Body $bytes -UseBasicParsing -TimeoutSec 900
'结果: ' + [Text.Encoding]::UTF8.GetString($resp.RawContentStream.ToArray())
