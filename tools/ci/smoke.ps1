# 流水线第 2 步：冒烟。启动不了、接口起不来、CLI 崩了、WPF 壳起不来，都算失败。
# 2026-12-15 去假绿：
#   · 缺 Python / 缺依赖 → FAIL（不再 skip 后 exit 0）；Python 业务模块导入异常 → FAIL（不再包在 ImportError 里被当“未安装”）
#   · 新增 WPF 壳启动冒烟：用 --shot 一次性截图模式 + 临时安装根。
#     不走单实例互斥、不建托盘、不自启自愈、不启心跳/更新调度（都是 --shot 模式本来就跳过的），不碰真实 D:\GTA6Box。
#     注意：tools\ci\smoke-shell-launch.ps1 默认启的是真实安装的 exe（会进互斥/托盘/心跳/调度）——不适合门禁，这里不调用它。
#   · 2026-12-15 第二轮补隔离：
#     - --shot 在 App.OnStartup 跳过 ShellUpdater.CleanupOnStart（不再读/写共享 %TEMP%\gta6box-shell\gtaswap.log / gtaswap.handled）；
#       GTA6BOX_SHELL_UPDATE_STAGE 注入在 --shot 下默认不执行（只有显式 GTA6BOX_SHOT_STAGE_ALLOW=1 的门禁接线断言放行）。
#     - 本脚本启动 WPF 子进程：隐藏窗口；只对该子进程设置 GTA6BOX_SHELL_TEMP_DIR=临时沙箱 + NO_AUTOSTART_HEAL=1 + NEW_UI=1，
#       清掉继承的 UITEST / SHELL_UPDATE_STAGE / SHOT_STAGE_ALLOW / SELFTEST_MODE / 假指纹等，finally 逐项恢复；
#       超时 → Kill 后 WaitForExit(15s) 等真正退出，再清理临时目录。**不是 OS 级沙箱**：%TEMP%\startup-order.log、gta6box-startup-probe.log 仍会写。
#     - 服务端冒烟后还跑 tests\server\test_progress_semantics.py（临时库；已接入门禁）。
param([string]$Repo = 'D:\Apps\GTA6Box')
$ErrorActionPreference = 'Stop'
$fail = 0
$passed = New-Object System.Collections.Generic.List[string]
$tmp = Join-Path $env:TEMP ('gta6-smoke-' + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Force -Path (Join-Path $tmp 'data') | Out-Null

Write-Host '[smoke] 客户端 CLI 能否启动'
$exe = Join-Path $Repo 'src\GTA6Box.Client\bin\Release\net8.0-windows\gta6box-client.exe'
if (-not (Test-Path $exe)) {
  & dotnet build (Join-Path $Repo 'src\GTA6Box.Client\GTA6Box.Client.csproj') -c Release --nologo -v q | Out-Null
}
if (Test-Path $exe) {
  # 子进程往 stderr 写任何东西（警告/进度）都不该判失败：只认退出码。
  $eapCli = $ErrorActionPreference
  $ErrorActionPreference = 'Continue'
  $out = & $exe status --root $tmp 2>&1 | Out-String
  $rcCli = $LASTEXITCODE
  $ErrorActionPreference = $eapCli
  if ($out.Trim()) { Write-Host ('  ' + $out.Trim()) }
  if ($rcCli -ne 0) { Write-Host ('  CLI 退出码 ' + $rcCli); $fail = 1 } else { Write-Host '  CLI 正常'; $passed.Add('cli') }
} else { Write-Host '  找不到 CLI 产物'; $fail = 1 }

Write-Host '[smoke] 服务端能否导入并响应'
$py = Get-Command python -ErrorAction SilentlyContinue
if (-not $py) {
  Write-Host '  FAIL 找不到 python（必需依赖）→ 无法执行服务端冒烟，不跳过'
  $fail = 1
} else {
  $env:GTA6_DATA_DIR = Join-Path $tmp 'data'
  $env:GTA6_FILES_DIR = Join-Path $tmp 'files'
  $env:GTA6_ADMIN_TOKEN = 'smoke-token'
  Push-Location (Join-Path $Repo 'server')
  $code = @'
import os, sys
sys.path.insert(0, os.getcwd())
try:
    from fastapi.testclient import TestClient
except Exception as e:
    print('missing-dependency fastapi/httpx: ' + type(e).__name__ + ': ' + str(e))
    sys.exit(2)
try:
    import app as A
    c = TestClient(A.app)
    r = c.get('/health')
    assert r.status_code == 200, r.status_code
    m = c.get('/api/latest')
    assert m.status_code in (200, 503), m.status_code
    print('ok', m.json().get('latest'))
except Exception as e:
    print('server-smoke-exception: ' + type(e).__name__ + ': ' + str(e))
    sys.exit(3)
'@
  $tmpPy = Join-Path $tmp 'smoke.py'
  [IO.File]::WriteAllText($tmpPy, $code, (New-Object Text.UTF8Encoding($false)))
  # 同上：python 的 DeprecationWarning 走 stderr，不能因为"有 stderr 输出"就判冒烟失败，只认退出码。
  $eapPy = $ErrorActionPreference
  $ErrorActionPreference = 'Continue'
  $outPy = & python $tmpPy 2>&1 | Out-String
  $rcPy = $LASTEXITCODE
  $ErrorActionPreference = $eapPy
  if ($outPy.Trim()) { Write-Host ('  ' + $outPy.Trim()) }
  if ($rcPy -ne 0) { Write-Host ('  服务端冒烟失败（退出码 ' + $rcPy + '）'); $fail = 1 }
  elseif ($outPy -notmatch '(?m)^ok ') { Write-Host '  服务端冒烟没有产出 ok 标记 → 视为未通过'; $fail = 1 }
  else { Write-Host '  服务端冒烟通过'; $passed.Add('server') }
  # 服务端进度语义回归（临时 DB；不依赖服务进程）：done 无增长不得刷新 last_progress / 阶段上报不回退 bytes / 错租约 revoked
  if ($rcPy -eq 0 -and ($outPy -match '(?m)^ok ')) {
    $eapP2 = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $outP2 = & python (Join-Path $Repo 'tests\server\test_progress_semantics.py') 2>&1 | Out-String
    $rcP2 = $LASTEXITCODE
    $ErrorActionPreference = $eapP2
    if ($rcP2 -ne 0 -or $outP2 -notmatch 'SERVER PROGRESS TEST: PASS') {
      Write-Host '  FAIL 服务端进度语义回归失败'
      if ($outP2.Trim()) { Write-Host ('  ' + (($outP2.Trim() -split "`r?`n") | Select-Object -Last 3 | Out-String).Trim()) }
      $fail = 1
    } else { Write-Host '  服务端进度语义回归通过'; $passed.Add('server-progress') }
  }
  Pop-Location
}

Write-Host '[smoke] WPF 壳能否启动（--shot 截图模式 + 临时安装根 + 独立换壳临时目录）'
$wpfExe = Join-Path $Repo 'src\GTA6Box.Shell.Wpf\bin\Release\net8.0-windows\gta6box-shell-wpf.exe'
if (-not (Test-Path $wpfExe)) { Write-Host ('  FAIL 找不到 WPF 产物: ' + $wpfExe); $fail = 1 }
else {
  $wpfRoot = Join-Path $tmp 'wpf-root'
  New-Item -ItemType Directory -Force -Path $wpfRoot | Out-Null
  $wpfShellTemp = Join-Path $tmp 'wpf-shell-temp'
  New-Item -ItemType Directory -Force -Path $wpfShellTemp | Out-Null
  $shot = Join-Path $tmp 'wpf-shot.png'

  # 环境隔离（2026-12-15）：只给这一个子进程设置以下变量，finally 里逐项恢复。
  # 必须清掉从父环境继承的 UITEST（会跑完整自测）与 SHELL_UPDATE_STAGE/SHOT_STAGE_ALLOW（更新暂存注入）等。
  $savedEnv = @{}
  $clearNames = @('GTA6BOX_UITEST','GTA6BOX_SHELL_UPDATE_STAGE','GTA6BOX_SHOT_STAGE_ALLOW','GTA6BOX_SELFTEST_MODE',
                  'GTA6BOX_FAKE_FINGERPRINT','GTA6BOX_FAKE_GAME_RUNNING','GTA6BOX_SANDBOX_CONFIG','GTA6BOX_GPU')
  $names = @('GTA6BOX_NO_AUTOSTART_HEAL','GTA6BOX_NEW_UI','GTA6BOX_SHELL_TEMP_DIR') + $clearNames
  foreach ($n in $names) { $savedEnv[$n] = [Environment]::GetEnvironmentVariable($n, 'Process') }
  try {
    foreach ($n in $clearNames) { [Environment]::SetEnvironmentVariable($n, $null, 'Process') }
    [Environment]::SetEnvironmentVariable('GTA6BOX_NO_AUTOSTART_HEAL', '1', 'Process')
    [Environment]::SetEnvironmentVariable('GTA6BOX_NEW_UI', '1', 'Process')
    # 换壳临时目录（gtaswap.log / gtaswap.handled / 下载件）指到沙箱：绝不读写/清理真实 %TEMP%\gta6box-shell
    [Environment]::SetEnvironmentVariable('GTA6BOX_SHELL_TEMP_DIR', $wpfShellTemp, 'Process')

    $eapS = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $argsS = '--root "' + $wpfRoot + '" --shot "' + $shot + '" --size 1280x760'
    $p = Start-Process -FilePath $wpfExe -ArgumentList $argsS -PassThru -WindowStyle Hidden
    $ErrorActionPreference = $eapS
    $exited = $p.WaitForExit(90000)
    if (-not $exited) {
      try { $p.Kill() } catch { }
      try { [void]$p.WaitForExit(15000) } catch { }   # 超时后等它真正退出，再清临时目录
      Write-Host '  FAIL WPF 启动冒烟超时（90s）'; $fail = 1
    }
    else {
      $code = $p.ExitCode
      $shotLen = 0
      if (Test-Path $shot) { $shotLen = (Get-Item $shot).Length }
      if ($code -eq 0 -and $shotLen -gt 10000) { Write-Host ('  通过 exit=' + $code + ' shot=' + $shotLen + 'B'); $passed.Add('wpf') }
      else { Write-Host ('  FAIL WPF exit=' + $code + ' shot=' + $shotLen + 'B（期望 exit 0 且截图 >10KB）'); $fail = 1 }
    }
  } finally {
    foreach ($n in $names) {
      $old = $savedEnv[$n]
      if ($null -eq $old) { [Environment]::SetEnvironmentVariable($n, $null, 'Process') }
      else { [Environment]::SetEnvironmentVariable($n, $old, 'Process') }
    }
  }
}
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
# 机器可校验的 ASCII 结果行（tests\ci\test-wpf-smoke-isolation.ps1 解析它判断实际通过项，不靠中文/模糊子串）：
#   [smoke] ALL-PASS: cli,server,server-progress,wpf   或   [smoke] RESULT-FAIL: <已通过项或空>
if ($fail -ne 0) {
  Write-Host ('[smoke] 失败（已通过：' + ($passed -join ', ') + '）')
  Write-Host ('[smoke] RESULT-FAIL: ' + ($passed -join ','))
  exit 1
}
Write-Host ('[smoke] 全部通过（实测通过 ' + $passed.Count + ' 项：' + ($passed -join ', ') + '）')
Write-Host ('[smoke] ALL-PASS: ' + ($passed -join ','))