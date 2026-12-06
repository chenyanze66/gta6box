# M4 线上验证：真实域名 + 真实带宽 + 双设备串行排队 + Range 206
param(
    [string]$Domain = 'https://chuanpiao.ltd/gta6',
    [string]$Root = 'E:\GTA6Box-work\m4',
    [string]$PayloadDir = 'E:\GTA6Box-work\m4\payload-src'
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }
$PSDefaultParameterValues['Get-Content:Encoding'] = 'UTF8'
$NL = [Environment]::NewLine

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

Write-Host '[0] 线上可达性'
$latest = Invoke-RestMethod -Uri ($Domain + '/api/latest') -TimeoutSec 20
Check '线上 manifest 可读' ($latest.files.Count -ge 1) '拿不到 manifest'
$m = $latest

$dash = Invoke-WebRequest -Uri ($Domain + '/') -UseBasicParsing -TimeoutSec 20
Check '线上看板可访问' ($dash.StatusCode -eq 200 -and $dash.Content -match 'GTA6Box') ('code=' + $dash.StatusCode)

$biggest = $m.files | Sort-Object -Property size -Descending | Select-Object -First 1
$rng = curl.exe -s -o NUL -D - -r 1000- --max-time 20 ($biggest.url)
$rngText = [string]::Join($NL, $rng)
Check '线上文件支持 Range（206）' ($rngText -match ' 206 ') ($rngText.Substring(0, [Math]::Min(160, $rngText.Length)))

foreach ($d in 'install-a','install-b') {
    $p = Join-Path $Root $d
    if (Test-Path $p) { Remove-Item $p -Recurse -Force }
}

Write-Host '[1] 设备 A：首次真实下载'
$rootA = Join-Path $Root 'install-a'
$sw = [Diagnostics.Stopwatch]::StartNew()
$out = RunClient @('update', '--root', $rootA, '--server', $Domain)
$sw.Stop()
Check 'A 更新成功' ($lastCode -eq 0) ('exit=' + $lastCode + ' out=' + $out)
Check 'A current = 1.0.0' (((Get-Content (Join-Path $rootA 'current.txt') -Raw).Trim()) -eq '1.0.0') '指针不对'
$bytes = ($m.files | Measure-Object -Property size -Sum).Sum
$rateKb = [math]::Round(($bytes/1KB)/$sw.Elapsed.TotalSeconds, 0)
Write-Host ('     下载 ' + [math]::Round($bytes/1MB,1) + ' MB，用时 ' + [math]::Round($sw.Elapsed.TotalSeconds,1) + ' s，实测 ' + $rateKb + ' KB/s')
Check ('实测速率符合 3Mbps 量级 (' + $rateKb + ' KB/s)') ($rateKb -gt 150 -and $rateKb -lt 700) ('rate=' + $rateKb)
$diff = 0
foreach ($f in $m.files) {
    $rel = $f.path -replace '/', '\'
    $a = Join-Path $PayloadDir $rel
    $b = Join-Path (Join-Path $rootA 'versions\1.0.0') $rel
    if (-not (Test-Path -LiteralPath $b)) { $diff++; continue }
    if ((CertHash $a) -ne (CertHash $b)) { $diff++ }
}
Check 'A 全部文件 certutil 一致' ($diff -eq 0) ('不一致 ' + $diff)

Write-Host '[2] 单槽：A 占名额时 B 必须排队'
$out = RunClient @('claim', '--root', $rootA, '--server', $Domain)
Check 'A 拿到线上名额' ($lastCode -eq 0 -and $out -match '拿到名额') $out
$rootB = Join-Path $Root 'install-b'
$out = RunClient @('update', '--root', $rootB, '--server', $Domain, '--fingerprint', 'fp-online-B')
Check 'B 被线上排队（exit 3）' ($lastCode -eq 3) ('exit=' + $lastCode + ' out=' + $out)
Check 'B 拿到 retry_after' ($out -match '建议 \d+ 秒后再试') $out
$out = RunClient @('release', '--root', $rootA, '--server', $Domain)
Check 'A 释放名额' ($lastCode -eq 0) $out

Write-Host '[3] 设备 B：真实下载（串行后）'
$out = RunClient @('update', '--root', $rootB, '--server', $Domain, '--fingerprint', 'fp-online-B')
Check 'B 更新成功' ($lastCode -eq 0) ('exit=' + $lastCode + ' out=' + $out)
Check 'B current = 1.0.0' (((Get-Content (Join-Path $rootB 'current.txt') -Raw).Trim()) -eq '1.0.0') '指针不对'

Write-Host '[4] 看板应能看到两台设备'
$status = Invoke-RestMethod -Uri ($Domain + '/api/status') -TimeoutSec 20
Check '线上设备数 >= 2' ($status.device_count -ge 2) ('count=' + $status.device_count)
Check '看板有版本分布' ($status.versions.Count -ge 1) '没有版本数据'

Write-Host '[5] 重复同步不重复下载'
$out = RunClient @('update', '--root', $rootA, '--server', $Domain)
Check 'A 第二次已是 1.0.0 最新' ($lastCode -eq 0 -and $out -match '已是最新') ('exit=' + $lastCode + ' out=' + $out)

Write-Host ''
Write-Host ('结果: ' + $pass + ' 通过 / ' + $fail + ' 失败')
if ($fail -eq 0) { Write-Host 'M4 线上验证通过' -ForegroundColor Green } else { Write-Host 'M4 有失败项' -ForegroundColor Red }
exit $(if ($fail -eq 0) { 0 } else { 1 })
