# M3 端到端验证：真实客户端进程 + 单槽排队 + 增量 + 看门狗回滚 + 本体检测
param(
    [int]$Port = 8767,
    [string]$Root = 'E:\GTA6Box-work\m3'
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$repo = Split-Path $PSScriptRoot -Parent
$client = Join-Path $repo 'src\GTA6Box.Client\bin\Release\net8.0\gta6box-client.exe'
$server = Join-Path $repo 'server'
$base = 'http://127.0.0.1:' + $Port
$bigRel = 'nvidia-sdk\Streamline\bin\x64\big.dll'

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
        try { if ((Invoke-RestMethod -Uri ($base + '/health') -TimeoutSec 2).ok) { return $true } } catch { }
        Start-Sleep -Milliseconds 300
    }
    return $false
}
function MakeFile([string]$path, [int]$bytes, [int]$seed) {
    New-Item -ItemType Directory -Force -Path (Split-Path $path) | Out-Null
    $r = New-Object Random($seed)
    $buf = New-Object byte[] $bytes
    $r.NextBytes($buf)
    [IO.File]::WriteAllBytes($path, $buf)
}
function RunClient([string[]]$argList) {
    $ErrorActionPreference = 'Continue'
    $out = & $client @argList 2>&1
    $script:lastCode = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    return ([string]::Join(' ', $out))
}

Write-Host '[0] 造 payload + 起服务'
MakeFile (Join-Path $payload 'darner.exe') 2000000 11
MakeFile (Join-Path $payload 'VIctory-RTX\scripts\play-nvidia.ps1') 4096 12
MakeFile (Join-Path $payload $bigRel) 8388608 13
$stdout = Join-Path $Root 'server.out.log'
$stderr = Join-Path $Root 'server.err.log'
$env:GTA6_RATE_KBPS = '4000'
$env:GTA6_DATA_DIR = $dataDir
$env:GTA6_FILES_DIR = $filesDir
$srv = Start-Process -FilePath 'python' -ArgumentList @('-m','uvicorn','app:app','--host','127.0.0.1','--port',"$Port",'--log-level','info') -WorkingDirectory $server -PassThru -WindowStyle Hidden -RedirectStandardOutput $stdout -RedirectStandardError $stderr
Check '服务端启动' (Wait-Health 30) ('见 ' + $stderr)

Write-Host '[1] 发布 1.0.0'
& (Join-Path $repo 'tools\publish-local.ps1') -PayloadDir $payload -Version '1.0.0' -FilesDir $filesDir -BaseUrl ($base + '/f/1.0.0') | Out-Null
$m0 = Invoke-RestMethod ($base + '/api/latest')
Check '1.0.0 已发布' ($m0.latest -eq '1.0.0') '发布失败'

Write-Host '[2] 客户端 A 首次 update（注册 + 申领 + 下载 + 切换）'
$rootA = Join-Path $Root 'install-a'
$out = RunClient @('update', '--root', $rootA, '--server', $base)
Check 'A update 退出码 0' ($lastCode -eq 0) ('exit=' + $lastCode + ' out=' + $out)
Check 'A current = 1.0.0' (((Get-Content (Join-Path $rootA 'current.txt') -Raw).Trim()) -eq '1.0.0') '指针不对'
$devA = Get-Content (Join-Path $rootA 'data\device.json') -Raw | ConvertFrom-Json
Check 'A 有 device.json 且拿到 token' ($devA.DeviceId -like 'dev_*' -and $devA.Token.Length -ge 32) '设备信息缺失'
$diff = 0
foreach ($f in $m0.files) {
    $rel = $f.path -replace '/', '\'
    if ((CertHash (Join-Path $payload $rel)) -ne (CertHash (Join-Path (Join-Path $rootA 'versions\1.0.0') $rel))) { $diff++ }
}
Check 'A 三个文件 certutil 全一致' ($diff -eq 0) ('不一致 ' + $diff)

Write-Host '[3] 客户端 A 再来一次：应已是最新、零下载'
$out = RunClient @('update', '--root', $rootA, '--server', $base)
Check 'A 第二次退出码 0' ($lastCode -eq 0) ('exit=' + $lastCode + ' out=' + $out)
Check '输出里有已是最新' ($out -match '已是最新') $out

Write-Host '[4] 单槽：A 占住名额时 B 拿不到'
$rootB = Join-Path $Root 'install-b'
$out = RunClient @('claim', '--root', $rootA, '--server', $base)
Check 'A 占住名额' ($lastCode -eq 0 -and $out -match '拿到名额') $out
$out = RunClient @('update', '--root', $rootB, '--server', $base, '--fingerprint', 'fp-machine-B')
Check 'B 被排队（退出码 3）' ($lastCode -eq 3) ('exit=' + $lastCode + ' out=' + $out)
Check 'B 拿到 retry_after' ($out -match '建议 \d+ 秒后再试') $out
Check 'B 没有装出半成品' (-not (Test-Path (Join-Path $rootB 'current.txt'))) '指针被写了'
$out = RunClient @('release', '--root', $rootA, '--server', $base)
Check 'A 释放名额' ($lastCode -eq 0) $out

Write-Host '[5] 发布 1.0.1（只改一个小文件）'
Set-Content -LiteralPath (Join-Path $payload 'VIctory-RTX\scripts\play-nvidia.ps1') -Value '# v1.0.1 changed' -Encoding UTF8
& (Join-Path $repo 'tools\publish-local.ps1') -PayloadDir $payload -Version '1.0.1' -FilesDir $filesDir -BaseUrl ($base + '/f/1.0.1') | Out-Null
$m1 = Invoke-RestMethod ($base + '/api/latest')
Check '1.0.1 已发布' ($m1.latest -eq '1.0.1') '发布失败'

Write-Host '[6] 客户端 A 增量升级到 1.0.1'
$out = RunClient @('update', '--root', $rootA, '--server', $base)
Check 'A 升级退出码 0' ($lastCode -eq 0) ('exit=' + $lastCode + ' out=' + $out)
Check 'A current = 1.0.1' (((Get-Content (Join-Path $rootA 'current.txt') -Raw).Trim()) -eq '1.0.1') '指针不对'
Check 'A prev = 1.0.0（回滚点）' (((Get-Content (Join-Path $rootA 'prev.txt') -Raw).Trim()) -eq '1.0.0') 'prev 不对'
Check '增量只下了几百字节' ($out -match '下载 [0-9]{1,3}\.[0-9] KB') $out
$diff = 0
foreach ($f in $m1.files) {
    $rel = $f.path -replace '/', '\'
    if ((CertHash (Join-Path $payload $rel)) -ne (CertHash (Join-Path (Join-Path $rootA 'versions\1.0.1') $rel))) { $diff++ }
}
Check '1.0.1 三个文件 certutil 全一致' ($diff -eq 0) ('不一致 ' + $diff)

Write-Host '[7] 看门狗：连续两次启动失败 -> 自动回滚'
$out = RunClient @('bootfail', '--root', $rootA, '--server', $base)
$out2 = RunClient @('bootfail', '--root', $rootA, '--server', $base)
Check '记录两次启动失败' ($lastCode -eq 0 -and $out2 -match '第 2 次') ($out + ' | ' + $out2)
$out = RunClient @('update', '--root', $rootA, '--server', $base)
Check '回滚后停在 1.0.0，不原地重装坏版本' (((Get-Content (Join-Path $rootA 'current.txt') -Raw).Trim()) -eq '1.0.0') ('out=' + $out)
Check '本机把 1.0.1 记为不可用' (Test-Path (Join-Path $rootA 'data\blocked.json')) '没有 blocked.json'
Check '坏版本被标记' (Test-Path (Join-Path $rootA 'versions\1.0.1\.bad')) '没有 .bad'

Write-Host '[7b] 发布 1.0.2：被挡的旧版本不该阻挠新版本'
Set-Content -LiteralPath (Join-Path $payload 'VIctory-RTX\scripts\play-nvidia.ps1') -Value '# v1.0.2 fixed' -Encoding UTF8
& (Join-Path $repo 'tools\publish-local.ps1') -PayloadDir $payload -Version '1.0.2' -FilesDir $filesDir -BaseUrl ($base + '/f/1.0.2') | Out-Null
$out = RunClient @('update', '--root', $rootA, '--server', $base)
Check '新版本能装到 1.0.2' (((Get-Content (Join-Path $rootA 'current.txt') -Raw).Trim()) -eq '1.0.2') ('out=' + $out)
Check '装上新版本后解除封锁' (-not (Test-Path (Join-Path $rootA 'data\blocked.json'))) 'blocked.json 还在'

Write-Host '[8] 本体检测（真机）'
$out = RunClient @('locate', '--root', $rootA, '--server', $base)
Check '检测到已解压本体' ($lastCode -eq 0 -and $out -match 'GTA6.Xbox.v1.0.2.1-CYBERLEEK') $out

Write-Host '[9] 服务端看板能看到这台设备'
$status = Invoke-RestMethod ($base + '/api/status')
$hit = @($status.devices | Where-Object { $_.id -eq $devA.DeviceId })
Check '看板有 A 设备记录' ($hit.Count -eq 1) ('count=' + $hit.Count)
Check 'A 的 payload 版本有记录' ($hit[0].payload_ver -in @('1.0.0','1.0.1','1.0.2')) ('ver=' + $hit[0].payload_ver)

Stop-Process -Id $srv.Id -Force -ErrorAction SilentlyContinue

Write-Host ''
Write-Host ('结果: ' + $pass + ' 通过 / ' + $fail + ' 失败')
if ($fail -eq 0) { Write-Host 'M3 验证通过' -ForegroundColor Green } else { Write-Host 'M3 有失败项' -ForegroundColor Red }
exit $(if ($fail -eq 0) { 0 } else { 1 })
