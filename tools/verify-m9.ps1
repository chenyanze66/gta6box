# 真实分卷结构的解压验证：压缩包带顶层目录 + 主程序在旁的 exe\
param([string]$Root = 'E:\m9-test')
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$repo = Split-Path $PSScriptRoot -Parent
$client = Join-Path $repo 'src\GTA6Box.Client\bin\Release\net8.0\gta6box-client.exe'
$rar = 'C:\Program Files\WinRAR\Rar.exe'
$pass = 0; $fail = 0
function Check([string]$n, [bool]$ok, [string]$d) {
  if ($ok) { $script:pass++; Write-Host ('  PASS  ' + $n) } else { $script:fail++; Write-Host ('  FAIL  ' + $n + ' -> ' + $d) -ForegroundColor Red }
}

if (Test-Path $Root) { Remove-Item $Root -Recurse -Force }
New-Item -ItemType Directory -Force -Path $Root | Out-Null

# 造一个和真实包一样结构：分卷里带 GTA6.Xbox... 顶层目录
$src = Join-Path $Root 'src\GTA6.Xbox.v1.0.2.1-TEST'
New-Item -ItemType Directory -Force -Path $src | Out-Null
[IO.File]::WriteAllBytes((Join-Path $src 'gameos.xvd'), (New-Object byte[] 8192))
[IO.File]::WriteAllBytes((Join-Path $src 'appxmanifest.xml'), (New-Object byte[] 1024))
[IO.File]::WriteAllBytes((Join-Path $src 'MicrosoftGame.Config'), (New-Object byte[] 1024))
$rnd = New-Object Random(7); $buf = New-Object byte[] 4194304; $rnd.NextBytes($buf)
[IO.File]::WriteAllBytes((Join-Path $src 'audio.rpf'), $buf)

$arc = Join-Path $Root 'arc'
New-Item -ItemType Directory -Force -Path $arc | Out-Null
Push-Location (Join-Path $Root 'src')
try { & $rar a -v1m -m0 -r (Join-Path $arc 'g.rar') 'GTA6.Xbox.v1.0.2.1-TEST' | Out-Null } finally { Pop-Location }
# 主程序放在压缩包同级的 exe\
New-Item -ItemType Directory -Force -Path (Join-Path $Root 'exe') | Out-Null
[IO.File]::WriteAllBytes((Join-Path $Root 'exe\game_scarlett_master.exe'), (New-Object byte[] 1048576))

$out = Join-Path $Root 'out'
$log = & $client extract --from $arc --to $out --keep-archives 2>&1
$code = $LASTEXITCODE
$text = [string]::Join([Environment]::NewLine, @($log | ForEach-Object { "$_" }))

$gameRoot = Join-Path $out 'GTA6.Xbox.v1.0.2.1-TEST'
Check '解压成功' ($code -eq 0) ('exit=' + $code + ' | ' + $text)
Check '识别到顶层目录为游戏根' (Test-Path (Join-Path $gameRoot 'gameos.xvd')) $text
Check '主程序放进游戏根（不是目标根）' (Test-Path (Join-Path $gameRoot 'game_scarlett_master.exe')) $text
Check '目标根没有误放主程序' (-not (Test-Path (Join-Path $out 'game_scarlett_master.exe'))) ''
Check '四件套齐全' ((Test-Path (Join-Path $gameRoot 'appxmanifest.xml')) -and (Test-Path (Join-Path $gameRoot 'MicrosoftGame.Config'))) ''

Write-Host ''
Write-Host ('结果: ' + $pass + ' 通过 / ' + $fail + ' 失败')
exit $(if ($fail -eq 0) { 0 } else { 1 })
