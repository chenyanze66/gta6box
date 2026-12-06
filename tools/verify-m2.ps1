# M2 端到端验证：真 HTTP / Range 206 续传 / 单槽租约 / 设备注册 / 服务端宕机
param(
    [int]$Port = 8767,
    [string]$Root = 'E:\GTA6Box-work\m2'
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$repo = Split-Path $PSScriptRoot -Parent
$exe = Join-Path $repo 'src\GTA6Box.Cli\bin\Release\net8.0\gta6box.exe'
$server = Join-Path $repo 'server'
$base = 'http://127.0.0.1:' + $Port
$bigRel = 'nvidia-sdk\Streamline\bin\x64\big.dll'
$bigSize = 25165824

Get-CimInstance Win32_Process -Filter "Name='python.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -like '*uvicorn*app:app*' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Start-Sleep -Milliseconds 600

if (Test-Path $Root) {
    for ($i = 0; $i -lt 5; $i++) {
        try { Remove-Item $Root -Recurse -Force -ErrorAction Stop; break }
        catch { Start-Sleep -Milliseconds 400 }
    }
}
New-Item -ItemType Directory -Force -Path $Root | Out-Null
$dataDir = Join-Path $Root 'data'
$filesDir = Join-Path $Root 'files'
$payload = Join-Path $Root 'payload-src'
New-Item -ItemType Directory -Force -Path $dataDir, $filesDir, $payload | Out-Null

$pass = 0; $fail = 0
function Check([string]$name, [bool]$ok, [string]$detail) {
    if ($ok) { $script:pass++; Write-Host ('  PASS  ' + $name) }
    else { $script:fail++; Write-Host ('  FAIL  ' + $name + '  ->  ' + $detail) -ForegroundColor Red }
}
function CertHash([string]$path) {
    $out = certutil -hashfile $path SHA256
    $hit = $out | Where-Object { $_ -match '^[0-9a-fA-F]{64}$' } | Select-Object -First 1
    if (-not $hit) { throw ('certutil 失败: ' + $path) }
    return $hit.Trim().ToLower()
}
function Wait-Health([int]$seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $r = Invoke-RestMethod -Uri ($base + '/health') -TimeoutSec 2
            if ($r.ok) { return $true }
        } catch { }
        Start-Sleep -Milliseconds 300
    }
    return $false
}
function MakeFile([string]$path, [int]$bytes) {
    New-Item -ItemType Directory -Force -Path (Split-Path $path) | Out-Null
    $buf = New-Object byte[] $bytes
    $rand.NextBytes($buf)
    [IO.File]::WriteAllBytes($path, $buf)
}

Write-Host '[0] 造 payload'
$rand = New-Object Random(7)
MakeFile (Join-Path $payload 'darner.exe') 2000000
MakeFile (Join-Path $payload 'VIctory-RTX\scripts\play-nvidia.ps1') 4096
MakeFile (Join-Path $payload $bigRel) $bigSize
Write-Host ('  payload: ' + [math]::Round((Get-ChildItem $payload -Recurse -File | Measure-Object Length -Sum).Sum/1MB,1) + ' MB')

Write-Host '[1] 启动服务端（限速 2000 KB/s）'
$stdout = Join-Path $Root 'server.out.log'
$stderr = Join-Path $Root 'server.err.log'
$env:GTA6_RATE_KBPS = '2000'
$env:GTA6_DATA_DIR = $dataDir
$env:GTA6_FILES_DIR = $filesDir
$srv = Start-Process -FilePath 'python' -ArgumentList @('-m','uvicorn','app:app','--host','127.0.0.1','--port',"$Port",'--log-level','info') -WorkingDirectory $server -PassThru -WindowStyle Hidden -RedirectStandardOutput $stdout -RedirectStandardError $stderr
Check '服务端启动 (health 200)' (Wait-Health 30) ('见 ' + $stderr)

Write-Host '[2] 发布 1.0.0'
& (Join-Path $repo 'tools\publish-local.ps1') -PayloadDir $payload -Version '1.0.0' -FilesDir $filesDir -BaseUrl ($base + '/f/1.0.0') | Out-Null
$m = Invoke-RestMethod ($base + '/api/latest')
Check 'manifest 可访问' ($m.latest -eq '1.0.0') 'latest 不对'
Check 'manifest 里是绝对 URL' ($m.files[0].url -like 'http://127.0.0.1*') $m.files[0].url

Write-Host '[3] T1 设备注册'
$regA = Invoke-RestMethod -Method Post -Uri ($base + '/api/register') -ContentType 'application/json' -Body (@{ fingerprint='fp-machine-A'; client_ver='1.0.0'; platform='Windows 11'; gpu='RTX 5070' } | ConvertTo-Json)
Check 'A 注册拿到 device_id + token' ($regA.device_id -like 'dev_*' -and $regA.token.Length -ge 32) ($regA | ConvertTo-Json -Compress)
$regA2 = Invoke-RestMethod -Method Post -Uri ($base + '/api/register') -ContentType 'application/json' -Body (@{ fingerprint='fp-machine-A' } | ConvertTo-Json)
Check '同指纹重复注册幂等' ($regA2.device_id -eq $regA.device_id -and $regA2.new -eq $false) ($regA2 | ConvertTo-Json -Compress)
$regB = Invoke-RestMethod -Method Post -Uri ($base + '/api/register') -ContentType 'application/json' -Body (@{ fingerprint='fp-machine-B'; gpu='RTX 3060' } | ConvertTo-Json)
Check 'B 是另一台设备' ($regB.device_id -ne $regA.device_id) $regB.device_id

Write-Host '[4] T2 单槽：同时只有一个能下'
$claimA = Invoke-RestMethod -Method Post -Uri ($base + '/api/claim') -ContentType 'application/json' -Body (@{ device_id=$regA.device_id; token=$regA.token; cur_ver='(none)' } | ConvertTo-Json)
Check 'A 拿到名额' ($claimA.granted -eq $true -and $claimA.lease.Length -ge 8) ($claimA | ConvertTo-Json -Compress)
Check 'A 的响应里带 manifest' ($claimA.manifest.latest -eq '1.0.0') '没有 manifest'
$claimB = Invoke-RestMethod -Method Post -Uri ($base + '/api/claim') -ContentType 'application/json' -Body (@{ device_id=$regB.device_id; token=$regB.token; cur_ver='(none)' } | ConvertTo-Json)
Check 'B 被拒并拿到 retry_after' ($claimB.granted -eq $false -and $claimB.retry_after -ge 60) ($claimB | ConvertTo-Json -Compress)
$bad = $null
try { Invoke-RestMethod -Method Post -Uri ($base + '/api/claim') -ContentType 'application/json' -Body (@{ device_id=$regA.device_id; token='wrong'; cur_ver='x' } | ConvertTo-Json) } catch { $bad = $_.Exception.Response.StatusCode.value__ }
Check '错误 token 被 401' ($bad -eq 401) ('status=' + $bad)

Write-Host '[5] T3 真 HTTP 全量下载 + certutil（限速下约 13 秒）'
$t1 = Join-Path $Root 'install-http'
$sw = [Diagnostics.Stopwatch]::StartNew()
& $exe apply --root $t1 --manifest ($base + '/api/latest') | Out-Null
$sw.Stop()
Check 'apply 返回 0' ($LASTEXITCODE -eq 0) ('exit=' + $LASTEXITCODE)
Check 'current = 1.0.0' (((Get-Content (Join-Path $t1 'current.txt') -Raw).Trim()) -eq '1.0.0') '指针不对'
$installed = Join-Path $t1 'versions\1.0.0'
$diff = 0
foreach ($f in $m.files) {
    $rel = $f.path -replace '/', '\'
    $a = Join-Path $payload $rel
    $b = Join-Path $installed $rel
    if (-not (Test-Path -LiteralPath $b)) { $diff++; continue }
    if ((CertHash $a) -ne (CertHash $b)) { $diff++ }
}
Check '3 个文件 certutil 全一致' ($diff -eq 0) ('不一致 ' + $diff)
$rateKb = [math]::Round((($bigSize + 2000000 + 4096)/1KB)/$sw.Elapsed.TotalSeconds, 0)
Check ('实测速率贴近限速 (' + $rateKb + ' KB/s)') ($rateKb -gt 1200 -and $rateKb -lt 2600) ('rate=' + $rateKb)

Write-Host '[6] T4 进度续租 + 上报释放名额'
$prog = Invoke-RestMethod -Method Post -Uri ($base + '/api/progress') -ContentType 'application/json' -Body (@{ device_id=$regA.device_id; token=$regA.token; lease=$claimA.lease; done=1000; total=2000 } | ConvertTo-Json)
Check '进度续租成功' ($prog.ok -eq $true) ($prog | ConvertTo-Json -Compress)
Invoke-RestMethod -Method Post -Uri ($base + '/api/report') -ContentType 'application/json' -Body (@{ device_id=$regA.device_id; token=$regA.token; kind='applied'; version='1.0.0'; ok=$true; detail='M2 test' } | ConvertTo-Json) | Out-Null
$claimB2 = Invoke-RestMethod -Method Post -Uri ($base + '/api/claim') -ContentType 'application/json' -Body (@{ device_id=$regB.device_id; token=$regB.token; cur_ver='(none)' } | ConvertTo-Json)
Check 'A 上报后 B 能拿到名额' ($claimB2.granted -eq $true) ($claimB2 | ConvertTo-Json -Compress)
Invoke-RestMethod -Method Post -Uri ($base + '/api/report') -ContentType 'application/json' -Body (@{ device_id=$regB.device_id; token=$regB.token; kind='rolled_back'; version='1.0.0'; ok=$false; detail='release' } | ConvertTo-Json) | Out-Null

Write-Host '[7] T5 预置 8MB 半截 .part -> 客户端应发 Range 续传（服务端 206）'
$t2 = Join-Path $Root 'install-resume'
$partPath = (Join-Path $t2 ('downloads\1.0.0\' + $bigRel)) + '.part'
New-Item -ItemType Directory -Force -Path (Split-Path $partPath) | Out-Null
$prefix = 8388608
$srcStream = [IO.File]::OpenRead((Join-Path $payload $bigRel))
$dstStream = [IO.File]::Create($partPath)
try {
    $left = $prefix
    $buf = New-Object byte[] 1048576
    while ($left -gt 0) {
        $n = $srcStream.Read($buf, 0, [Math]::Min($buf.Length, $left))
        if ($n -le 0) { break }
        $dstStream.Write($buf, 0, $n)
        $left -= $n
    }
}
finally { $dstStream.Close(); $srcStream.Close() }
Check ('预置半截 .part = ' + [math]::Round((Get-Item $partPath).Length/1MB,1) + ' MB') ((Get-Item $partPath).Length -eq $prefix) '预置失败'

$before = (Get-Content -LiteralPath $stdout -Raw -ErrorAction SilentlyContinue)
if ($null -eq $before) { $before = '' }
& $exe apply --root $t2 --manifest ($base + '/api/latest') | Out-Null
Check '续传后成功' ($LASTEXITCODE -eq 0) ('exit=' + $LASTEXITCODE)
$installed2 = Join-Path $t2 'versions\1.0.0'
$diff2 = 0
foreach ($f in $m.files) {
    $rel = $f.path -replace '/', '\'
    $a = Join-Path $payload $rel
    $b = Join-Path $installed2 $rel
    if (-not (Test-Path -LiteralPath $b)) { $diff2++; continue }
    if ((CertHash $a) -ne (CertHash $b)) { $diff2++ }
}
Check '续传后 certutil 全一致' ($diff2 -eq 0) ('不一致 ' + $diff2)

Start-Sleep -Milliseconds 500
$after = (Get-Content -LiteralPath $stdout -Raw -ErrorAction SilentlyContinue)
if ($null -eq $after) { $after = '' }
$newPart = ''
if ($after.Length -gt $before.Length) { $newPart = $after.Substring($before.Length) }
$tail = ($newPart -split [Environment]::NewLine | Where-Object { $_ } | Select-Object -Last 6) -join ' || '
Check '服务端本次返回 206' ($newPart -match ' 206 ') ('新日志: ' + $tail)
Check '没有对 big.dll 整包 200' (-not ($newPart -match 'big.dll HTTP/1.1" 200')) ('新日志: ' + $tail)

Write-Host '[8] T6 看板数据'
$status = Invoke-RestMethod ($base + '/api/status')
Check '看板能看到 >=2 台设备' ($status.device_count -ge 2) ('count=' + $status.device_count)
Check '设备 payload 版本已记录' ($status.devices.payload_ver -contains '1.0.0') '没记录版本'

Write-Host '[9] T7 服务端宕机：客户端不崩、报错清晰'
Stop-Process -Id $srv.Id -Force
Start-Sleep -Seconds 1
$t3 = Join-Path $Root 'install-down'
$ErrorActionPreference = 'Continue'
$out = & $exe apply --root $t3 --manifest ($base + '/api/latest') 2>&1
$code = $LASTEXITCODE
$ErrorActionPreference = 'Stop'
Check '宕机时返回非 0' ($code -ne 0) ('exit=' + $code)
Check '输出里有明确错误' (([string]::Join(' ', $out)) -match '错误|失败|拒绝|refused') ([string]::Join(' ', $out))
Check '没有留下半成品版本' (-not (Test-Path (Join-Path $t3 'current.txt'))) '指针被写了'

Write-Host ''
Write-Host ('结果: ' + $pass + ' 通过 / ' + $fail + ' 失败')
if ($fail -eq 0) { Write-Host 'M2 验证通过' -ForegroundColor Green } else { Write-Host 'M2 有失败项' -ForegroundColor Red }
exit $(if ($fail -eq 0) { 0 } else { 1 })
