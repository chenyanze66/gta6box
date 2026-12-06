# 独立验证：不用引擎自己的校验，用 Windows 自带 certutil 逐文件比对
# 并在真实 130MB payload 上手工制造事故（杀进程 / 坏件 / 删文件 / 脏指针）
param(
    [string]$Payload = 'D:\Apps\Darner',
    [string]$Version = '1.0.0'
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$repo = Split-Path $PSScriptRoot -Parent
$exe = Join-Path $repo 'src\GTA6Box.Cli\bin\Release\net8.0\gta6box.exe'
$manifest = Join-Path $repo 'demo\manifest-1.0.0.json'
$workRoot = 'E:\GTA6Box-work'
New-Item -ItemType Directory -Force -Path $workRoot | Out-Null
$work = Join-Path $workRoot ('verify-' + (Get-Date -Format 'HHmmss'))
New-Item -ItemType Directory -Force -Path $work | Out-Null

if (-not (Test-Path $manifest)) {
    New-Item -ItemType Directory -Force -Path (Split-Path $manifest) | Out-Null
    & $exe pack --src $Payload --version $Version --out $manifest --exclude '*.log,*.md' | Out-Null
}

$pass = 0; $fail = 0
function Check([string]$name, [bool]$ok, [string]$detail) {
    if ($ok) { $script:pass++; Write-Host ('  PASS  ' + $name) }
    else { $script:fail++; Write-Host ('  FAIL  ' + $name + '  ->  ' + $detail) -ForegroundColor Red }
}

function CertHash([string]$path) {
    $out = certutil -hashfile $path SHA256
    $hit = $out | Where-Object { $_ -match '^[0-9a-fA-F]{64}$' } | Select-Object -First 1
    if (-not $hit) { throw ('certutil 没给出 hash: ' + $path) }
    return $hit.Trim().ToLower()
}

function Compare-Tree([string]$installedDir) {
    $m = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
    $bad = 0; $n = 0
    foreach ($f in $m.files) {
        $n++
        $rel = $f.path -replace '/', '\'
        $dstFile = Join-Path $installedDir $rel
        $srcFile = Join-Path $Payload $rel
        if (-not (Test-Path -LiteralPath $dstFile)) { Write-Host ('  MISSING ' + $f.path); $bad++; continue }
        if ((Get-Item -LiteralPath $dstFile).Length -ne [long]$f.size) { Write-Host ('  SIZE ' + $f.path); $bad++; continue }
        if ((CertHash $srcFile) -ne $f.sha256) { Write-Host ('  SOURCE-CHANGED ' + $f.path); $bad++; continue }
        if ((CertHash $dstFile) -ne $f.sha256) { Write-Host ('  HASH-DIFF ' + $f.path); $bad++ }
    }
    return @{ Files = $n; Bad = $bad }
}

Write-Host ('工作目录: ' + $work)
Write-Host ('payload: ' + $Payload)
Write-Host ''

Write-Host '--- T1 真实 130MB payload 安装 + certutil 独立比对'
$t1 = Join-Path $work 't1'
& $exe apply --root $t1 --manifest $manifest --src $Payload | Out-Null
Check 'apply 返回 0' ($LASTEXITCODE -eq 0) ('exit=' + $LASTEXITCODE)
Check 'current.txt = 1.0.0' (((Get-Content (Join-Path $t1 'current.txt') -Raw).Trim()) -eq '1.0.0') '当前版本不对'
$c1 = Compare-Tree (Join-Path $t1 'versions\1.0.0')
Check ('33 个文件逐个 certutil 一致 (' + $c1.Files + ' 个)') ($c1.Bad -eq 0 -and $c1.Files -ge 30) ('不一致 ' + $c1.Bad + ' 个')
Check '原有 payload 未被修改' ((CertHash (Join-Path $Payload 'darner.exe')) -eq (CertHash (Join-Path $t1 'versions\1.0.0\darner.exe'))) '源被改动'

Write-Host ''
Write-Host '--- T2 下载中途强杀进程（模拟断电/关机）'
$killPayload = Join-Path $work 'kill-payload'
New-Item -ItemType Directory -Force -Path $killPayload | Out-Null
Copy-Item -LiteralPath (Join-Path $Payload 'darner.exe') -Destination (Join-Path $killPayload 'darner.exe')
fsutil file createnew (Join-Path $killPayload 'big.bin') 314572800 | Out-Null
$killManifest = Join-Path $work 'kill-manifest.json'
& $exe pack --src $killPayload --version 1.0.0 --out $killManifest | Out-Null
$t2 = Join-Path $work 't2'
$proc = Start-Process -FilePath $exe -ArgumentList @('apply', '--root', $t2, '--manifest', $killManifest, '--src', $killPayload) -PassThru -WindowStyle Hidden
$caught = $false
$deadline = (Get-Date).AddSeconds(30)
while ((Get-Date) -lt $deadline) {
    $parts = @(Get-ChildItem -LiteralPath (Join-Path $t2 'downloads') -Recurse -Filter *.part -ErrorAction SilentlyContinue)
    if ($parts.Count -gt 0 -and -not $proc.HasExited) {
        Start-Sleep -Milliseconds 80
        try { Stop-Process -Id $proc.Id -Force -ErrorAction Stop; $caught = $true } catch { }
        break
    }
    if ($proc.HasExited) { break }
    Start-Sleep -Milliseconds 25
}
if (-not $proc.HasExited) { try { $proc.WaitForExit(3000) | Out-Null } catch { } }
Check '抓到下载中间状态并杀掉' $caught '进程跑太快没抓到'
Check '被杀后 current.txt 不存在（没半成品生效）' (-not (Test-Path (Join-Path $t2 'current.txt'))) '指针被写了'
$leftPart = @(Get-ChildItem -LiteralPath (Join-Path $t2 'downloads') -Recurse -Filter *.part -ErrorAction SilentlyContinue)
Check '.part 保留下来（可续传）' ($leftPart.Count -gt 0) '没有 .part'
$leftBytes = 0
if ($leftPart.Count -gt 0) { $leftBytes = ($leftPart | Measure-Object Length -Sum).Sum }
Write-Host ('  残留 .part: ' + $leftBytes + ' 字节')

Write-Host ''
Write-Host '--- T3 把 .part 头写坏，看会不会卡死'
if ($leftPart.Count -gt 0) {
    $p0 = $leftPart[0].FullName
    $fs = [IO.File]::OpenWrite($p0)
    try {
        $fs.Seek(0, 'Begin') | Out-Null
        $garbage = New-Object byte[] 4096
        for ($i = 0; $i -lt 4096; $i++) { $garbage[$i] = 0xAA }
        $fs.Write($garbage, 0, 4096)
    }
    finally { $fs.Close() }
}
& $exe apply --root $t2 --manifest $killManifest --src $killPayload | Out-Null
$firstCode = $LASTEXITCODE
& $exe apply --root $t2 --manifest $killManifest --src $killPayload | Out-Null
$secondCode = $LASTEXITCODE
Check '坏件后两次内自愈' ($secondCode -eq 0) ('first=' + $firstCode + ' second=' + $secondCode)
Check '恢复后 current.txt = 1.0.0' (((Get-Content (Join-Path $t2 'current.txt') -Raw).Trim()) -eq '1.0.0') '指针不对'
Check '300MB 大文件内容与源一致（certutil）' ((CertHash (Join-Path $t2 'versions\1.0.0\big.bin')) -eq (CertHash (Join-Path $killPayload 'big.bin'))) '内容不一致'

Write-Host ''
Write-Host '--- T4 已装版本里删掉一个文件，重新 apply 应自愈'
Remove-Item -LiteralPath (Join-Path $t1 'versions\1.0.0\darner.exe') -Force
& $exe apply --root $t1 --manifest $manifest --src $Payload | Out-Null
Check '自愈后文件回来了' (Test-Path (Join-Path $t1 'versions\1.0.0\darner.exe')) '没修复'
$c4 = Compare-Tree (Join-Path $t1 'versions\1.0.0')
Check '自愈后整树 certutil 一致' ($c4.Bad -eq 0) ('不一致 ' + $c4.Bad + ' 个')

Write-Host ''
Write-Host '--- T5 把 current.txt 改成不存在的版本'
Set-Content -LiteralPath (Join-Path $t1 'current.txt') -Value '9.9.9' -NoNewline
& $exe apply --root $t1 --manifest $manifest --src $Payload | Out-Null
Check '脏指针下不崩且能装回' ($LASTEXITCODE -eq 0) ('exit=' + $LASTEXITCODE)
$c5 = Compare-Tree (Join-Path $t1 'versions\1.0.0')
Check '装回后整树 certutil 一致' ($c5.Bad -eq 0) ('不一致 ' + $c5.Bad + ' 个')

Write-Host ''
Write-Host ('结果: ' + $pass + ' 通过 / ' + $fail + ' 失败')
if ($fail -eq 0) { Write-Host '独立验证通过' -ForegroundColor Green } else { Write-Host '独立验证有失败项' -ForegroundColor Red }
exit $(if ($fail -eq 0) { 0 } else { 1 })
