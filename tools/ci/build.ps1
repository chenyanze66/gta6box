# 流水线第 1 步：编译与语法检查。任何一项失败即整条流水线失败。
param([string]$Repo = 'D:\Apps\GTA6Box')
$ErrorActionPreference = 'Stop'
$repo = $Repo
$fail = 0

Write-Host '[build] 客户端 + 核心库'
$sol = Join-Path $repo 'GTA6Box.sln'
& dotnet build $sol -c Release --nologo -v q 2>&1 | Select-String 'error' | ForEach-Object { Write-Host ('  ' + $_.Line) }
if ($LASTEXITCODE -ne 0) { Write-Host '  构建失败'; $fail = 1 } else { Write-Host '  构建通过' }

Write-Host '[build] 运行库 GTA6Box.Runtime'
$runtimeProj = Join-Path $repo 'src\GTA6Box.Runtime\GTA6Box.Runtime.csproj'
& dotnet build $runtimeProj -c Release --nologo -v q 2>&1 | Select-String 'error' | ForEach-Object { Write-Host ('  ' + $_.Line) }
if ($LASTEXITCODE -ne 0) { Write-Host '  构建失败'; $fail = 1 } else { Write-Host '  构建通过' }

Write-Host '[build] 发布壳 GTA6Box.Shell.Wpf'
$wpfProj = Join-Path $repo 'src\GTA6Box.Shell.Wpf\GTA6Box.Shell.Wpf.csproj'
& dotnet build $wpfProj -c Release --nologo -v q 2>&1 | Select-String 'error' | ForEach-Object { Write-Host ('  ' + $_.Line) }
if ($LASTEXITCODE -ne 0) { Write-Host '  构建失败'; $fail = 1 } else { Write-Host '  构建通过' }

Write-Host '[build] 服务端 Python 语法'
$py = Get-Command python -ErrorAction SilentlyContinue
if (-not $py) { Write-Host '  找不到 python，跳过'; } else {
  Push-Location (Join-Path $repo 'server')
  & python -m py_compile app.py store.py
  if ($LASTEXITCODE -ne 0) { Write-Host '  Python 语法错误'; $fail = 1 } else { Write-Host '  语法通过' }
  Pop-Location
}

if ($fail -ne 0) { exit 1 }
Write-Host '[build] 全部通过'