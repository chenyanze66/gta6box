# M6 验证：本体检测 / 空间预检 / 小样本多卷解压 / 缺卷 / CRC 损坏
param(
    [string]$Root = 'E:\GTA6-work-m6'
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }
$PSDefaultParameterValues['Get-Content:Encoding'] = 'UTF8'

$repo = Split-Path $PSScriptRoot -Parent
$client = Join-Path $repo 'src\GTA6Box.Client\bin\Release\net8.0\gta6box-client.exe'
$rar = 'C:\Program Files\WinRAR\Rar.exe'
$realGame = 'D:\GTA6\extracted\GTA6.Xbox.v1.0.2.1-CYBERLEEK'
$realArchive = 'E:\Grand Theft Auto VI(1)\Xbox Series build v1.0.2.1'

$pass = 0; $fail = 0
function Check([string]$name, [bool]$ok, [string]$detail) {
    if ($ok) { $script:pass++; Write-Host ('  PASS  ' + $name) }
    else { $script:fail++; Write-Host ('  FAIL  ' + $name + '  ->  ' + $detail) -ForegroundColor Red }
}
function RunClient([string[]]$argList) {
    $ErrorActionPreference = 'Continue'
    $out = & $client @argList 2>&1
    $script:lastCode = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    return ([string]::Join([Environment]::NewLine, @($out | ForEach-Object { "$_" })))
}

if (Test-Path $Root) { Remove-Item $Root -Recurse -Force }
New-Item -ItemType Directory -Force -Path $Root | Out-Null

Write-Host '[1] 真机：已解压本体检测'
$out = RunClient @('locate', '--root', (Join-Path $Root 'inst'))
Check '检测到 D 盘已解压本体' ($lastCode -eq 0 -and $out -match 'GTA6.Xbox.v1.0.2.1-CYBERLEEK') $out

Write-Host '[2] 真机：四件套校验'
$out = RunClient @('verify-game', '--dir', $realGame)
Check '四件套齐全' ($lastCode -eq 0 -and $out -match '四件套齐全') $out

Write-Host '[3] 真机：49 卷压缩包空间预检'
$out = RunClient @('extract', '--from', $realArchive, '--to', (Join-Path $Root 'never'), '--dry-run')
Check '识别为 49 卷 / 193.2 GB' ($out -match '49 卷' -and $out -match '193\.\d GB') $out
Check '空间不足时拒绝解压（exit 4）' ($lastCode -eq 4 -and $out -match '空间不足') ('exit=' + $lastCode)
Check 'dry-run 没有建目标目录' (-not (Test-Path (Join-Path $Root 'never'))) '目标目录被创建了'

Write-Host '[4] 小样本：造多卷 RAR 并完整解压'
$content = Join-Path $Root 'content'
New-Item -ItemType Directory -Force -Path $content | Out-Null
$rand = New-Object Random(5)
foreach ($m in 'game_scarlett_master.exe','gameos.xvd','appxmanifest.xml','MicrosoftGame.Config') {
    [IO.File]::WriteAllBytes((Join-Path $content $m), (New-Object byte[] 4096).ForEach({ 0 }))
}
foreach ($i in 1..3) {
    $buf = New-Object byte[] 2097152
    $rand.NextBytes($buf)
    [IO.File]::WriteAllBytes((Join-Path $content ("payload$i.bin")), $buf)
}
$archiveDir = Join-Path $Root 'archive'
New-Item -ItemType Directory -Force -Path $archiveDir | Out-Null
Push-Location $Root
try {
    & $rar a -v1m -m0 (Join-Path $archiveDir 'gta6.rar') '.\content\*' | Out-Null
} finally { Pop-Location }
$parts = @(Get-ChildItem $archiveDir -File)
Write-Host ('     生成 ' + $parts.Count + ' 卷，' + [math]::Round(($parts | Measure-Object Length -Sum).Sum/1MB,1) + ' MB')
Check '生成多卷（>=3）' ($parts.Count -ge 3) ('parts=' + $parts.Count)

$target = Join-Path $Root 'extracted'
$out = RunClient @('extract', '--from', $archiveDir, '--to', $target)
Check '解压成功' ($lastCode -eq 0) ('exit=' + $lastCode + ' out=' + $out)
Check '校验通过（清单一致）' ($out -match '解压成功' -and $out -match '校验') $out
Check '四件套解压到位' (Test-Path (Join-Path $target 'content\game_scarlett_master.exe')) '四件套不在'
$left = @(Get-ChildItem $archiveDir -File)
Check '校验通过后才删压缩包' ($left.Count -eq 0) ('剩余 ' + $left.Count + ' 卷')

Write-Host '[5] 压缩包已删：再解一次应报没有分卷'
$out = RunClient @('extract', '--from', $archiveDir, '--to', (Join-Path $Root 'again'))
Check '报没有分卷（exit 4）' ($lastCode -eq 4 -and $out -match '没有分卷') ('exit=' + $lastCode + ' out=' + $out)

Write-Host '[6] 缺卷：删掉中间一卷'
$archiveDir2 = Join-Path $Root 'archive-missing'
New-Item -ItemType Directory -Force -Path $archiveDir2 | Out-Null
Push-Location $Root
try { & $rar a -v1m -m0 (Join-Path $archiveDir2 'gta6.rar') '.\content\*' | Out-Null } finally { Pop-Location }
$parts2 = @(Get-ChildItem $archiveDir2 -File | Sort-Object Name)
Remove-Item $parts2[1].FullName -Force
$before = @(Get-ChildItem $archiveDir2 -File).Count
$out = RunClient @('extract', '--from', $archiveDir2, '--to', (Join-Path $Root 'extracted-missing'))
Check '缺卷时报错' ($lastCode -eq 1 -and $out -match 'Cannot find volume|缺|报错') ('exit=' + $lastCode + ' out=' + $out)
$after = @(Get-ChildItem $archiveDir2 -File).Count
Check '失败不删压缩包' ($after -eq $before) ('before=' + $before + ' after=' + $after)

Write-Host '[7] CRC 损坏：改坏一卷中间字节'
$archiveDir3 = Join-Path $Root 'archive-corrupt'
New-Item -ItemType Directory -Force -Path $archiveDir3 | Out-Null
Push-Location $Root
try { & $rar a -v1m -m0 (Join-Path $archiveDir3 'gta6.rar') '.\content\*' | Out-Null } finally { Pop-Location }
$parts3 = @(Get-ChildItem $archiveDir3 -File | Sort-Object Name)
$victim = $parts3[0].FullName
$bytes = [IO.File]::ReadAllBytes($victim)
$mid = [int]($bytes.Length / 2)
for ($i = $mid; $i -lt [Math]::Min($mid + 256, $bytes.Length); $i++) { $bytes[$i] = $bytes[$i] -bxor 0xFF }
[IO.File]::WriteAllBytes($victim, $bytes)
$before3 = @(Get-ChildItem $archiveDir3 -File).Count
$out = RunClient @('extract', '--from', $archiveDir3, '--to', (Join-Path $Root 'extracted-corrupt'))
Check 'CRC 损坏时报错' ($lastCode -eq 1) ('exit=' + $lastCode + ' out=' + $out)
$after3 = @(Get-ChildItem $archiveDir3 -File).Count
Check 'CRC 失败不删压缩包' ($after3 -eq $before3) ('before=' + $before3 + ' after=' + $after3)

Write-Host ''
Write-Host ('结果: ' + $pass + ' 通过 / ' + $fail + ' 失败')
if ($fail -eq 0) { Write-Host 'M6 验证通过' -ForegroundColor Green } else { Write-Host 'M6 有失败项' -ForegroundColor Red }
exit $(if ($fail -eq 0) { 0 } else { 1 })
