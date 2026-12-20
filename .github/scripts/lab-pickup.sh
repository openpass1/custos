#!/bin/bash
# Only run in an empty disposable Debian container. Nothing is exposed to the host.
set -euo pipefail
test -e /.dockerenv && test ! -e /var/www/custos || exit 1
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y --no-install-recommends python3 openssl unzip libicu76 >/dev/null
unzip -p /packages/custos-server.zip server/install.sh >/tmp/install.sh
umask 077
password=$(openssl rand -hex 20)
CUSTOS_ADMIN_PASSWORD="$password" bash /tmp/install.sh --yes --package=/packages/custos-server.zip \
    --url=https://localhost --admin=admin --language=en --timezone=UTC > /tmp/installation
openssl req -new -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=localhost -addext subjectAltName=DNS:localhost \
    -keyout /etc/nginx/key.pem -out /etc/nginx/cert.pem 2>/dev/null
sed -i '/server_name localhost;/a\    listen 127.0.0.1:443 ssl;\n    ssl_certificate /etc/nginx/cert.pem;\n    ssl_certificate_key /etc/nginx/key.pem;' /etc/nginx/sites-available/custos
nginx -t
service nginx reload
# Shorten the normal wait for delivery. All commands still go through signed heartbeats.
mariadb custos -e "INSERT INTO settings (name, value) VALUES ('heartbeat_interval_s', '10') ON DUPLICATE KEY UPDATE value='10'"
groupadd --system custos-restore
useradd --system --gid custos-restore recipient
install -d -o root -g custos-restore -m 0750 /srv/custos-restores
mkdir /opt/custos /srv/test
tar -xzf /packages/custos-linux-x64.tar.gz -C /opt/custos
test "$(/opt/custos/custos version)" = "$1"
export SSL_CERT_FILE=/etc/nginx/cert.pem
/opt/custos/custos agent > /tmp/service.log 2>&1 &
pid=$!
for _ in {1..60}; do test -S /var/run/custos.sock && break; sleep 1; done
python3 -I /lab/lab-linux-upgrade.py prepare "$1" /srv/test
printf '%s\n' "$password" | python3 -I /lab/lab-pickup.py "$pid"
