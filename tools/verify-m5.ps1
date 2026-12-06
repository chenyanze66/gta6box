# M5 线上故障演练：增量 / 断网 / 停服 / 半包 / 只读 / 吊销 / 回滚
param(
    [string]$Domain = 'https://chuanpiao.ltd/gta6',
    [string]$Root = 'E:\GTA6Box-work\m5',
    [string]$PayloadDir = 'E:\GTA6Box-work\m5\payload-src',
    [string]$Key = 'C:\Users\Administrator\.ssh\id_ed25519_ecs',
    [string]$Srv = 'root@116.62.43.112'
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }
$PSDefaultParameterValues['Get-Content:Encoding'] = 'UTF8'

$repo = Split-Path $PSScriptRoot -Parent
$client = Join-Path $repo 'src\GTA6Box.Client\bin\Release\net8.0\gta6box-client.exe'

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
function RunClient([string[]]$argList) {
    $ErrorActionPreference = 'Continue'
    $out = & $client @argList 2>&1
    $script:lastCode = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    return ([string]::Join(' ', $out))
}
function Remote([string]$bash) {
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($bash))
    $ErrorActionPreference = 'Continue'
    $out = @(ssh -i $Key $Srv "echo $b64 | base64 -d > /tmp/gta6-drill.sh && bash /tmp/gta6-drill.sh" 2>&1)
    $ErrorActionPreference = 'Stop'
    return ([string]::Join([Environment]::NewLine, @($out | ForEach-Object { "$_" })))
}

# 自愈：上次演练若被中断，先把被截断的文件恢复
$null = Remote @'
set -e
F=/opt/gta6/files/payload/1.1.0/new.dll
if [ -f /tmp/new.dll.bak ]; then cp /tmp/new.dll.bak $F; fi
'@

$latest = Invoke-RestMethod -Uri ($Domain + '/api/latest') -TimeoutSec 20
Check '线上已是 1.1.0' ($latest.latest -eq '1.1.0') ('latest=' + $latest.latest)
$m = $latest

Write-Host '[1] 文件级增量：1.0.0 -> 1.1.0 只该下新文件'
$rootA = Join-Path $Root 'install-a'
if (Test-Path $rootA) { Remove-Item $rootA -Recurse -Force }
Copy-Item (Join-Path 'E:\GTA6Box-work\m4' 'install-a') $rootA -Recurse -Force
$before = (Get-Content (Join-Path $rootA 'current.txt') -Raw).Trim()
Check 'A 起点是 1.0.0' ($before -eq '1.0.0') ('current=' + $before)
$sw = [Diagnostics.Stopwatch]::StartNew()
$out = RunClient @('update', '--root', $rootA, '--server', $Domain)
$sw.Stop()
Check 'A 升到 1.1.0' ($lastCode -eq 0 -and ((Get-Content (Join-Path $rootA 'current.txt') -Raw).Trim()) -eq '1.1.0') ('exit=' + $lastCode + ' out=' + $out)
$fetched = [regex]::Match($out, '下载 ([0-9.]+) KB').Groups[1].Value
$fetchKb = [double]$fetched
Write-Host ('     用时 ' + [math]::Round($sw.Elapsed.TotalSeconds,1) + ' s，下载 ' + $fetchKb + ' KB（全量 24MB）')
Check '只下了新增文件（<14MB）' ($fetchKb -gt 0 -and $fetchKb -lt 14336) ('fetched=' + $fetchKb + ' KB')
$diff = 0
foreach ($f in $m.files) {
    $rel = $f.path -replace '/', '\'
    $a = Join-Path $PayloadDir $rel
    $b = Join-Path (Join-Path $rootA 'versions\1.1.0') $rel
    if (-not (Test-Path -LiteralPath $b)) { $diff++; continue }
    if ((CertHash $a) -ne (CertHash $b)) { $diff++ }
}
Check 'A 升完 certutil 全一致' ($diff -eq 0) ('不一致 ' + $diff)

Write-Host '[2] 断网：连不上服务器'
$rootNet = Join-Path $Root 'install-net'
if (Test-Path $rootNet) { Remove-Item $rootNet -Recurse -Force }
$out = RunClient @('update', '--root', $rootNet, '--server', 'http://127.0.0.1:9')
Check '断网时非 0 退出且不崩' ($lastCode -eq 2) ('exit=' + $lastCode + ' out=' + $out)
Check '断网有明确报错' ($out -match '错误|拒绝|refused|No connection') $out
Check '断网没留半成品' (-not (Test-Path (Join-Path $rootNet 'current.txt'))) '指针被写了'

Write-Host '[3] 服务端停服 -> 恢复'
$null = Remote 'systemctl stop gta6; sleep 1; systemctl is-active gta6 || true'
$rootDown = Join-Path $Root 'install-down'
if (Test-Path $rootDown) { Remove-Item $rootDown -Recurse -Force }
$out = RunClient @('update', '--root', $rootDown, '--server', $Domain)
Check '停服时非 0 退出' ($lastCode -ne 0) ('exit=' + $lastCode + ' out=' + $out)
Check '停服有明确报错' ($out -match '错误|失败|502|503|refused') $out
$null = Remote 'systemctl start gta6; sleep 4; curl -fsS http://127.0.0.1:8767/health >/dev/null && echo back'
Start-Sleep -Seconds 2
$out = RunClient @('update', '--root', $rootDown, '--server', $Domain)
Check '服务恢复后能装上' ($lastCode -eq 0 -and ((Get-Content (Join-Path $rootDown 'current.txt') -Raw).Trim()) -eq '1.1.0') ('exit=' + $lastCode + ' out=' + $out)

Write-Host '[4] 半包：服务端文件被截断'
$null = Remote @'
set -e
F=/opt/gta6/files/payload/1.1.0/new.dll
cp $F /tmp/new.dll.bak
head -c 6000000 /tmp/new.dll.bak > $F
ls -l $F
'@
try {
$rootHalf = Join-Path $Root 'install-half'
if (Test-Path $rootHalf) { Remove-Item $rootHalf -Recurse -Force }
$out = RunClient @('update', '--root', $rootHalf, '--server', $Domain)
Check '半包时失败' ($lastCode -ne 0) ('exit=' + $lastCode + ' out=' + $out)
Check '半包报大小/sha 不符' ($out -match '大小不符|sha256') $out
Check '半包没切换版本' (-not (Test-Path (Join-Path $rootHalf 'current.txt'))) '指针被写了'
$parts = @(Get-ChildItem -LiteralPath (Join-Path $rootHalf 'downloads') -Recurse -Filter *.part -ErrorAction SilentlyContinue)
Check '坏件已清掉（不会卡住下次）' ($parts.Count -eq 0) ('残留 ' + $parts.Count)
$null = Remote 'cp /tmp/new.dll.bak /opt/gta6/files/payload/1.1.0/new.dll && ls -l /opt/gta6/files/payload/1.1.0/new.dll'
$out = RunClient @('update', '--root', $rootHalf, '--server', $Domain)
Check '修好后能装上' ($lastCode -eq 0 -and ((Get-Content (Join-Path $rootHalf 'current.txt') -Raw).Trim()) -eq '1.1.0') ('exit=' + $lastCode + ' out=' + $out)
}
finally {
    $null = Remote 'cp /tmp/new.dll.bak /opt/gta6/files/payload/1.1.0/new.dll 2>/dev/null; ls -l /opt/gta6/files/payload/1.1.0/new.dll'
}

Write-Host '[5] 目录只读：写不进去'
$rootRo = Join-Path $Root 'install-ro'
if (Test-Path $rootRo) {
    & icacls $rootRo /reset /T /C /Q | Out-Null
    Remove-Item $rootRo -Recurse -Force -ErrorAction SilentlyContinue
}
New-Item -ItemType Directory -Force -Path $rootRo | Out-Null
$aclDeny = 'Everyone:(OI)(CI)(W)'
& icacls $rootRo /deny $aclDeny | Out-Null
try {
    $out = RunClient @('update', '--root', $rootRo, '--server', $Domain)
    Check '只读目录时失败而不是崩溃' ($lastCode -in @(1,2)) ('exit=' + $lastCode + ' out=' + $out)
    Check '只读时有明确报错' ($out -match '错误|失败|拒绝|denied|Unauthorized') $out
}
finally {
    & icacls $rootRo /reset /T /C /Q | Out-Null
    Remove-Item $rootRo -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host '[6] 版本吊销 -> 客户端拒装 -> 回滚'
$null = Remote 'python3 - <<PY
import json
p = "/opt/gta6/files/manifest.json"
m = json.load(open(p))
m["revoked"] = ["1.1.0"]
json.dump(m, open(p, "w"), ensure_ascii=False, indent=2)
print("revoked:", m["revoked"])
PY'
$rootRev = Join-Path $Root 'install-rev'
if (Test-Path $rootRev) { Remove-Item $rootRev -Recurse -Force }
$out = RunClient @('update', '--root', $rootRev, '--server', $Domain)
Check '吊销版本被拒' ($lastCode -ne 0 -and $out -match '吊销') ('exit=' + $lastCode + ' out=' + $out)
Check '吊销时没装上' (-not (Test-Path (Join-Path $rootRev 'current.txt'))) '指针被写了'

$out = RunClient @('rollback', '--root', $rootA, '--reason', 'M5 吊销演练')
Check 'A 回滚成功到 1.0.0' ($lastCode -eq 0 -and ((Get-Content (Join-Path $rootA 'current.txt') -Raw).Trim()) -eq '1.0.0') ('exit=' + $lastCode + ' out=' + $out)
Check '坏版本被标记' (Test-Path (Join-Path $rootA 'versions\1.1.0\.bad')) '没有 .bad'

$null = Remote 'python3 - <<PY
import json
p = "/opt/gta6/files/manifest.json"
m = json.load(open(p))
m["revoked"] = []
json.dump(m, open(p, "w"), ensure_ascii=False, indent=2)
print("revoked:", m["revoked"])
PY'

Write-Host '[7] 收尾检查'
$status = Invoke-RestMethod -Uri ($Domain + '/api/status') -TimeoutSec 20
Check '线上看板设备数 >= 2' ($status.device_count -ge 2) ('count=' + $status.device_count)
$health = Remote 'curl -s -o /dev/null -w "%{http_code}" http://127.0.0.1:8767/health'
Check '服务仍健康' ($health -match '200') $health

Write-Host ''
Write-Host ('结果: ' + $pass + ' 通过 / ' + $fail + ' 失败')
if ($fail -eq 0) { Write-Host 'M5 演练通过' -ForegroundColor Green } else { Write-Host 'M5 有失败项' -ForegroundColor Red }
exit $(if ($fail -eq 0) { 0 } else { 1 })
