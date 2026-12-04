#!/bin/sh
set -eu
PATH=/usr/sbin:/usr/bin:/sbin:/bin
export PATH

dir=/var/lib/roomyswap
file="$dir/swapfile"
unit=var-lib-roomyswap-swapfile.swap
definition="/etc/systemd/system/$unit"

fail() { printf '%s\n' "$*" >&2; exit 1; }
active() { awk -v file="$file" 'NR > 1 && $1 == file { active = 1 } END { exit !active }' /proc/swaps; }
definition_text() {
    cat <<EOF
[Unit]
Description=Roomy managed swap file

[Swap]
What=$file

[Install]
WantedBy=swap.target
EOF
}

[ "$(id -u)" -eq 0 ] || fail 'Требуются права администратора.'
[ -d /run/systemd/system ] || fail 'Установка подкачки требует systemd.'
case "${1:-}" in
    install)
        [ "$#" -eq 2 ] || fail 'Укажите размер в МиБ.'
        case "$2" in ''|0*|*[!0-9]*) fail 'Недопустимый размер.' ;; esac
        [ "${#2}" -le 5 ] && [ "$2" -ge 256 ] && [ "$2" -le 32768 ] || fail 'Размер должен быть от 256 до 32768 МиБ.'
        ;;
    remove) [ "$#" -eq 1 ] || fail 'Лишние параметры.' ;;
    *) fail 'Неизвестная операция.' ;;
esac

if [ "$1" = install ] && [ ! -e "$dir" ] && [ ! -L "$dir" ]; then
    install -d -m 700 -- "$dir"
fi
[ ! -L "$dir" ] && [ -d "$dir" ] && [ "$(stat -c '%u:%a' -- "$dir")" = 0:700 ] ||
    fail 'Каталог Roomy для подкачки отсутствует или недоступен.'
exec 9>"$dir/lock"
flock -n 9 || fail 'Применяется другая настройка подкачки Roomy.'

if [ "$1" = remove ]; then
    [ ! -L "$definition" ] && [ -f "$definition" ] && definition_text | cmp -s - "$definition" ||
        fail 'Системная запись Roomy не найдена или была изменена.'
    [ ! -L "$file" ] && [ -f "$file" ] && [ "$(stat -c '%u:%a:%h' -- "$file")" = 0:600:1 ] ||
        fail 'Файл подкачки Roomy отсутствует или был изменён.'
    systemctl stop "$unit"
    if active; then fail 'Ядро продолжает использовать файл подкачки Roomy.'; fi
    systemctl disable "$unit"
    rm -- "$definition" "$file"
    systemctl daemon-reload
    printf '%s\n' 'Файл подкачки Roomy снят.'
    exit 0
fi

[ "$(findmnt -rn -o FSTYPE --target "$dir")" = ext4 ] || fail 'Автоматическая установка поддерживается на ext4.'
[ ! -e "$definition" ] && [ ! -L "$definition" ] && [ ! -e "$file" ] && [ ! -L "$file" ] ||
    fail 'Файл подкачки или системная запись уже существуют.'
free=$(df -Pm -- "$dir" | awk 'NR == 2 { print $4 }')
[ "${free:-0}" -ge "$(($2 + 1024))" ] || fail 'После установки должно остаться не менее 1 ГиБ свободного места.'

umask 077
temp_unit=$(mktemp /etc/systemd/system/.roomy-swap.XXXXXXXX)
definition_created=0
ready=0
cleanup() {
    rm -f -- "$temp_unit"
    if [ "$ready" -eq 0 ]; then
        if [ "$definition_created" -eq 1 ]; then
            systemctl disable --now "$unit" >/dev/null 2>&1 || true
            if active; then return; fi
            rm -f -- "$definition"
            systemctl daemon-reload >/dev/null 2>&1 || true
        fi
        if ! active; then rm -f -- "$file"; fi
    fi
}
trap cleanup EXIT
trap 'exit 1' HUP INT TERM
printf 'Создаётся отдельный файл подкачки Roomy размером %s МиБ.\n' "$2"
fallocate -l "${2}M" -- "$file"
mkswap "$file"
definition_text > "$temp_unit"
chmod 644 "$temp_unit"
ln -- "$temp_unit" "$definition"
definition_created=1
systemctl daemon-reload
systemctl enable --now "$unit"
active || fail 'Ядро не активировало файл подкачки Roomy.'
ready=1
printf '%s\n' 'Файл подкачки Roomy активирован и будет подключаться при загрузке.'
