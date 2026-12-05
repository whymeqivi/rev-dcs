#!/usr/bin/env bash
# ==============================================================================
# DocumentControlVerifier — Linux Automated Production Deployment Script
#
# ПАСПОРТ СКРИПТА:
# Назначение: Автоматическое развёртывание Verifier и Nginx «с нуля» на чистом Linux-сервере.
# Поддерживаемые ОС: Debian 11/12, Ubuntu 22.04/24.04, RHEL/Rocky/AlmaLinux 8/9.
#
# ЧТО ВЫПОЛНЯЕТ СКРИПТ:
# 1. Проверяет права root.
# 2. Устанавливает официальный Nginx через доверенный системный пакетный менеджер (APT/DNF).
# 3. Создаёт системного пользователя без шелла: dcs-verifier (UID системный, /usr/sbin/nologin).
# 4. Настраивает права доступа: добавляет пользователя Nginx (www-data / nginx)
#    в группу dcs-verifier для безопасной работы с UNIX Domain Socket (/run/dcs-verifier/).
# 5. Создаёт защищённые директории:
#    - /opt/dcs-verifier (бинарные файлы)
#    - /etc/dcs-verifier (конфигурация окружения dcs-verifier.env, права 0750)
#    - /var/lib/dcs-verifier (база данных SQLite, права 0750)
#    - /var/log/dcs-verifier (журналы Serilog, права 0750)
# 6. Устанавливает и активирует службу systemd (с CIS песочницей).
# 7. Устанавливает и проверяет (nginx -t) конфигурацию Nginx.
# 8. Запускает службу и прокси-сервер.
# ==============================================================================

set -euo pipefail

# Цвета вывода
RED='\033[0;31m'
GREEN='\033[0;32m'
CYAN='\033[0;36m'
YELLOW='\033[1;33m'
NC='\033[0m'

echo -e "${CYAN}==================================================================${NC}"
echo -e "${CYAN}   DocumentControlVerifier — Автоматическое развёртывание Linux   ${NC}"
echo -e "${CYAN}==================================================================${NC}"

# 1. Проверка прав root
if [ "$EUID" -ne 0 ]; then
    echo -e "${RED}[ОШИБКА] Данный скрипт должен быть запущен с правами root (sudo)!${NC}"
    exit 1
fi

APP_DIR="/opt/dcs-verifier"
ETC_DIR="/etc/dcs-verifier"
DATA_DIR="/var/lib/dcs-verifier"
LOG_DIR="/var/log/dcs-verifier"
RUN_DIR="/run/dcs-verifier"
RUNTIME="${DCS_RUNTIME:-linux-x64}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "${SCRIPT_DIR}/../.." && pwd)"

if [ -f "${ROOT_DIR}/run-configurator.sh" ]; then
    chmod +x "${ROOT_DIR}/run-configurator.sh"
fi
if [ -f "${ROOT_DIR}/start-verifier.sh" ]; then
    chmod +x "${ROOT_DIR}/start-verifier.sh"
fi
if [ -f "${SCRIPT_DIR}/update.sh" ]; then
    chmod +x "${SCRIPT_DIR}/update.sh"
fi
if [ -f "${ROOT_DIR}/deploy/cli/rev-dcs" ]; then
    chmod +x "${ROOT_DIR}/deploy/cli/rev-dcs"
fi

# 2. Определение пакетного менеджера и установка Nginx
echo -e "\n${CYAN}[1/7] Установка официального Nginx через системный пакетный менеджер...${NC}"
if command -v apt-get >/dev/null 2>&1; then
    NGINX_USER="www-data"
    export DEBIAN_FRONTEND=noninteractive
    apt-get update -qq
    apt-get install -y -qq nginx curl
elif command -v dnf >/dev/null 2>&1; then
    NGINX_USER="nginx"
    dnf install -y nginx curl
elif command -v yum >/dev/null 2>&1; then
    NGINX_USER="nginx"
    yum install -y nginx curl
else
    echo -e "${RED}[ОШИБКА] Не поддерживаемый пакетный менеджер. Установите Nginx вручную.${NC}"
    exit 1
fi
echo -e "${GREEN}[OK] Nginx успешно установлен.${NC}"

# 3. Создание системного пользователя dcs-verifier
echo -e "\n${CYAN}[2/7] Создание системного пользователя dcs-verifier...${NC}"
if ! id -u dcs-verifier >/dev/null 2>&1; then
    useradd --system --no-create-home --user-group --shell /usr/sbin/nologin dcs-verifier
    echo -e "${GREEN}[OK] Создан пользователь dcs-verifier:dcs-verifier.${NC}"
else
    echo -e "${YELLOW}[ИНФО] Пользователь dcs-verifier уже существует.${NC}"
fi

# Добавляем пользователя Nginx в группу dcs-verifier (для доступа к UNIX Domain Socket)
usermod -aG dcs-verifier "${NGINX_USER}"
echo -e "${GREEN}[OK] Пользователь веб-сервера (${NGINX_USER}) добавлен в группу dcs-verifier.${NC}"

# 4. Создание изолированных системных директорий
echo -e "\n${CYAN}[3/7] Создание изолированных директорий с ограниченными правами...${NC}"
mkdir -p "${APP_DIR}" "${ETC_DIR}" "${DATA_DIR}" "${LOG_DIR}" "${RUN_DIR}"

if [ ! -f "${ETC_DIR}/dcs-verifier.env" ]; then
    cat > "${ETC_DIR}/dcs-verifier.env" <<'EOF'
# Переменные окружения узла DocumentControl.Verifier (Ed25519 + токены маршрутов):
# DCS_PUBLIC_KEY=
# DCS_SYNC_ROUTE_TOKEN=
# DCS_HEALTH_ROUTE_TOKEN=
EOF
fi

chown -R dcs-verifier:dcs-verifier "${APP_DIR}" "${DATA_DIR}" "${LOG_DIR}" "${RUN_DIR}"
chown -R root:dcs-verifier "${ETC_DIR}"

chmod 0750 "${ETC_DIR}" "${DATA_DIR}" "${LOG_DIR}"
chmod 0640 "${ETC_DIR}/dcs-verifier.env"
chmod 0755 "${RUN_DIR}"
echo -e "${GREEN}[OK] Директории созданы и защищены (права 0750).${NC}"

# 5. Размещение файлов приложения и конфигуратора
echo -e "\n${CYAN}[4/7] Размещение бинарных файлов приложения и конфигуратора в ${APP_DIR}...${NC}"
CONFIGURATOR_DIR="${APP_DIR}/configurator"
mkdir -p "${CONFIGURATOR_DIR}"

if [ -d "${ROOT_DIR}/bin/publish/${RUNTIME}" ]; then
    echo -e "${CYAN}Копирование файлов сборки из bin/publish/${RUNTIME} в ${APP_DIR}...${NC}"
    cp -r "${ROOT_DIR}/bin/publish/${RUNTIME}/"* "${APP_DIR}/"
    if [ -d "${ROOT_DIR}/bin/publish/configurator" ]; then
        cp -r "${ROOT_DIR}/bin/publish/configurator/"* "${CONFIGURATOR_DIR}/"
    fi
    chown -R dcs-verifier:dcs-verifier "${APP_DIR}"
    chmod +x "${APP_DIR}/DocumentControl.Verifier"
    [ -f "${CONFIGURATOR_DIR}/DocumentControl.Verifier.Configurator" ] && chmod +x "${CONFIGURATOR_DIR}/DocumentControl.Verifier.Configurator"
    echo -e "${GREEN}[OK] Исполняемые файлы скопированы.${NC}"
elif command -v dotnet >/dev/null 2>&1 && [ -f "${ROOT_DIR}/src/DocumentControl.Verifier/DocumentControl.Verifier.csproj" ]; then
    echo -e "${CYAN}Публикация DocumentControlVerifier.slnx (${RUNTIME}) в ${APP_DIR}...${NC}"
    export DOTNET_CLI_TELEMETRY_OPTOUT=1
    export DOTNET_NOLOGO=1
    dotnet publish "${ROOT_DIR}/src/DocumentControl.Verifier/DocumentControl.Verifier.csproj" \
        -c Release -r "${RUNTIME}" --self-contained false -o "${APP_DIR}"
    if [ -f "${ROOT_DIR}/tools/DocumentControl.Verifier.Configurator/DocumentControl.Verifier.Configurator.csproj" ]; then
        dotnet publish "${ROOT_DIR}/tools/DocumentControl.Verifier.Configurator/DocumentControl.Verifier.Configurator.csproj" \
            -c Release -r "${RUNTIME}" --self-contained false -o "${CONFIGURATOR_DIR}"
    fi
    chown -R dcs-verifier:dcs-verifier "${APP_DIR}"
    chmod +x "${APP_DIR}/DocumentControl.Verifier"
    [ -f "${CONFIGURATOR_DIR}/DocumentControl.Verifier.Configurator" ] && chmod +x "${CONFIGURATOR_DIR}/DocumentControl.Verifier.Configurator"
    echo -e "${GREEN}[OK] Проекты Verifier и Configurator опубликованы в ${APP_DIR}.${NC}"
elif [ -f "${APP_DIR}/DocumentControl.Verifier" ]; then
    echo -e "${YELLOW}[ИНФО] Используются уже существующие бинарные файлы в ${APP_DIR}.${NC}"
    chown -R dcs-verifier:dcs-verifier "${APP_DIR}"
    chmod +x "${APP_DIR}/DocumentControl.Verifier"
else
    echo -e "${RED}[ОШИБКА] Не найден dotnet SDK в PATH (/usr/bin/dotnet) и отсутствуют предсобранные бинарники в bin/publish/${RUNTIME}.${NC}" >&2
    echo -e "${YELLOW}Установите системный .NET 8 SDK (НЕ через snap!) и повторите запуск:${NC}" >&2
    echo -e "  • Ubuntu 22.04/24.04 / Debian: sudo apt-get update && sudo apt-get install -y dotnet-sdk-8.0" >&2
    echo -e "  • Ubuntu 26.04+ / прочие Linux: curl -sSL https://dot.net/v1/dotnet-install.sh | sudo bash /dev/stdin --channel 8.0 --install-dir /usr/share/dotnet && sudo ln -sf /usr/share/dotnet/dotnet /usr/bin/dotnet" >&2
    exit 1
fi

# Копирование update.sh, установка глобального CLI /usr/local/bin/rev-dcs и регистрация в /etc/rev-dcs/paths.env (с сохранением MASTER_*)
merge_paths_env() {
    local env_file="$1"
    local key="$2"
    local val="$3"
    mkdir -p "$(dirname "$env_file")"
    local tmp_file
    tmp_file="$(mktemp)"
    if [ -f "$env_file" ]; then
        grep -v -E "^[[:space:]]*(export[[:space:]]+)?${key}=" "$env_file" > "$tmp_file" || true
    fi
    printf '%s="%s"\n' "$key" "$val" >> "$tmp_file"
    mv "$tmp_file" "$env_file"
    chmod 0644 "$env_file"
}

if [ -f "${SCRIPT_DIR}/update.sh" ]; then
    install -m 0755 "${SCRIPT_DIR}/update.sh" "${APP_DIR}/update.sh"
fi
if [ -f "${ROOT_DIR}/deploy/cli/rev-dcs" ]; then
    install -m 0755 "${ROOT_DIR}/deploy/cli/rev-dcs" /usr/local/bin/rev-dcs
fi
merge_paths_env "/etc/rev-dcs/paths.env" "NODE_ROOT" "${ROOT_DIR}"
merge_paths_env "/etc/rev-dcs/paths.env" "NODE_DEPLOY_DIR" "${APP_DIR}"

# 6. Установка и активация службы systemd
echo -e "\n${CYAN}[5/7] Установка службы systemd...${NC}"
cp "${ROOT_DIR}/deploy/systemd/dcs-verifier.service" /etc/systemd/system/dcs-verifier.service
chmod 0644 /etc/systemd/system/dcs-verifier.service
systemctl daemon-reload
systemctl enable dcs-verifier.service
echo -e "${GREEN}[OK] Служба dcs-verifier зарегистрирована в systemd.${NC}"

# 7. Настройка Nginx
echo -e "\n${CYAN}[6/7] Настройка конфигурации Nginx...${NC}"
if [ -d "/etc/nginx/sites-available" ]; then
    cp "${ROOT_DIR}/deploy/nginx/dcs-verifier.conf" /etc/nginx/sites-available/dcs-verifier.conf
    ln -sf /etc/nginx/sites-available/dcs-verifier.conf /etc/nginx/sites-enabled/dcs-verifier.conf
    rm -f /etc/nginx/sites-enabled/default
else
    cp "${ROOT_DIR}/deploy/nginx/dcs-verifier.conf" /etc/nginx/conf.d/dcs-verifier.conf
fi

# Проверка корректности конфигурации Nginx
echo -e "${CYAN}Проверка синтаксиса Nginx (nginx -t)...${NC}"
nginx -t
echo -e "${GREEN}[OK] Синтаксис Nginx корректен.${NC}"

# 8. Запуск и финальный статус
echo -e "\n${CYAN}[7/7] Запуск сервисов dcs-verifier и nginx...${NC}"
systemctl restart dcs-verifier.service || true
systemctl restart nginx

echo -e "\n${GREEN}==================================================================${NC}"
echo -e "${GREEN}   Развёртывание успешно завершено!                               ${NC}"
echo -e "${GREEN}==================================================================${NC}"
echo -e "Служба Verifier:  systemctl status dcs-verifier"
echo -e "Веб-сервер Nginx: systemctl status nginx"
echo -e "Журнал логов:     journalctl -u dcs-verifier -f"
echo -e "База данных:      ${DATA_DIR}/public_registry.db"
echo -e "Файл окружения:   ${ETC_DIR}/dcs-verifier.env"
echo -e "Конфигуратор CLI: rev-dcs node conf"
echo -e "Обновление CLI:   rev-dcs node update"
echo -e "Статус CLI:       rev-dcs status"
