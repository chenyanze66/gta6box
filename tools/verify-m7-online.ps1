# 管理后台：线上双块验证（真实域名）
param([string]$Domain = 'https://chuanpiao.ltd/gta6', [string]$Key = 'C:\Users\Administrator\.ssh\id_ed25519_ecs', [string]$Srv = 'root@116.62.43.112')
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }
$PSDefaultParameterValues['Get-Content:Encoding'] = 'UTF8'

$repo = Split-Path $PSScriptRoot -Parent
$client = Join-Path $repo 'src\GTA6Box.Client\bin\Release\net8.0\gta6box-client.exe'
$token = (ssh -i $Key $Srv 'grep ADMIN_TOKEN /opt/gta6/.env | cut -d= -f2').Trim()
if (-not $token) { Write-Host '拿不到线上 token'; exit 1 }
$H = @{ 'X-Admin-Token' = $token }

function GetJson([string]$url){
    $resp = Invoke-WebRequest -Uri $url -UseBasicParsing
    return ([Text.Encoding]::UTF8.GetString($resp.RawContentStream.ToArray()) | ConvertFrom-Json)
}
function PostJson([string]$url, $body, [hashtable]$headers){
    $json = if ($null -eq $body) { '{}' } else { $body | ConvertTo-Json -Depth 8 }
    $a = @{ Uri = $url; Method = 'Post'; ContentType = 'application/json; charset=utf-8';
            Body = [Text.Encoding]::UTF8.GetBytes($json); UseBasicParsing = $true }
    if ($headers) { $a.Headers = $headers }
    $resp = Invoke-WebRequest @a
    return ([Text.Encoding]::UTF8.GetString($resp.RawContentStream.ToArray()) | ConvertFrom-Json)
}
function RunClient([string[]]$a){
    $ErrorActionPreference = 'Continue'
    $out = & $client @a 2>&1
    $script:lastCode = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    return ([string]::Join([Environment]::NewLine, @($out | ForEach-Object { "$_" })))
}
function Gunzip([byte[]]$bytes){
    $ms = New-Object IO.MemoryStream(,$bytes)
    $gz = New-Object IO.Compression.GZipStream($ms, [IO.Compression.CompressionMode]::Decompress)
    (New-Object IO.StreamReader($gz, [Text.Encoding]::UTF8)).ReadToEnd()
}

$pass = 0; $fail = 0
function Check([string]$name, [bool]$ok, [string]$detail) {
    if ($ok) { $script:pass++; Write-Host ('  PASS  ' + $name) }
    else { $script:fail++; Write-Host ('  FAIL  ' + $name + '  ->  ' + $detail) -ForegroundColor Red }
}

Write-Host '[A1] 线上只读接口'
$ov = GetJson ($Domain + '/api/overview')
Check 'overview.latest=1.2.0' ($ov.latest -eq '1.2.0') ('latest=' + $ov.latest)
Check 'overview.devices>=2' ($ov.devices -ge 2) ('devices=' + $ov.devices)
Check 'overview 有 rollout 对象' ([bool]$ov.rollout.mode) '没有 rollout'
Check 'overview 有覆盖率字段' ($null -ne $ov.coverage) '没有 coverage'
$dev = GetJson ($Domain + '/api/devices?page=1&size=10')
Check 'devices 有数据' ($dev.total -ge 2) ('total=' + $dev.total)
$ver = GetJson ($Domain + '/api/versions')
Check 'versions 含 1.2.0 且最新' ([bool]($ver.items | Where-Object { $_.version -eq '1.2.0' -and $_.latest })) '版本不对'
Check 'versions 有多个历史版本' (@($ver.items).Count -ge 2) ('count=' + @($ver.items).Count)
$ev = GetJson ($Domain + '/api/events?size=20')
Check 'events 有数据' ($ev.total -ge 1) ('total=' + $ev.total)
$hf = GetJson ($Domain + '/api/health/full')
Check 'health/full token 已配置' ($hf.admin_configured -eq $true) 'token 未生效'
Check 'health/full 磁盘可用' ($hf.disk_total -gt 0) '没有磁盘信息'
$page = Invoke-WebRequest ($Domain + '/') -UseBasicParsing
$html = [Text.Encoding]::UTF8.GetString($page.RawContentStream.ToArray())
Check '线上看板 200' ($page.StatusCode -eq 200 -and $html -match 'GTA6Box 更新管理') ('code=' + $page.StatusCode)

Write-Host '[A2] 线上灰度编排（写接口 + token）'
$bad = $null
try { $null = PostJson ($Domain + '/api/rollout') @{ mode='all'; percent=100 } } catch { $bad = $_.Exception.Response.StatusCode.value__ }
Check '无 token 改灰度 401' ($bad -eq 401) ('status=' + $bad)
$ro = PostJson ($Domain + '/api/rollout') @{ mode='all'; percent=100 } $H
Check '有 token 改灰度成功' ($ro.rollout.mode -eq 'all') ($ro | ConvertTo-Json -Compress)

Write-Host '[B1] 线上诊断包（客户端真跑）'
$root = 'E:\GTA6Box-work\m5\install-real'
if (-not (Test-Path (Join-Path $root 'current.txt'))) { Write-Host '缺少已装根目录，跳过诊断测试'; exit 1 }
$out = RunClient @('update', '--root', $root, '--server', $Domain)
Check '客户端在线更新（已是最新）' ($lastCode -eq 0) ('exit=' + $lastCode + ' ' + $out)
$devFile = Get-Content (Join-Path $root 'data\device.json') -Raw | ConvertFrom-Json
$devId = $devFile.DeviceId
Write-Host ('     设备 ' + $devId)
$null = PostJson ($Domain + '/api/devices/' + $devId + '/diag') @{} $H
$out = RunClient @('update', '--root', $root, '--server', $Domain)
Check '客户端执行诊断指令' ($out -match '诊断包已上传') $out
$diagResp = Invoke-WebRequest ($Domain + '/api/diag/' + $devId) -Headers $H -UseBasicParsing
Check '线上存到诊断包' ($diagResp.StatusCode -eq 200 -and $diagResp.RawContentStream.Length -gt 100) ('bytes=' + $diagResp.RawContentStream.Length)
$text = Gunzip ([byte[]]$diagResp.RawContentStream.ToArray())
Check '诊断包含环境快照与日志' ([bool]($text -match 'GTA6Box 诊断包' -and $text -match 'client.log')) ('len=' + $text.Length)

Write-Host '[B2] 线上撤销 / 恢复 + 收回名额'
$null = PostJson ($Domain + '/api/versions/1.1.0/revoke') @{} $H
$ver2 = GetJson ($Domain + '/api/versions')
Check '1.1.0 已标记撤销' ([bool]($ver2.items | Where-Object { $_.version -eq '1.1.0' -and $_.revoked })) '未标记'
Check '1.2.0 仍是最新且未撤销' ([bool]($ver2.items | Where-Object { $_.version -eq '1.2.0' -and -not $_.revoked })) '1.2.0 受影响'
$null = PostJson ($Domain + '/api/versions/1.1.0/unrevoke') @{} $H
$ver3 = GetJson ($Domain + '/api/versions')
Check '1.1.0 已恢复' ([bool](-not ($ver3.items | Where-Object { $_.version -eq '1.1.0' }).revoked)) '仍撤销'
$null = PostJson ($Domain + '/api/slot/release') @{} $H
$ov2 = GetJson ($Domain + '/api/overview')
Check '收回名额后空闲' ($ov2.slot.busy -eq $false) '仍占用'
$ev2 = GetJson ($Domain + '/api/events?size=50')
$all = ($ev2.items | ForEach-Object { $_.detail }) -join ' | '
Check '审计有撤销记录' ([bool]($all -match '撤销版本 1.1.0')) '没有'
Check '审计有诊断记录' ([bool]($all -match '诊断包')) '没有'

Write-Host ''
Write-Host ('结果: ' + $pass + ' 通过 / ' + $fail + ' 失败')
if ($fail -eq 0) { Write-Host '线上双块验证通过' -ForegroundColor Green } else { Write-Host '线上有失败项' -ForegroundColor Red }
exit $(if ($fail -eq 0) { 0 } else { 1 })
