#!/usr/bin/env bash
set -euo pipefail

if [[ $EUID -ne 0 ]]; then
    echo 'Запустите установщик через sudo.' >&2
    exit 1
fi

if [[ $(uname -m) != x86_64 ]] || ! /usr/bin/python3 -c 'import sqlite3, sys; from zoneinfo import ZoneInfo; ZoneInfo("Europe/Moscow"); sys.exit(sys.version_info < (3, 10))'; then
    echo 'Требуется Linux x86-64 с Python 3.10+ и системными модулями SQLite и tzdata.' >&2
    exit 1
fi

root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
service=print-station.service
code=/opt/print-station
configuration=/etc/print-station
state=/var/lib/print-station

exec 9>/run/lock/print-station-install.lock
flock -x 9

if ! getent group print-station >/dev/null; then
    groupadd --system print-station
fi
if ! id print-station >/dev/null 2>&1; then
    useradd --system --gid print-station --home-dir "$state" --no-create-home --shell /usr/sbin/nologin print-station
fi

install -d -o root -g root -m 0755 "$code" "$code/releases"
if [[ ! -d "$configuration" ]]; then
    install -d -o root -g print-station -m 0750 "$configuration"
fi
if [[ ! -d "$state" ]]; then
    install -d -o print-station -g print-station -m 0750 "$state"
fi
if [[ ! -e "$configuration/config.json" ]]; then
    install -o root -g print-station -m 0640 "$root/packaging/config.example.json" "$configuration/config.json"
fi

release=$(mktemp -d "$code/releases/0.1.2.XXXXXXXX")
trap 'rm -rf -- "$release"' EXIT
chmod 0755 "$release"
install -d -m 0755 "$release/print_station/static"
install -m 0644 "$root"/app/print_station/*.py "$release/print_station/"
install -m 0644 "$root/app/print_station/static/"{station.css,printer.svg} "$release/print_station/static/"
runuser -u print-station -- env PYTHONDONTWRITEBYTECODE=1 PYTHONPATH="$release" /usr/bin/python3 -m print_station check

install -m 0644 "$root/packaging/$service" "/etc/systemd/system/$service"
ln -s "releases/${release##*/}" "$release/link"
trap - EXIT
mv -Tf -- "$release/link" "$code/app"
systemctl daemon-reload
systemctl enable "$service"

if systemctl is-active --quiet "$service"; then
    systemctl restart "$service"
fi
echo 'Установка завершена. Для первого запуска выполните sudo systemctl start print-station.service.'
