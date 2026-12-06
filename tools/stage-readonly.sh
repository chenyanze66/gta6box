set -e
if ! grep -q GTA6_READONLY_FILES /etc/systemd/system/gta6-staging.service; then
  sed -i '/Environment=GTA6_FILES_DIR=/a Environment=GTA6_READONLY_FILES=1' /etc/systemd/system/gta6-staging.service
  systemctl daemon-reload
fi
systemctl restart gta6-staging
sleep 2
systemctl is-active gta6-staging