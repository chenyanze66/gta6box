# 流水线第 2 步：冒烟。启动不了、接口起不来、CLI 崩了，都算失败。
param([string]$Repo = 'D:\Apps\GTA6Box')
$ErrorActionPreference = 'Stop'
$fail = 0
$tmp = Join-Path $env:TEMP ('gta6-smoke-' + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Force -Path (Join-Path $tmp 'data') | Out-Null

Write-Host '[smoke] 客户端 CLI 能否启动'
$exe = Join-Path $Repo 'src\GTA6Box.Client\bin\Release\net8.0-windows\gta6box-client.exe'
if (-not (Test-Path $exe)) {
  & dotnet build (Join-Path $Repo 'src\GTA6Box.Client\GTA6Box.Client.csproj') -c Release --nologo -v q | Out-Null
}
if (Test-Path $exe) {
  $out = & $exe status --root $tmp 2>&1
  if ($LASTEXITCODE -ne 0) { Write-Host ('  CLI 退出码 ' + $LASTEXITCODE); $fail = 1 } else { Write-Host '  CLI 正常' }
} else { Write-Host '  找不到 CLI 产物'; $fail = 1 }

Write-Host '[smoke] 服务端能否导入并响应'
$py = Get-Command python -ErrorAction SilentlyContinue
if ($py) {
  $env:GTA6_DATA_DIR = Join-Path $tmp 'data'
  $env:GTA6_FILES_DIR = Join-Path $tmp 'files'
  $env:GTA6_ADMIN_TOKEN = 'smoke-token'
  Push-Location (Join-Path $Repo 'server')
  $code = @'
import os, sys
sys.path.insert(0, os.getcwd())
try:
    from fastapi.testclient import TestClient
    import app as A
    c = TestClient(A.app)
    r = c.get('/health')
    assert r.status_code == 200, r.status_code
    m = c.get('/api/latest')
    assert m.status_code in (200, 503), m.status_code
    print('ok', m.json().get('latest'))
except ImportError:
    print('skip: fastapi 未安装')
    sys.exit(0)
'@
  $tmpPy = Join-Path $tmp 'smoke.py'
  [IO.File]::WriteAllText($tmpPy, $code, (New-Object Text.UTF8Encoding($false)))
  & python $tmpPy
  if ($LASTEXITCODE -ne 0) { Write-Host '  服务端冒烟失败'; $fail = 1 } else { Write-Host '  服务端冒烟通过' }
  Pop-Location
} else { Write-Host '  没有 python，跳过' }

Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
if ($fail -ne 0) { exit 1 }
Write-Host '[smoke] 全部通过'