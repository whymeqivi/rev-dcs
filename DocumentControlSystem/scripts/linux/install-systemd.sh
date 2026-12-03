#!/usr/bin/env bash
# ==============================================================================
# DocumentControlSystem — Linux Systemd Production Installer
#
# Назначение:
#   Публикует DocumentControl.Web и DocumentControl.Worker (Release) в /opt/doccontrol,
#   создаёт общего системного пользователя `doccontrol` (чтобы обе службы безопасно
#   работали с единым ключом Ed25519 с правами chmod 600 и общей БД SQLite WAL),
#   проверяет наличие шрифтов DejaVu/Liberation для PDF-штампов и активирует
#   службы systemd `dcs-web.service` и `dcs-worker.service` (Type=notify).
# ==============================================================================

set -euo pipefail

RED='\033[0;31m'
GREEN='\033[0;32m'
CYAN='\033[0;36m'
YELLOW='\033[1;33m'
NC='\033[0m'

if [ "$EUID" -ne 0 ]; then
    echo -e "${RED}[ОШИБКА] Запустите скрипт с правами root: sudo $0${NC}"
    exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"

APP_ROOT="/opt/doccontrol"
WEB_DIR="${APP_ROOT}/web"
WORKER_DIR="${APP_ROOT}/worker"
CONFIGURATOR_DIR="${APP_ROOT}/configurator"
ETC_DIR="/etc/doccontrol"
STATE_DIR="/var/lib/doccontrol"
DATA_DIR="${STATE_DIR}/data"
KEYS_DIR="${STATE_DIR}/keys"
LOGS_DIR="${STATE_DIR}/logs"
SYS_LOG_DIR="/var/log/doccontrol"
STORAGE_DIR="/srv/doccontrol"
RUNTIME="${DCS_RUNTIME:-linux-x64}"

echo -e "${CYAN}==================================================================${NC}"
echo -e "${CYAN}   DocumentControlSystem — Установка служб systemd (dcs-web/worker)${NC}"
echo -e "${CYAN}==================================================================${NC}"

# 1. Проверка шрифтов для PDF-штампов
echo -e "\n${CYAN}[1/6] Проверка системных шрифтов TrueType для PDF QR-штампов...${NC}"
FONT_FOUND=0
for font_path in \
    "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf" \
    "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf" \
    "/usr/share/fonts/TTF/DejaVuSans-Bold.ttf" \
    "/usr/share/fonts/dejavu/DejaVuSans-Bold.ttf" \
    "/usr/share/fonts/dejavu-sans-fonts/DejaVuSans-Bold.ttf"; do
    if [ -f "$font_path" ]; then
        FONT_FOUND=1
        break
    fi
done

if [ "$FONT_FOUND" -eq 0 ]; then
    echo -e "${YELLOW}[ВНИМАНИЕ] Шрифт DejaVuSans-Bold.ttf не найден. Попытка автоустановки...${NC}"
    if command -v apt-get >/dev/null 2>&1; then
        DEBIAN_FRONTEND=noninteractive apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq fonts-dejavu-core || true
    elif command -v dnf >/dev/null 2>&1; then
        dnf install -y dejavu-sans-fonts || true
    elif command -v yum >/dev/null 2>&1; then
        yum install -y dejavu-sans-fonts || true
    fi
fi

# 2. Создание общего системного пользователя doccontrol
echo -e "\n${CYAN}[2/6] Проверка системного пользователя doccontrol...${NC}"
if ! id -u doccontrol >/dev/null 2>&1; then
    useradd --system --no-create-home --user-group --shell /usr/sbin/nologin doccontrol
    echo -e "${GREEN}[OK] Создан пользователь doccontrol:doccontrol.${NC}"
else
    echo -e "${YELLOW}[ИНФО] Пользователь doccontrol уже существует.${NC}"
fi

# 3. Создание защищённых директорий
echo -e "\n${CYAN}[3/6] Подготовка системных каталогов...${NC}"
systemctl stop dcs-worker.service dcs-web.service 2>/dev/null || true

mkdir -p "${WEB_DIR}" "${WORKER_DIR}" "${CONFIGURATOR_DIR}" "${ETC_DIR}" \
         "${DATA_DIR}" "${KEYS_DIR}" "${LOGS_DIR}" \
         "${SYS_LOG_DIR}" "${STORAGE_DIR}"

chown -R doccontrol:doccontrol "${APP_ROOT}" "${ETC_DIR}" "${STATE_DIR}" "${SYS_LOG_DIR}" "${STORAGE_DIR}"
chmod 0750 "${STATE_DIR}" "${DATA_DIR}" "${LOGS_DIR}" "${SYS_LOG_DIR}" "${ETC_DIR}"
chmod 0700 "${KEYS_DIR}"
if [ -f "${KEYS_DIR}/dcs_master.key" ]; then
    chown doccontrol:doccontrol "${KEYS_DIR}/dcs_master.key"
    chmod 0600 "${KEYS_DIR}/dcs_master.key"
fi

# 4. Публикация проектов (или копирование готовых артефактов)
echo -e "\n${CYAN}[4/6] Публикация DocumentControl.Web, DocumentControl.Worker и DocumentControl.Configurator...${NC}"
# Снимаем существующие симлинки перед publish, чтобы не перезаписать конфиги в /etc/doccontrol
[ -L "${WEB_DIR}/appsettings.json" ]    && rm -f "${WEB_DIR}/appsettings.json"
[ -L "${WEB_DIR}/nodes.json" ]          && rm -f "${WEB_DIR}/nodes.json"
[ -L "${WORKER_DIR}/appsettings.json" ] && rm -f "${WORKER_DIR}/appsettings.json"
[ -L "${WORKER_DIR}/nodes.json" ]       && rm -f "${WORKER_DIR}/nodes.json"
if command -v dotnet >/dev/null 2>&1 && [ -f "${REPO_ROOT}/src/DocumentControl.Web/DocumentControl.Web.csproj" ]; then
    export DOTNET_CLI_TELEMETRY_OPTOUT=1
    export DOTNET_NOLOGO=1
    dotnet publish "${REPO_ROOT}/src/DocumentControl.Web/DocumentControl.Web.csproj" \
        -c Release -r "${RUNTIME}" --self-contained false -o "${WEB_DIR}"
    dotnet publish "${REPO_ROOT}/src/DocumentControl.Worker/DocumentControl.Worker.csproj" \
        -c Release -r "${RUNTIME}" --self-contained false -o "${WORKER_DIR}"
    if [ -f "${REPO_ROOT}/tools/DocumentControl.Configurator/DocumentControl.Configurator.csproj" ]; then
        dotnet publish "${REPO_ROOT}/tools/DocumentControl.Configurator/DocumentControl.Configurator.csproj" \
            -c Release -r "${RUNTIME}" --self-contained false -o "${CONFIGURATOR_DIR}"
    fi
elif [ -d "${REPO_ROOT}/bin/publish/web" ] && [ -d "${REPO_ROOT}/bin/publish/worker" ]; then
    cp -r "${REPO_ROOT}/bin/publish/web/"* "${WEB_DIR}/"
    cp -r "${REPO_ROOT}/bin/publish/worker/"* "${WORKER_DIR}/"
    if [ -d "${REPO_ROOT}/bin/publish/configurator" ]; then
        cp -r "${REPO_ROOT}/bin/publish/configurator/"* "${CONFIGURATOR_DIR}/"
    fi
else
    echo -e "${RED}[ОШИБКА] Не найден dotnet SDK или предварительно собранные бинарные файлы.${NC}"
    exit 1
fi

# Общие редактируемые конфигурационные файлы в /etc/doccontrol (единый nodes.json для Web и Worker)
if [ ! -f "${ETC_DIR}/nodes.json" ]; then
    if [ -f "${WEB_DIR}/nodes.json" ]; then
        cp "${WEB_DIR}/nodes.json" "${ETC_DIR}/nodes.json"
    else
        echo '{"VerifierNodes":{"Nodes":[]}}' > "${ETC_DIR}/nodes.json"
    fi
fi
if [ ! -f "${ETC_DIR}/web.appsettings.json" ] && [ -f "${WEB_DIR}/appsettings.json" ]; then
    cp "${WEB_DIR}/appsettings.json" "${ETC_DIR}/web.appsettings.json"
fi
if [ ! -f "${ETC_DIR}/worker.appsettings.json" ] && [ -f "${WORKER_DIR}/appsettings.json" ]; then
    cp "${WORKER_DIR}/appsettings.json" "${ETC_DIR}/worker.appsettings.json"
fi

ln -sf "${ETC_DIR}/nodes.json" "${WEB_DIR}/nodes.json"
ln -sf "${ETC_DIR}/nodes.json" "${WORKER_DIR}/nodes.json"
ln -sf "${ETC_DIR}/web.appsettings.json" "${WEB_DIR}/appsettings.json"
ln -sf "${ETC_DIR}/worker.appsettings.json" "${WORKER_DIR}/appsettings.json"

chown -R doccontrol:doccontrol "${APP_ROOT}" "${ETC_DIR}"
chmod 0640 "${ETC_DIR}/"*.json
chmod +x "${WEB_DIR}/DocumentControl.Web" "${WORKER_DIR}/DocumentControl.Worker"
if [ -f "${CONFIGURATOR_DIR}/DocumentControl.Configurator" ]; then
    chmod +x "${CONFIGURATOR_DIR}/DocumentControl.Configurator"
fi

# Копирование update.sh, установка глобального CLI /usr/local/bin/rev-dcs и регистрация в /etc/rev-dcs/paths.env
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
    install -m 0755 "${SCRIPT_DIR}/update.sh" "${APP_ROOT}/update.sh"
fi
if [ -f "${REPO_ROOT}/scripts/cli/rev-dcs" ]; then
    install -m 0755 "${REPO_ROOT}/scripts/cli/rev-dcs" /usr/local/bin/rev-dcs
fi
merge_paths_env "/etc/rev-dcs/paths.env" "MASTER_ROOT" "${REPO_ROOT}"
merge_paths_env "/etc/rev-dcs/paths.env" "MASTER_DEPLOY_DIR" "${APP_ROOT}"

# 5. Регистрация unit-файлов systemd
echo -e "\n${CYAN}[5/6] Установка и регистрация dcs-web.service и dcs-worker.service...${NC}"
cp "${SCRIPT_DIR}/dcs-web.service" /etc/systemd/system/dcs-web.service
cp "${SCRIPT_DIR}/dcs-worker.service" /etc/systemd/system/dcs-worker.service
chmod 0644 /etc/systemd/system/dcs-web.service /etc/systemd/system/dcs-worker.service

systemctl daemon-reload
systemctl enable dcs-web.service dcs-worker.service

# 6. Запуск служб
echo -e "\n${CYAN}[6/6] Запуск служб dcs-web и dcs-worker...${NC}"
systemctl restart dcs-web.service
systemctl restart dcs-worker.service

echo -e "\n${GREEN}==================================================================${NC}"
echo -e "${GREEN}   Службы DCS Master успешно развёрнуты!                          ${NC}"
echo -e "${GREEN}==================================================================${NC}"
echo -e "Статус Web    : systemctl status dcs-web"
echo -e "Статус Worker : systemctl status dcs-worker"
echo -e "Логи journald : journalctl -u dcs-web -u dcs-worker -f"
echo -e "База данных   : ${DATA_DIR}/document_control.db"
echo -e "Мастер-ключ   : ${KEYS_DIR}/dcs_master.key (doccontrol:doccontrol, 0600)"
echo -e "Конфигурация  : ${ETC_DIR}/"
echo -e "Конфигуратор  : rev-dcs master conf"
echo -e "Обновление    : rev-dcs master update"
echo -e "Статус CLI    : rev-dcs status"
