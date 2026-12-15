# 回归：WPF --shot 冒烟不得触碰“真实”换壳状态（gtaswap.log / gtaswap.handled）、真实 pending 文件。
# 用模拟 TEMP/root 做“真实目录”，绝不使用用户正在使用的 %TEMP%\gta6box-shell 或 D:\GTA6Box。
$ErrorActionPreference = 'Stop'
$Repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$wpfExe = Join-Path $Repo 'src\GTA6Box.Shell.Wpf\bin\Release\net8.0-windows\gta6box-shell-wpf.exe'
$smoke = Join-Path $Repo 'tools\ci\smoke.ps1'
$fail = 0
function Check([bool]$cond, [string]$name, [string]$detail = '') {
  if ($cond) { Write-Host ('  PASS  ' + $name) }
  else { Write-Host ('  FAIL  ' + $name + '  ' + $detail); $script:fail++ }
}
function Snapshot([string]$path) {
  if (Test-Path -LiteralPath $path) {
    $fi = Get-Item -LiteralPath $path
    return @{ Exists = $true; B64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes($path)); Mtime = $fi.LastWriteTimeUtc.Ticks }
  }
  return @{ Exists = $false; B64 = ''; Mtime = 0 }
}
function Same($a, $b) { return ($a.Exists -eq $b.Exists) -and ($a.B64 -eq $b.B64) -and ($a.Mtime -eq $b.Mtime) }

if (-not (Test-Path -LiteralPath $wpfExe)) { Write-Host ('FAIL 找不到 WPF exe（先跑 tools\ci\build.ps1）: ' + $wpfExe); exit 1 }
if (-not (Test-Path -LiteralPath $smoke)) { Write-Host ('FAIL 找不到 smoke.ps1: ' + $smoke); exit 1 }
$root = Join-Path ([IO.Path]::GetTempPath()) ('gta6-wpf-iso-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force -Path $root | Out-Null

# ---------------- Part 1: 直接 --shot（无 GTA6BOX_SHELL_TEMP_DIR）必须跳过换壳状态处理 ----------------
Write-Host '[iso] Part1: direct --shot with TEMP=模拟真实目录; swap log/handled 不变; 暂存注入不执行'
$fakeTemp = Join-Path $root 'realtemp'
$swapDir = Join-Path $fakeTemp 'gta6box-shell'
New-Item -ItemType Directory -Force -Path $swapDir | Out-Null
$fakeLog = Join-Path $swapDir 'gtaswap.log'
[IO.File]::WriteAllText($fakeLog, "STEP start`r`nSTEP verify_done`r`nRESULT OK`r`n", (New-Object Text.UTF8Encoding($false)))
[IO.File]::SetLastWriteTimeUtc($fakeLog, [datetime]'2020-01-02T03:04:05Z')
$fakeHandled = Join-Path $swapDir 'gtaswap.handled'
[IO.File]::WriteAllText($fakeHandled, 'ORIGINAL-HANDLED-SENTINEL', (New-Object Text.UTF8Encoding($false)))
[IO.File]::SetLastWriteTimeUtc($fakeHandled, [datetime]'2020-01-02T03:04:05Z')
$logBefore = Snapshot $fakeLog; $handledBefore = Snapshot $fakeHandled
$directRoot = Join-Path $root 'directroot'
New-Item -ItemType Directory -Force -Path $directRoot | Out-Null
$directShot = Join-Path $root 'direct-shot.png'
$exeSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $wpfExe).Hash.ToLowerInvariant()
$saved = @{}
foreach ($n in @('TEMP','TMP','GTA6BOX_SHELL_TEMP_DIR','GTA6BOX_SHELL_UPDATE_STAGE','GTA6BOX_SHOT_STAGE_ALLOW','GTA6BOX_UITEST','GTA6BOX_SELFTEST_MODE','GTA6BOX_NO_AUTOSTART_HEAL')) { $saved[$n] = [Environment]::GetEnvironmentVariable($n, 'Process') }
try {
  [Environment]::SetEnvironmentVariable('TEMP', $fakeTemp, 'Process')
  [Environment]::SetEnvironmentVariable('TMP', $fakeTemp, 'Process')
  [Environment]::SetEnvironmentVariable('GTA6BOX_SHELL_TEMP_DIR', $null, 'Process')
  [Environment]::SetEnvironmentVariable('GTA6BOX_SHOT_STAGE_ALLOW', $null, 'Process')
  [Environment]::SetEnvironmentVariable('GTA6BOX_UITEST', $null, 'Process')
  [Environment]::SetEnvironmentVariable('GTA6BOX_NO_AUTOSTART_HEAL', '1', 'Process')
  # 恶意继承：--shot 若不门控就会走 ServeAndStage，把 pending 写进 directRoot
  [Environment]::SetEnvironmentVariable('GTA6BOX_SHELL_UPDATE_STAGE', ($wpfExe + '|' + $exeSha + '|iso-test'), 'Process')
  $argsD = '--root "' + $directRoot + '" --shot "' + $directShot + '" --size 1280x760'
  $p = Start-Process -FilePath $wpfExe -ArgumentList $argsD -PassThru -WindowStyle Hidden
  $exited = $p.WaitForExit(90000)
  if (-not $exited) { try { $p.Kill() } catch { }; try { [void]$p.WaitForExit(15000) } catch { } }
  Check ($exited -and $p.ExitCode -eq 0) 'direct --shot exits 0' ('exited=' + $exited)
  Check ((Test-Path -LiteralPath $directShot) -and ((Get-Item -LiteralPath $directShot).Length -gt 10000)) 'direct --shot produced screenshot'
  $logAfter = Snapshot $fakeLog; $handledAfter = Snapshot $fakeHandled
  Check (Same $logBefore $logAfter) 'direct --shot: simulated real gtaswap.log unchanged (content+mtime)'
  Check (Same $handledBefore $handledAfter) 'direct --shot: simulated real gtaswap.handled unchanged (no mark-as-handled)'
  $directPending = Join-Path $directRoot 'data\shell-pending.json'
  Check (-not (Test-Path -LiteralPath $directPending)) 'direct --shot: inherited GTA6BOX_SHELL_UPDATE_STAGE did not stage pending (test injection gated)'
} finally {
  foreach ($n in $saved.Keys) { [Environment]::SetEnvironmentVariable($n, $saved[$n], 'Process') }
}

# ---------------- Part 2: 完整 smoke.ps1（父环境故意带有害变量） ----------------
Write-Host '[iso] Part2: tools\ci\smoke.ps1 with hostile inherited env + simulated real swap/pending files'
$fakeTemp2 = Join-Path $root 'realtemp2'
$swapDir2 = Join-Path $fakeTemp2 'gta6box-shell'
New-Item -ItemType Directory -Force -Path $swapDir2 | Out-Null
$fakeLog2 = Join-Path $swapDir2 'gtaswap.log'
[IO.File]::WriteAllText($fakeLog2, "STEP start`r`nRESULT OK`r`n", (New-Object Text.UTF8Encoding($false)))
[IO.File]::SetLastWriteTimeUtc($fakeLog2, [datetime]'2021-02-03T04:05:06Z')
$fakeHandled2 = Join-Path $swapDir2 'gtaswap.handled'
[IO.File]::WriteAllText($fakeHandled2, 'REAL-HANDLED-SENTINEL', (New-Object Text.UTF8Encoding($false)))
[IO.File]::SetLastWriteTimeUtc($fakeHandled2, [datetime]'2021-02-03T04:05:06Z')
$fakeRealRoot = Join-Path $root 'realroot'
$realPending = Join-Path $fakeRealRoot 'data\shell-pending.json'
New-Item -ItemType Directory -Force -Path (Split-Path $realPending) | Out-Null
[IO.File]::WriteAllText($realPending, '{"Path":"C:\\GTA6Box\\GTA6Box.new","Sha256":"sentinel","Version":"real-1","At":"2026-12-15T00:00:00"}', (New-Object Text.UTF8Encoding($false)))
[IO.File]::SetLastWriteTimeUtc($realPending, [datetime]'2021-02-03T04:05:06Z')
$l2b = Snapshot $fakeLog2; $h2b = Snapshot $fakeHandled2; $p2b = Snapshot $realPending
$saved2 = @{}
foreach ($n in @('TEMP','TMP','GTA6BOX_SHELL_TEMP_DIR','GTA6BOX_SHELL_UPDATE_STAGE','GTA6BOX_SHOT_STAGE_ALLOW','GTA6BOX_UITEST','GTA6BOX_SELFTEST_MODE','GTA6BOX_NEW_UI','GTA6BOX_NO_AUTOSTART_HEAL')) { $saved2[$n] = [Environment]::GetEnvironmentVariable($n, 'Process') }
$outText = ''; $smokeRc = -1
try {
  [Environment]::SetEnvironmentVariable('TEMP', $fakeTemp2, 'Process')
  [Environment]::SetEnvironmentVariable('TMP', $fakeTemp2, 'Process')
  [Environment]::SetEnvironmentVariable('GTA6BOX_SHELL_TEMP_DIR', $null, 'Process')
  [Environment]::SetEnvironmentVariable('GTA6BOX_SHOT_STAGE_ALLOW', '1', 'Process')
  $selfTestSentinel = Join-Path $root 'should-not-run-selftest.txt'   # 自测报告按约定写到 $root（不是 $fakeTemp2）
  [Environment]::SetEnvironmentVariable('GTA6BOX_UITEST', $selfTestSentinel, 'Process')
  [Environment]::SetEnvironmentVariable('GTA6BOX_SELFTEST_MODE', '1', 'Process')
  [Environment]::SetEnvironmentVariable('GTA6BOX_NEW_UI', '0', 'Process')
  [Environment]::SetEnvironmentVariable('GTA6BOX_SHELL_UPDATE_STAGE', ($wpfExe + '|' + $exeSha + '|iso-evil'), 'Process')
  $so = Join-Path $root 'smoke-out.txt'; $se = Join-Path $root 'smoke-err.txt'
  $sp = Start-Process -FilePath 'powershell.exe' -ArgumentList ('-NoProfile -ExecutionPolicy Bypass -File "' + $smoke + '"') -PassThru -WindowStyle Hidden -RedirectStandardOutput $so -RedirectStandardError $se
  $null = $sp.Handle   # 先缓存进程句柄，否则 WaitForExit 之后读 .ExitCode 可能为空
  $sex = $sp.WaitForExit(420000)
  if (-not $sex) { try { $sp.Kill() } catch { }; try { [void]$sp.WaitForExit(15000) } catch { } }
  $smokeRc = if ($sex) { $sp.ExitCode } else { -999 }
  if (Test-Path $so) { $outText = [IO.File]::ReadAllText($so, [Text.Encoding]::Default) }
  if (Test-Path $se) { $errText = [IO.File]::ReadAllText($se, [Text.Encoding]::Default); if ($errText.Trim()) { $outText += "`n[stderr] " + $errText } }
} finally {
  foreach ($n in $saved2.Keys) { [Environment]::SetEnvironmentVariable($n, $saved2[$n], 'Process') }
}
if ($outText.Trim()) { Write-Host ($outText -split "`n" | Select-Object -Last 8 | Out-String) }
Check ($smokeRc -eq 0) 'smoke.ps1 exits 0 even with hostile parent env' ('rc=' + $smokeRc)
# 只认 smoke.ps1 结尾的 ASCII 机器结果行，并解析“实际通过项”列表；不再用无括号的布尔表达式 / 模糊子串（header 里本来就有 WPF）。
$allPass = [regex]::Match($outText, '(?m)^\[smoke\] ALL-PASS: ([a-z0-9\-]+(?:,[a-z0-9\-]+)*)\s*$')
$passedItems = @()
if ($allPass.Success) { $passedItems = @($allPass.Groups[1].Value -split ',') }
Check (($passedItems -contains 'cli') -and ($passedItems -contains 'server') -and ($passedItems -contains 'server-progress') -and ($passedItems -contains 'wpf')) 'smoke.ps1 ALL-PASS lists cli, server, server-progress and wpf as actually passed' ('items=[' + ($passedItems -join ',') + ']')
$l2a = Snapshot $fakeLog2; $h2a = Snapshot $fakeHandled2; $p2a = Snapshot $realPending
Check (Same $l2b $l2a) 'smoke.ps1: simulated real gtaswap.log unchanged'
Check (Same $h2b $h2a) 'smoke.ps1: simulated real gtaswap.handled unchanged'
Check (Same $p2b $p2a) 'smoke.ps1: simulated real shell-pending.json unchanged'
Check (-not (Test-Path -LiteralPath $selfTestSentinel)) 'smoke.ps1: GTA6BOX_UITEST report was not produced (selftest not triggered in WPF child)' ('path=' + $selfTestSentinel)

Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
if ($fail -ne 0) { Write-Host ('[iso] FAIL: ' + $fail + ' failed'); exit 1 }
Write-Host '[iso] ALL PASS'