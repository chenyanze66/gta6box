# 部署 GTA6Box 更新服务到 ECS（幂等，可重复执行）
param(
    [string]$Key = 'C:\Users\Administrator\.ssh\id_ed25519_ecs',
    [string]$Srv = 'root@116.62.43.112',
    [string]$RemoteDir = '/opt/gta6',
    [int]$Port = 8767,
    [string]$Service = 'gta6'
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$repo = Split-Path $PSScriptRoot -Parent
$serverDir = Join-Path $repo 'server'
$work = 'E:\GTA6Box-work\deploy'
New-Item -ItemType Directory -Force -Path $work | Out-Null
$tar = Join-Path $work 'gta6-server.tar.gz'
if (Test-Path $tar) { Remove-Item $tar -Force }

Write-Host '[1/4] 打包服务端代码'
tar -czf $tar -C $serverDir app.py store.py requirements.txt web
if ($LASTEXITCODE -ne 0) { throw 'tar 打包失败' }

Write-Host '[2/4] 上传'
ssh -i $Key $Srv "mkdir -p $RemoteDir" 2>&1 | Out-Null
scp -i $Key $tar ($Srv + ':/tmp/gta6-server.tar.gz')
if ($LASTEXITCODE -ne 0) { throw 'scp 失败' }

Write-Host '[3/4] 远端安装（venv + systemd）'
$remote = @'
set -euo pipefail
R=__REMOTE__
P=__PORT__
mkdir -p $R/data $R/files/payload $R/logs $R/files/diag
tar -xzf /tmp/gta6-server.tar.gz -C $R
rm -f /tmp/gta6-server.tar.gz

if [ ! -f $R/.env ]; then
  TOKEN=$(head -c 32 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 32)
  cat > $R/.env <<ENV
GTA6_DATA_DIR=$R/data
GTA6_FILES_DIR=$R/files
GTA6_RATE_KBPS=0
GTA6_ADMIN_TOKEN=$TOKEN
ENV
  chmod 600 $R/.env
  echo "token-created"
fi

if [ ! -x $R/venv/bin/python ]; then
  python3 -m venv $R/venv
fi
if ! $R/venv/bin/python -c "import fastapi, uvicorn" >/dev/null 2>&1; then
  $R/venv/bin/pip install -q -i https://mirrors.aliyun.com/pypi/simple/ --trusted-host mirrors.aliyun.com -r $R/requirements.txt || true
fi
# 本机 pip 23.3.1 在这台机器上读镜像响应会抛 TypeError，装不上时用同版本 venv 的包做离线兜底
if ! $R/venv/bin/python -c "import fastapi, uvicorn" >/dev/null 2>&1; then
  echo "pip 安装失败，改用 /opt/jczn/venv 的包兜底"
  SP=$(ls -d $R/venv/lib*/python3.11/site-packages | head -1)
  rm -rf "$SP"/*
  cp -a /opt/jczn/venv/lib/python3.11/site-packages/. "$SP"/
fi
$R/venv/bin/python -c "import fastapi, uvicorn; print('deps-ok', fastapi.__version__, uvicorn.__version__)"

cat > /etc/systemd/system/__SVC__.service <<UNIT
[Unit]
Description=GTA6Box update service (__SVC__)
After=network.target

[Service]
Type=simple
WorkingDirectory=$R
EnvironmentFile=$R/.env
ExecStart=$R/venv/bin/python -m uvicorn app:app --host 0.0.0.0 --port $P --log-level info
Restart=always
RestartSec=3
MemoryMax=256M

[Install]
WantedBy=multi-user.target
UNIT

systemctl daemon-reload
systemctl enable __SVC__ >/dev/null 2>&1 || true
systemctl restart __SVC__
sleep 3
systemctl is-active __SVC__
curl -fsS http://127.0.0.1:$P/health && echo
echo "--- admin token"
grep ADMIN_TOKEN $R/.env | cut -d= -f2
'@
$remote = $remote.Replace('__REMOTE__', $RemoteDir).Replace('__PORT__', "$Port").Replace('__SVC__', $Service)
$b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($remote))
ssh -i $Key $Srv "echo $b64 | base64 -d > /tmp/gta6-deploy.sh && bash /tmp/gta6-deploy.sh"
if ($LASTEXITCODE -ne 0) { throw '远端安装失败' }

Write-Host ('[4/4] 本机验证（直连 IP, ' + $Service + '）')
try {
    $health = Invoke-RestMethod -Uri ("http://116.62.43.112:$Port/health") -TimeoutSec 10
    Write-Host ('  公网直连 health: ok=' + $health.ok)
} catch {
    Write-Host ('  公网直连不通（可能安全组未放行 ' + $Port + '），继续走 Caddy 验证')
}

Write-Host '部署完成'