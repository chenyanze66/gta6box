$ErrorActionPreference = 'Continue'
$results = New-Object System.Collections.ArrayList
function Check($name, $ok, $detail) {
    [void]$results.Add([pscustomobject]@{ Item = $name; Ok = [bool]$ok; Detail = [string]$detail })
    if ($ok) { Write-Host ('PASS ' + $name + '  ' + $detail) } else { Write-Host ('FAIL ' + $name + '  ' + $detail) }
}

$client = 'D:\Apps\GTA6Box\src\GTA6Box.Client\bin\Release\net8.0\gta6box-client.exe'
Check '客户端可执行存在' (Test-Path $client) $client

$root = 'E:\verify-client'
if (Test-Path $root) { Remove-Item $root -Recurse -Force }
New-Item -ItemType Directory -Force -Path $root | Out-Null

$tok = (ssh -i 'C:\Users\Administrator\.ssh\id_ed25519_ecs' root@116.62.43.112 'grep GTA6_ADMIN_TOKEN /opt/gta6/.env | cut -d= -f2').Trim()
$bodyJson = '{"count":1}'
$f = 'E:\verify-code.json'
[IO.File]::WriteAllText($f, $bodyJson, (New-Object Text.UTF8Encoding($false)))
$rawCodes = curl.exe -s -X POST -H ('X-Admin-Token: ' + $tok) -H 'Content-Type: application/json' --data-binary ('@' + $f) 'https://chuanpiao.ltd/gta6-ops-k7m3x9/api/admin/codes'
$codeResp = $rawCodes | ConvertFrom-Json
$code = @($codeResp.codes)[0]
Check '生成激活码' ($code -match '^GTA6-') $code

$env:GTA6BOX_FAKE_FINGERPRINT = 'verify-' + (Get-Random)
$act = & $client activate --code $code --root $root 2>&1 | Select-Object -Last 1
Check '激活成功' ($act -match '激活成功') ([string]$act).Trim()

$sw = [Diagnostics.Stopwatch]::StartNew()
$up = & $client update --root $root 2>&1
$sw.Stop()
Check '拉取运行环境' (($up -join ' ') -match '更新完成|已是最新') ([string]$up[-1]).Trim()
Check '首装耗时 < 180s' ($sw.Elapsed.TotalSeconds -lt 180) ([math]::Round($sw.Elapsed.TotalSeconds,0).ToString() + ' 秒')

$cur = [string](Get-Content (Join-Path $root 'current.txt') -Raw)
$cur = $cur.Trim()
Check '版本指针写入' ([bool]$cur) $cur
$vdir = Join-Path $root 'versions'
$v = $null
if (Test-Path $vdir) { $v = Get-ChildItem $vdir -Directory | Sort-Object Name -Descending | Select-Object -First 1 }
Check '版本目录存在' ($null -ne $v) $(if ($v) { $v.Name } else { 'none' })
if ($v) {
    $vd = $v.FullName
    Check '补丁版 darner 在包内' (Test-Path (Join-Path $vd 'VIctory-RTX\darner.exe')) 'yes'
    $play = Join-Path $vd 'play.ps1'
    $src = [IO.File]::ReadAllText($play, [Text.Encoding]::UTF8)
    $noHard = -not ($src -match 'D:\\Apps\\Darner')
    $hasRoot = $src -match 'PSScriptRoot'
    Check '启动脚本路径无关' ($hasRoot -and $noHard) ('PSScriptRoot=' + $hasRoot)
    $parses = $false
    try { $null = [ScriptBlock]::Create($src); $parses = $true } catch { $parses = $false }
    Check '启动脚本语法正确' $parses 'ok'
    $sz = (Get-ChildItem $vd -Recurse -File | Measure-Object Length -Sum).Sum
    Check '必需文件体积 < 60MB' ($sz -lt 60MB) ([math]::Round($sz/1MB,1).ToString() + ' MB')
    $dlss = Join-Path $vd 'nvidia-sdk\Streamline\bin\x64\nvngx_dlss.dll'
    Check 'DLSS 组件在包内' (Test-Path $dlss) $(if (Test-Path $dlss) { 'yes' } else { '缺' })
}
Remove-Item Env:\GTA6BOX_FAKE_FINGERPRINT -ErrorAction SilentlyContinue

$devPath = Join-Path $root 'data\device.json'
if (Test-Path $devPath) {
    $dev = Get-Content $devPath -Raw | ConvertFrom-Json
    $repObj = @{ device_id = $dev.DeviceId; token = $dev.Token; kind = 'uninstalled'; version = $cur; ok = $true }
    $rep = $repObj | ConvertTo-Json -Compress
    $rf = 'E:\verify-uninst.json'
    [IO.File]::WriteAllText($rf, $rep, (New-Object Text.UTF8Encoding($false)))
    $before = (curl.exe -s -H ('X-Admin-Token: ' + $tok) 'https://chuanpiao.ltd/gta6-ops-k7m3x9/api/overview' | ConvertFrom-Json).uninstalled
    $null = curl.exe -s -X POST -H 'Content-Type: application/json' --data-binary ('@' + $rf) 'https://chuanpiao.ltd/gta6/api/report'
    Start-Sleep -Seconds 1
    $after = (curl.exe -s -H ('X-Admin-Token: ' + $tok) 'https://chuanpiao.ltd/gta6-ops-k7m3x9/api/overview' | ConvertFrom-Json).uninstalled
    Check '卸载上报入库' ($after -eq $before + 1) ([string]$before + ' -> ' + [string]$after)
} else { Check '卸载上报入库' $false 'device.json 缺失' }

$results | ConvertTo-Json -Depth 3 | Set-Content 'E:\verify-client.json' -Encoding UTF8
Write-Host ''
Write-Host ('合计 ' + $results.Count + ' 项，失败 ' + @($results | Where-Object { -not $_.Ok }).Count)