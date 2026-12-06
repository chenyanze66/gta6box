# 块A 验证：只读 API + 灰度编排 + 看板页面
# PS 5.1 的 Invoke-RestMethod 会按 Latin-1 解 UTF-8 JSON，这里统一走字节解码
param([int]$Port = 8771, [string]$Root = 'E:\GTA6Box-work\m7a')
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }
$PSDefaultParameterValues['Get-Content:Encoding'] = 'UTF8'

$repo = Split-Path $PSScriptRoot -Parent
$server = Join-Path $repo 'server'
$base = 'http://127.0.0.1:' + $Port
$token = 'test-admin-token-123'

function GetJson([string]$url){
    $resp = Invoke-WebRequest -Uri $url -UseBasicParsing
    return ([Text.Encoding]::UTF8.GetString($resp.RawContentStream.ToArray()) | ConvertFrom-Json)
}
function PostJson([string]$url, $body, [hashtable]$headers){
    $json = $body | ConvertTo-Json -Depth 8
    $a = @{ Uri = $url; Method = 'Post'; ContentType = 'application/json; charset=utf-8';
            Body = [Text.Encoding]::UTF8.GetBytes($json); UseBasicParsing = $true }
    if ($headers) { $a.Headers = $headers }
    $resp = Invoke-WebRequest @a
    return ([Text.Encoding]::UTF8.GetString($resp.RawContentStream.ToArray()) | ConvertFrom-Json)
}

Get-CimInstance Win32_Process -Filter "Name='python.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -like ('*uvicorn*' + $Port + '*') } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Start-Sleep -Milliseconds 400
if (Test-Path $Root) {
    for ($i = 0; $i -lt 5; $i++) { try { Remove-Item $Root -Recurse -Force -ErrorAction Stop; break } catch { Start-Sleep -Milliseconds 300 } }
}
New-Item -ItemType Directory -Force -Path $Root | Out-Null
$dataDir = Join-Path $Root 'data'; $filesDir = Join-Path $Root 'files'
$payload = Join-Path $Root 'payload'
New-Item -ItemType Directory -Force -Path $dataDir, $filesDir, (Join-Path $payload 'v1') | Out-Null

$pass = 0; $fail = 0
function Check([string]$name, [bool]$ok, [string]$detail) {
    if ($ok) { $script:pass++; Write-Host ('  PASS  ' + $name) }
    else { $script:fail++; Write-Host ('  FAIL  ' + $name + '  ->  ' + $detail) -ForegroundColor Red }
}

Write-Host '[0] 造 payload + 起服务'
$r = New-Object Random(3)
$b1 = New-Object byte[] 1048576; $r.NextBytes($b1)
[IO.File]::WriteAllBytes((Join-Path $payload 'v1\darner.exe'), $b1)
[IO.File]::WriteAllBytes((Join-Path $payload 'v1\game.dll'), (New-Object byte[] 524288))
& (Join-Path $repo 'tools\publish-local.ps1') -PayloadDir (Join-Path $payload 'v1') -Version '1.0.0' -FilesDir $filesDir -BaseUrl ($base + '/f/1.0.0') | Out-Null

$env:GTA6_DATA_DIR = $dataDir; $env:GTA6_FILES_DIR = $filesDir; $env:GTA6_ADMIN_TOKEN = $token; $env:GTA6_RATE_KBPS = '0'
$log = Join-Path $Root 'server.out.log'; $logErr = Join-Path $Root 'server.err.log'
$srv = Start-Process -FilePath 'python' -ArgumentList @('-m','uvicorn','app:app','--host','127.0.0.1','--port',"$Port",'--log-level','warning') -WorkingDirectory $server -PassThru -WindowStyle Hidden -RedirectStandardOutput $log -RedirectStandardError $logErr
$ok = $false
for ($i = 0; $i -lt 60; $i++) { try { if ((GetJson ($base + '/health')).ok) { $ok = $true; break } } catch { }; Start-Sleep -Milliseconds 300 }
Check '服务端启动' $ok ('见 ' + $logErr)

Write-Host '[1] 注册设备 + 造上报'
$regA = PostJson ($base + '/api/register') @{ fingerprint='fpA'; platform='Windows 11 24H2'; gpu='RTX 5070'; client_ver='0.1.0'; payload_ver='1.0.0' }
$regB = PostJson ($base + '/api/register') @{ fingerprint='fpB'; platform='Windows 10 22H2'; gpu='RTX 3060'; client_ver='0.1.0'; payload_ver='1.0.0' }
$regC = PostJson ($base + '/api/register') @{ fingerprint='fpC'; platform='Windows 11 23H2'; gpu='RTX 4070'; client_ver='0.1.0' }
$null = PostJson ($base + '/api/report') @{ device_id=$regA.device_id; token=$regA.token; kind='applied'; version='1.0.0'; ok=$true; detail='ok'; summary='[log] applied 1.0.0' }
$null = PostJson ($base + '/api/report') @{ device_id=$regC.device_id; token=$regC.token; kind='apply_failed'; version='1.0.0'; ok=$false; detail='连接超时'; summary='[log] timeout' }
Check '三台设备已注册' ([bool]($regA.device_id -and $regB.device_id -and $regC.device_id)) '注册失败'

Write-Host '[2] 只读：overview'
$ov = GetJson ($base + '/api/overview')
Check 'overview 设备数=3' ($ov.devices -eq 3) ('devices=' + $ov.devices)
Check 'overview 覆盖率>0' ($ov.coverage -gt 0) ('coverage=' + $ov.coverage)
Check 'overview 有版本分布' (@($ov.versions).Count -ge 1) '没有版本'
Check 'overview 失败聚合' ([bool](@($ov.failures).Count -ge 1 -and $ov.fail_total -ge 1)) ('fail_total=' + $ov.fail_total)
Check 'overview 带 rollout' ([bool]$ov.rollout.mode) '没有 rollout'

Write-Host '[3] 只读：devices'
$d1 = GetJson ($base + '/api/devices?page=1&size=2')
Check '分页 size=2' (@($d1.items).Count -eq 2) ('count=' + @($d1.items).Count)
Check 'total=3' ($d1.total -eq 3) ('total=' + $d1.total)
$d2 = GetJson ($base + '/api/devices?status=%E5%A4%B1%E8%B4%A5')
Check '按状态=失败 命中 1 台' ($d2.total -eq 1 -and $d2.items[0].id -eq $regC.device_id) ('total=' + $d2.total)
$d3 = GetJson ($base + '/api/devices?q=3060')
Check '按 GPU 搜索命中 B' ($d3.total -eq 1 -and $d3.items[0].id -eq $regB.device_id) ('total=' + $d3.total)
$all = GetJson ($base + '/api/devices?page=1&size=50')
Check '存在 已完成 设备' ([bool](@($all.items) | Where-Object { $_.status -eq '已完成' })) (($all.items | ForEach-Object { $_.id + '=' + $_.status }) -join ', ')

Write-Host '[4] 只读：设备详情'
$det = GetJson ($base + '/api/devices/' + $regC.device_id)
Check '详情含 reports' (@($det.reports).Count -ge 1) '没有 reports'
Check '上报带 L1 摘要' ($det.reports[0].summary -match 'timeout') ('summary=' + $det.reports[0].summary)

Write-Host '[5] 只读：versions / events / health'
$ver = GetJson ($base + '/api/versions')
Check 'versions 含 1.0.0 且标最新' ([bool]($ver.items | Where-Object { $_.version -eq '1.0.0' -and $_.latest })) '版本标记不对'
Check 'versions 统计设备数' (($ver.items | Where-Object { $_.version -eq '1.0.0' }).devices -ge 1) '设备数不对'
$ev = GetJson ($base + '/api/events?size=50')
Check 'events 有数据' ($ev.total -ge 2) ('total=' + $ev.total)
$evf = GetJson ($base + '/api/events?level=%E5%A4%B1%E8%B4%A5')
Check 'events 可按级别过滤' ($evf.total -ge 1) ('total=' + $evf.total)
$hf = GetJson ($base + '/api/health/full')
Check 'health/full 磁盘与 db' ([bool]($hf.disk_total -gt 0 -and $hf.db_bytes -gt 0)) '健康字段缺失'
Check 'health/full token 已配置' ($hf.admin_configured -eq $true) 'token 未识别'

Write-Host '[6] 灰度编排'
$bad = $null
try { $null = PostJson ($base + '/api/rollout') @{ mode='percent'; percent=0 } } catch { $bad = $_.Exception.Response.StatusCode.value__ }
Check '无 token 改灰度 401' ($bad -eq 401) ('status=' + $bad)
$ro = PostJson ($base + '/api/rollout') @{ mode='percent'; percent=0 } @{ 'X-Admin-Token' = $token }
Check '有 token 能改灰度' ($ro.rollout.percent -eq 0) ($ro | ConvertTo-Json -Compress)
$claim = PostJson ($base + '/api/claim') @{ device_id=$regB.device_id; token=$regB.token; cur_ver='1.0.0' }
Check '灰度 0 时不可见（reason=rollout）' ($claim.granted -eq $false -and $claim.reason -eq 'rollout') ($claim | ConvertTo-Json -Compress)
$null = PostJson ($base + '/api/rollout') @{ mode='all'; percent=100 } @{ 'X-Admin-Token' = $token }
$claim2 = PostJson ($base + '/api/claim') @{ device_id=$regB.device_id; token=$regB.token; cur_ver='1.0.0' }
Check '放全员后能拿名额' ($claim2.granted -eq $true) ($claim2 | ConvertTo-Json -Compress)
$null = PostJson ($base + '/api/report') @{ device_id=$regB.device_id; token=$regB.token; kind='up_to_date'; version='1.0.0'; ok=$true }

Write-Host '[7] 看板页面'
$page = Invoke-WebRequest ($base + '/') -UseBasicParsing
$html = [Text.Encoding]::UTF8.GetString($page.RawContentStream.ToArray())
Check '看板 200 且含 GTA6Box' ([bool]($page.StatusCode -eq 200 -and $html -match 'GTA6Box')) ('code=' + $page.StatusCode)
Check '看板调用 overview 接口' ([bool]($html -match 'api/overview')) '没有接口调用'
$js = [regex]::Match($html, '(?s)<script>(.*)</script>').Groups[1].Value
$jsFile = Join-Path $Root 'page.js'
[IO.File]::WriteAllText($jsFile, $js, (New-Object Text.UTF8Encoding($false)))
node --check $jsFile
Check '看板 JS 语法正确' ($LASTEXITCODE -eq 0) 'node --check 失败'

Stop-Process -Id $srv.Id -Force -ErrorAction SilentlyContinue
Write-Host ''
Write-Host ('结果: ' + $pass + ' 通过 / ' + $fail + ' 失败')
if ($fail -eq 0) { Write-Host '块A 验证通过' -ForegroundColor Green } else { Write-Host '块A 有失败项' -ForegroundColor Red }
exit $(if ($fail -eq 0) { 0 } else { 1 })
