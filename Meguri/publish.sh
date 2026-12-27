#!/usr/bin/env bash
set -euo pipefail

PUBLISH_SRC="/home/meguri/repos/megurimvc/Meguri/bin/Release/net10.0/publish"
DEPLOY_DIR="/var/www/meguri-fans"
BACKUP_DIR="/var/www/meguri-fans.prev"
SERVICE_NAME="kestrel-meguri-fans.service"
HEALTH_URL="http://127.0.0.1:5000/healthz"
HEALTH_HOST="${HEALTH_HOST:-meguri.fans}"

dotnet publish --configuration Release

systemctl stop "$SERVICE_NAME"

rm -rf "$BACKUP_DIR"
if [ -d "$DEPLOY_DIR" ]; then
    mv "$DEPLOY_DIR" "$BACKUP_DIR"
fi

cp -pr "$PUBLISH_SRC" "$DEPLOY_DIR"
chown -R www-data:www-data "$DEPLOY_DIR"

systemctl start "$SERVICE_NAME"

for i in $(seq 1 30); do
    if curl -fs -H "Host: $HEALTH_HOST" "$HEALTH_URL" >/dev/null 2>&1; then
        echo "Health check passed."
        exit 0
    fi
    sleep 1
done

if curl -fsS -H "Host: $HEALTH_HOST" "$HEALTH_URL" >/dev/null; then
    echo "Health check passed."
    exit 0
fi

echo "Health check failed after deployment." >&2
exit 1
