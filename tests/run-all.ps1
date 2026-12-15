# 回归测试统一入口（本地/CI 均可）：
#   powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-all.ps1
# 任一步失败 → 非零退出码。全部使用临时目录 / 随机本地端口 / 模拟数据，不依赖真实安装或生产服务。
# 前置：tools\ci\build.ps1 已产出 Release（WPF 冒烟隔离测试要启 Release exe）；本脚本自己会先构建 tests 工程。
$ErrorActionPreference = 'Stop'
$Repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$fail = 0
$passed = New-Object System.Collections.Generic.List[string]
$failed = New-Object System.Collections.Generic.List[string]
function Run-Step([string]$name, [scriptblock]$body) {
  Write-Host ('[tests] >>> ' + $name)
  $code = 1
  try { $code = & $body } catch { Write-Host ('  EXCEPTION: ' + $_.Exception.Message); $code = 1 }
  if ($code -eq 0) { Write-Host ('[tests] PASS ' + $name); $script:passed.Add($name) }
  else { Write-Host ('[tests] FAIL ' + $name + ' (exit=' + $code + ')'); $script:failed.Add($name); $script:fail = 1 }
  # 注意：body 内已把子进程输出 | Out-Host，$code 只接收 return 的整数退出码
}

Run-Step 'update-pause (客户端暂停/撤销/边界/UI 文案回归)' {
  $proj = Join-Path $Repo 'tests\update-pause\update-pause.csproj'
  & dotnet run --project $proj -c Release 2>&1 | Out-Host
  return $LASTEXITCODE
}

Run-Step 'server-progress (store.progress 语义)' {
  $py = Get-Command python -ErrorAction SilentlyContinue
  if (-not $py) { Write-Host '  FAIL python 未找到（必需依赖）'; return 2 }
  & python (Join-Path $Repo 'tests\server\test_progress_semantics.py') 2>&1 | Out-Host
  return $LASTEXITCODE
}

Run-Step 'wpf-smoke-isolation (--shot 不碰真实换壳状态/暂存注入)' {
  & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $Repo 'tests\ci\test-wpf-smoke-isolation.ps1') 2>&1 | Out-Host
  return $LASTEXITCODE
}

Write-Host ''
if ($fail -ne 0) { Write-Host ('[tests] 失败：' + ($failed -join ', ') + ' ｜ 已通过：' + ($passed -join ', ')); exit 1 }
Write-Host ('[tests] 全部通过：' + ($passed -join ', '))
exit 0