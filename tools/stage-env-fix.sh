set -e
T=$(grep '^ADMIN_TOKEN=' /opt/gta6-staging/.env | cut -d= -f2)
printf 'GTA6_ADMIN_TOKEN=%s\nGTA6_DATA_DIR=/opt/gta6-staging/data\nGTA6_FILES_DIR=/opt/gta6-staging/files\nGTA6_READONLY_FILES=1\nGTA6_RATE_KBPS=0\n' "$T" > /opt/gta6-staging/.env
chmod 600 /opt/gta6-staging/.env
systemctl restart gta6-staging
sleep 3
systemctl is-active gta6-staging
grep -c GTA6_ADMIN_TOKEN /opt/gta6-staging/.env