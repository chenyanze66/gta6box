# 块B 验证：写操作（撤销/恢复/重试/收回名额/抓诊断）+ 诊断包回收 + 审计
param([int]$Port = 8772, [string]$Root = 'E:\GTA6Box-work\m7b')
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }
$PSDefaultParameterValues['Get-Content:Encoding'] = 'UTF8'

$repo = Split-Path $PSScriptRoot -Parent
$server = Join-Path $repo 'server'
$client = Join-Path $repo 'src\GTA6Box.Client\bin\Release\net8.0\gta6box-client.exe'
$base = 'http://127.0.0.1:' + $Port
$token = 'test-admin-token-123'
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
function RunClient([string[]]$argList){
    $ErrorActionPreference = 'Continue'
    $out = & $client @argList 2>&1
    $script:lastCode = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    return ([string]::Join([Environment]::NewLine, @($out | ForEach-Object { "$_" })))
}
function Gunzip([byte[]]$bytes){
    $ms = New-Object IO.MemoryStream(,$bytes)
    $gz = New-Object IO.Compression.GZipStream($ms, [IO.Compression.CompressionMode]::Decompress)
    $reader = New-Object IO.StreamReader($gz, [Text.Encoding]::UTF8)
    return $reader.ReadToEnd()
}

Get-CimInstance Win32_Process -Filter "Name='python.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -like ('*uvicorn*' + $Port + '*') } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Start-Sleep -Milliseconds 400
if (Test-Path $Root) { for ($i = 0; $i -lt 5; $i++) { try { Remove-Item $Root -Recurse -Force -ErrorAction Stop; break } catch { Start-Sleep -Milliseconds 300 } } }
New-Item -ItemType Directory -Force -Path $Root | Out-Null
$dataDir = Join-Path $Root 'data'; $filesDir = Join-Path $Root 'files'; $payload = Join-Path $Root 'payload'
New-Item -ItemType Directory -Force -Path $dataDir, $filesDir, (Join-Path $payload 'v1') | Out-Null

$pass = 0; $fail = 0
function Check([string]$name, [bool]$ok, [string]$detail) {
    if ($ok) { $script:pass++; Write-Host ('  PASS  ' + $name) }
    else { $script:fail++; Write-Host ('  FAIL  ' + $name + '  ->  ' + $detail) -ForegroundColor Red }
}

Write-Host '[0] payload + 服务'
$r = New-Object Random(9)
$b1 = New-Object byte[] 1048576; $r.NextBytes($b1)
[IO.File]::WriteAllBytes((Join-Path $payload 'v1\darner.exe'), $b1)
[IO.File]::WriteAllBytes((Join-Path $payload 'v1\game.dll'), (New-Object byte[] 262144))
& (Join-Path $repo 'tools\publish-local.ps1') -PayloadDir (Join-Path $payload 'v1') -Version '1.0.0' -FilesDir $filesDir -BaseUrl ($base + '/f/1.0.0') | Out-Null
$env:GTA6_DATA_DIR = $dataDir; $env:GTA6_FILES_DIR = $filesDir; $env:GTA6_ADMIN_TOKEN = $token; $env:GTA6_RATE_KBPS = '0'
$srv = Start-Process -FilePath 'python' -ArgumentList @('-m','uvicorn','app:app','--host','127.0.0.1','--port',"$Port",'--log-level','warning') -WorkingDirectory $server -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $Root 'o.log') -RedirectStandardError (Join-Path $Root 'e.log')
$ok = $false
for ($i = 0; $i -lt 60; $i++) { try { if ((GetJson ($base + '/health')).ok) { $ok = $true; break } } catch { }; Start-Sleep -Milliseconds 300 }
Check '服务端启动' $ok '见 e.log'
$null = PostJson ($base + '/api/rollout') @{ mode='all'; percent=100 } $H

Write-Host '[1] 客户端装上 1.0.0'
$rootA = Join-Path $Root 'install-a'
$out = RunClient @('update', '--root', $rootA, '--server', $base)
Check '首次安装成功' ($lastCode -eq 0) ('exit=' + $lastCode + ' ' + $out)
Check 'current=1.0.0' (((Get-Content (Join-Path $rootA 'current.txt') -Raw).Trim()) -eq '1.0.0') '指针不对'
Check '客户端写了 client.log' (Test-Path (Join-Path $rootA 'logs\client.log')) '没有 client.log'
$dev = Get-Content (Join-Path $rootA 'data\device.json') -Raw | ConvertFrom-Json
$devId = $dev.DeviceId
Check '拿到设备 ID' ($devId -like 'dev_*') $devId

Write-Host '[2] L1 摘要随上报'
$det = GetJson ($base + '/api/devices/' + $devId)
Check '详情里有 summary' ([bool](@($det.reports) | Where-Object { $_.summary -and $_.summary.Length -gt 0 })) 'summary 为空'

Write-Host '[3] 抓诊断包（写接口 + token）'
$bad = $null
try { $null = PostJson ($base + '/api/devices/' + $devId + '/diag') @{} } catch { $bad = $_.Exception.Response.StatusCode.value__ }
Check '无 token 抓诊断 401' ($bad -eq 401) ('status=' + $bad)
$null = PostJson ($base + '/api/devices/' + $devId + '/diag') @{} $H
$out = RunClient @('update', '--root', $rootA, '--server', $base)
Check '客户端执行了诊断指令' ($out -match '诊断包已上传') $out
$diagResp = Invoke-WebRequest ($base + '/api/diag/' + $devId) -Headers $H -UseBasicParsing
Check '服务端存了诊断包' ($diagResp.StatusCode -eq 200 -and $diagResp.RawContentStream.Length -gt 100) ('bytes=' + $diagResp.RawContentStream.Length)
$text = Gunzip ([byte[]]$diagResp.RawContentStream.ToArray())
Check '诊断包内容含环境快照' ($text -match 'GTA6Box 诊断包' -and $text -match 'current') ('len=' + $text.Length)
Check '诊断包含客户端日志' ($text -match 'client.log') '没有日志段'

Write-Host '[4] 强制重试指令能解除本地封锁'
$blocked = @{ Version = '9.9.9'; Reason = 'watchdog'; At = (Get-Date).ToString('O') } | ConvertTo-Json
Set-Content -LiteralPath (Join-Path $rootA 'data\blocked.json') -Value $blocked -Encoding UTF8
Check '已写入封锁' (Test-Path (Join-Path $rootA 'data\blocked.json')) '写入失败'
$null = PostJson ($base + '/api/devices/' + $devId + '/retry') @{} $H
$out = RunClient @('update', '--root', $rootA, '--server', $base)
Check '重试指令已执行' ($out -match '解除本地版本封锁') $out
Check '封锁文件已删除' (-not (Test-Path (Join-Path $rootA 'data\blocked.json'))) '仍在'

Write-Host '[5] 撤销 / 恢复版本'
$null = PostJson ($base + '/api/versions/1.0.0/revoke') @{} $H
$rootB = Join-Path $Root 'install-b'
$out = RunClient @('update', '--root', $rootB, '--server', $base, '--fingerprint', 'fpB')
Check '撤销后新设备拒装' ($lastCode -ne 0 -and $out -match '吊销') ('exit=' + $lastCode + ' ' + $out)
$ver = GetJson ($base + '/api/versions')
Check '版本页显示已撤销' ([bool]($ver.items | Where-Object { $_.version -eq '1.0.0' -and $_.revoked })) '未标记'
$null = PostJson ($base + '/api/versions/1.0.0/unrevoke') @{} $H
$out = RunClient @('update', '--root', $rootB, '--server', $base, '--fingerprint', 'fpB')
Check '恢复后能装' ($lastCode -eq 0) ('exit=' + $lastCode + ' ' + $out)

Write-Host '[6] 收回名额'
$null = RunClient @('claim', '--root', $rootA, '--server', $base)
$slotBefore = GetJson ($base + '/api/overview')
Check '名额被占用' ($slotBefore.slot.busy -eq $true) '未占用'
$null = PostJson ($base + '/api/slot/release') @{} $H
$slotAfter = GetJson ($base + '/api/overview')
Check '收回后名额空闲' ($slotAfter.slot.busy -eq $false) '仍占用'
$devB = Get-Content (Join-Path $rootB 'data\device.json') -Raw | ConvertFrom-Json
$claimB = PostJson ($base + '/api/claim') @{ device_id=$devB.DeviceId; token=$devB.Token; cur_ver='1.0.0' }
Check '另一台设备能立刻申领' ($claimB.granted -eq $true) ($claimB | ConvertTo-Json -Compress)
$null = PostJson ($base + '/api/report') @{ device_id=$devB.DeviceId; token=$devB.Token; kind='up_to_date'; version='1.0.0'; ok=$true }

Write-Host '[7] 审计事件'
$ev = GetJson ($base + '/api/events?size=100')
$text = ($ev.items | ForEach-Object { $_.detail }) -join ' | '
Check '有撤销事件' ([bool]($text -match '撤销版本')) '没有撤销事件'
Check '有诊断事件' ([bool]($text -match '诊断包')) '没有诊断事件'
Check '有收回名额事件' ([bool]($text -match '收回下载名额')) '没有名额事件'
Check '有灰度事件' ([bool]($text -match '灰度')) '没有灰度事件'

Stop-Process -Id $srv.Id -Force -ErrorAction SilentlyContinue
Write-Host ''
Write-Host ('结果: ' + $pass + ' 通过 / ' + $fail + ' 失败')
if ($fail -eq 0) { Write-Host '块B 验证通过' -ForegroundColor Green } else { Write-Host '块B 有失败项' -ForegroundColor Red }
exit $(if ($fail -eq 0) { 0 } else { 1 })
