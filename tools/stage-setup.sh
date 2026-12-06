set -e
# 1) 建 staging 目录（代码从线上拷，数据/文件独立）
mkdir -p /opt/gta6-staging/data /opt/gta6-staging/files
cp -f /opt/gta6/app.py /opt/gta6/store.py /opt/gta6-staging/
cp -rf /opt/gta6/web /opt/gta6/tools /opt/gta6-staging/ 2>/dev/null || true
ln -sfn /opt/gta6/venv /opt/gta6-staging/venv
# 2) 文件目录用硬链接复用（不占空间；staging 删/换不影响线上 inode）
if [ -d /opt/gta6/files/payload ]; then cp -al /opt/gta6/files/payload /opt/gta6-staging/files/ 2>/dev/null || cp -r /opt/gta6/files/payload /opt/gta6-staging/files/; fi
if [ -d /opt/gta6/files/client ]; then cp -al /opt/gta6/files/client /opt/gta6-staging/files/ 2>/dev/null || cp -r /opt/gta6/files/client /opt/gta6-staging/files/; fi
cp -f /opt/gta6/files/manifest.json /opt/gta6-staging/files/manifest.json 2>/dev/null || true
cp -f /opt/gta6/files/baseline.txt /opt/gta6-staging/files/baseline.txt 2>/dev/null || true
mkdir -p /opt/gta6-staging/files/diag
# 3) staging 用自己的 .env（独立 ADMIN_TOKEN）
if [ ! -f /opt/gta6-staging/.env ]; then printf 'ADMIN_TOKEN=%s\n' "$(openssl rand -hex 20)" > /opt/gta6-staging/.env; chmod 600 /opt/gta6-staging/.env; fi
# 4) systemd 单元
cat > /etc/systemd/system/gta6-staging.service <<'EOF'
[Unit]
Description=GTA6Box update service (staging)
After=network.target

[Service]
Type=simple
WorkingDirectory=/opt/gta6-staging
EnvironmentFile=/opt/gta6-staging/.env
Environment=GTA6_DATA_DIR=/opt/gta6-staging/data
Environment=GTA6_FILES_DIR=/opt/gta6-staging/files
ExecStart=/opt/gta6/venv/bin/python -m uvicorn app:app --host 0.0.0.0 --port 8768 --log-level info
Restart=always
RestartSec=3
MemoryMax=256M

[Install]
WantedBy=multi-user.target
EOF
systemctl daemon-reload
systemctl enable --now gta6-staging
sleep 3
systemctl is-active gta6-staging