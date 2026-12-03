#!/usr/bin/env bash
# ==============================================================================
# DocumentControlSystem (Master) — Safe Linux Update Script
#
# Назначение:
#   Безопасное обновление Центра управления (Web, Worker, Configurator) из GitHub
#   с полным сохранением БД SQLite (data/*.db), ключей Ed25519 (keys/*.key)
#   и пользовательских конфигураций (appsettings.json, nodes.json, .env).
#
# Использование:
#   ./scripts/linux/update.sh [--skip-pull] [--dev]
#   rev-dcs master update [--skip-pull] [--dev]
# ==============================================================================

set -euo pipefail

RED='\033[0;31m'
GREEN='\033[0;32m'
CYAN='\033[0;36m'
YELLOW='\033[1;33m'
NC='\033[0m'

SKIP_PULL=0
DEV_ONLY=0

while [ $# -gt 0 ]; do
    case "$1" in
        --skip-pull)
            SKIP_PULL=1
            ;;
        --dev)
            DEV_ONLY=1
            ;;
        -h|--help)
            echo "Использование: $0 [--skip-pull] [--dev]"
            echo "  --skip-pull  Пропустить git pull --ff-only и пересобрать текущее дерево исходников"
            echo "  --dev        Обновить только локальный репозиторий (без публикации в /opt/doccontrol)"
            exit 0
            ;;
        *)
            echo -e "${RED}[ОШИБКА] Неизвестный аргумент: $1${NC}" >&2
            echo "Использование: $0 [--skip-pull] [--dev]" >&2
            exit 1
            ;;
    esac
    shift
done

read_env_key() {
    local file="$1"
    local target_key="$2"
    [ -f "$file" ] || return 0
    local val=""
    while IFS= read -r raw_line || [ -n "$raw_line" ]; do
        local line
        line="$(printf '%s' "$raw_line" | sed -e 's/^[[:space:]]*//' -e 's/[[:space:]]*$//')"
        [ -z "$line" ] && continue
        case "$line" in \#*) continue ;; esac
        line="${line#export }"
        local k="${line%%=*}"
        local v="${line#*=}"
        [ "$k" = "$line" ] && continue
        if [ "$k" = "$target_key" ]; then
            if [[ "$v" == \"*\" && "$v" == *\" ]]; then
                v="${v:1:${#v}-2}"
            elif [[ "$v" == \'*\' && "$v" == *\' ]]; then
                v="${v:1:${#v}-2}"
            fi
            val="$v"
        fi
    done < "$file"
    printf '%s' "$val"
}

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

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CANDIDATE_REPO="$(cd "${SCRIPT_DIR}/../.." 2>/dev/null && pwd || true)"

REPO_ROOT="${DCS_MASTER_ROOT:-}"
if [ -z "$REPO_ROOT" ] && [ -n "$CANDIDATE_REPO" ] && [ -f "${CANDIDATE_REPO}/DocumentControlSystem.slnx" ]; then
    REPO_ROOT="$CANDIDATE_REPO"
fi
if [ -z "$REPO_ROOT" ]; then
    REPO_ROOT="$(read_env_key "/etc/rev-dcs/paths.env" "MASTER_ROOT")"
fi
if [ -z "$REPO_ROOT" ] && [ -n "${SUDO_USER:-}" ] && [ "${SUDO_USER}" != "root" ]; then
    SUDO_HOME="$(getent passwd "${SUDO_USER}" 2>/dev/null | cut -d: -f6 || true)"
    [ -n "$SUDO_HOME" ] && REPO_ROOT="$(read_env_key "${SUDO_HOME}/.config/rev-dcs/paths.env" "MASTER_ROOT")"
fi
if [ -z "$REPO_ROOT" ] && [ -n "${HOME:-}" ]; then
    REPO_ROOT="$(read_env_key "${HOME}/.config/rev-dcs/paths.env" "MASTER_ROOT")"
fi

APP_ROOT="${DCS_MASTER_DEPLOY_DIR:-}"
if [ -z "$APP_ROOT" ]; then
    APP_ROOT="$(read_env_key "/etc/rev-dcs/paths.env" "MASTER_DEPLOY_DIR")"
fi
if [ -z "$APP_ROOT" ]; then
    APP_ROOT="/opt/doccontrol"
fi

WEB_DIR="${APP_ROOT}/web"
WORKER_DIR="${APP_ROOT}/worker"
CONFIGURATOR_DIR="${APP_ROOT}/configurator"
ETC_DIR="/etc/doccontrol"
RUNTIME="${DCS_RUNTIME:-linux-x64}"

IS_PROD=0
if [ "$DEV_ONLY" -eq 0 ]; then
    if [ -d "${WEB_DIR}" ] || [ -d "${WORKER_DIR}" ] || (command -v systemctl >/dev/null 2>&1 && systemctl list-unit-files dcs-web.service 2>/dev/null | grep -q "dcs-web.service"); then
        IS_PROD=1
    fi
fi

echo -e "${CYAN}==================================================================${NC}"
echo -e "${CYAN}   DocumentControlSystem (Master) — Безопасное обновление Linux   ${NC}"
echo -e "${CYAN}==================================================================${NC}"

if [ "$IS_PROD" -eq 1 ] && [ "$EUID" -ne 0 ]; then
    echo -e "${RED}[ОШИБКА] Для обновления служб systemd и ${APP_ROOT} требуются права root (sudo)!${NC}" >&2
    exit 1
fi

if [ -z "$REPO_ROOT" ] || [ ! -d "$REPO_ROOT" ]; then
    echo -e "${RED}[ОШИБКА] Каталог исходников DocumentControlSystem (MASTER_ROOT) не найден.${NC}" >&2
    echo -e "Проверьте /etc/rev-dcs/paths.env или запустите скрипт из репозитория." >&2
    exit 1
fi

echo -e "Исходники : ${REPO_ROOT}"
if [ "$IS_PROD" -eq 1 ]; then
    echo -e "Режим     : Production (${APP_ROOT} + systemd dcs-web/dcs-worker)"
else
    echo -e "Режим     : Локальная сборка репозитория (dev)"
fi

# 1. Безопасное обновление кода из Git (поддержка как отдельного репо, так и монорепозитория rev-dcs)
echo -e "\n${CYAN}[1/5] Проверка Git-репозитория...${NC}"
if [ "$SKIP_PULL" -eq 1 ]; then
    echo -e "${YELLOW}[ПРОПУСК] git pull пропущен по флагу --skip-pull.${NC}"
elif command -v git >/dev/null 2>&1; then
    GIT_TOPLEVEL="$(git -C "${REPO_ROOT}" -c safe.directory='*' rev-parse --show-toplevel 2>/dev/null || true)"
    if [ -n "$GIT_TOPLEVEL" ] && [ -d "${GIT_TOPLEVEL}/.git" ]; then
        GIT_STATUS="$(git -C "${GIT_TOPLEVEL}" -c safe.directory="${GIT_TOPLEVEL}" status --porcelain 2>/dev/null || true)"
        if [ -z "$GIT_STATUS" ]; then
            echo -e "${CYAN}Рабочее дерево чистое (${GIT_TOPLEVEL}) — выполняется git pull --ff-only...${NC}"
            REPO_OWNER="$(stat -c '%U' "${GIT_TOPLEVEL}/.git" 2>/dev/null || true)"
            if [ "$EUID" -eq 0 ] && [ -n "$REPO_OWNER" ] && [ "$REPO_OWNER" != "root" ] && command -v sudo >/dev/null 2>&1; then
                sudo -u "$REPO_OWNER" git -C "${GIT_TOPLEVEL}" pull --ff-only
            else
                git -C "${GIT_TOPLEVEL}" -c safe.directory="${GIT_TOPLEVEL}" pull --ff-only
            fi
            echo -e "${GREEN}[OK] Исходный код обновлён.${NC}"
        else
            echo -e "${YELLOW}[ВНИМАНИЕ] В репозитории есть локальные незакоммиченные изменения — git pull пропущен.${NC}"
            echo -e "${YELLOW}           Будет выполнена сборка текущего дерева (используйте --skip-pull для подавления предупреждения).${NC}"
        fi
    else
        echo -e "${YELLOW}[ИНФО] Каталог не является Git-репозиторием — шаг pull пропущен.${NC}"
    fi
else
    echo -e "${YELLOW}[ИНФО] git не установлен — шаг pull пропущен.${NC}"
fi

export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

# Ветка локальной сборки (dev)
if [ "$IS_PROD" -eq 0 ]; then
    echo -e "\n${CYAN}[2/5] Восстановление зависимостей и сборка решения (Release)...${NC}"
    SLN_FILE="${REPO_ROOT}/DocumentControlSystem.slnx"
    [ ! -f "$SLN_FILE" ] && SLN_FILE="${REPO_ROOT}/DocumentControlSystem.sln"
    dotnet restore "$SLN_FILE" -m:1
    dotnet build "$SLN_FILE" -c Release --no-restore -m:1

    echo -e "\n${CYAN}[3/5] Проверка прав исполнения скриптов и обновление CLI rev-dcs...${NC}"
    chmod +x "${REPO_ROOT}/scripts/linux/update.sh" 2>/dev/null || true
    if [ -f "${REPO_ROOT}/scripts/cli/rev-dcs" ]; then
        chmod +x "${REPO_ROOT}/scripts/cli/rev-dcs" 2>/dev/null || true
        if [ "$EUID" -eq 0 ]; then
            install -m 0755 "${REPO_ROOT}/scripts/cli/rev-dcs" /usr/local/bin/rev-dcs
            merge_paths_env "/etc/rev-dcs/paths.env" "MASTER_ROOT" "${REPO_ROOT}"
        elif [ -n "${HOME:-}" ]; then
            mkdir -p "${HOME}/.local/bin"
            install -m 0755 "${REPO_ROOT}/scripts/cli/rev-dcs" "${HOME}/.local/bin/rev-dcs"
            merge_paths_env "${HOME}/.config/rev-dcs/paths.env" "MASTER_ROOT" "${REPO_ROOT}"
        fi
    fi
    echo -e "\n${GREEN}[УСПЕХ] Локальное обновление DocumentControlSystem завершено!${NC}"
    echo -e "БД (data/*.db), ключи (data/keys/*.key) и конфиги сохранены без изменений."
    exit 0
fi

# Production-обновление (/opt/doccontrol + systemd)
# 2. Остановка служб dcs-worker и dcs-web
echo -e "\n${CYAN}[2/5] Остановка служб dcs-worker.service и dcs-web.service...${NC}"
if command -v systemctl >/dev/null 2>&1; then
    systemctl stop dcs-worker.service dcs-web.service 2>/dev/null || true
fi

# 3. Резервное копирование конфигураций (БД и ключи в /var/lib/doccontrol не затрагиваются)
echo -e "\n${CYAN}[3/5] Резервное копирование конфигурационных файлов...${NC}"
TMP_BACKUP="$(mktemp -d)"
cleanup_backup() {
    rm -rf "${TMP_BACKUP}"
}
trap cleanup_backup EXIT

# Сохраняем как файлы из /etc/doccontrol, так и прямые файлы в /opt/doccontrol (cp -L разыменовывает симлинки)
[ -f "${ETC_DIR}/nodes.json" ]               && cp -L "${ETC_DIR}/nodes.json"               "${TMP_BACKUP}/etc.nodes.json"
[ -f "${ETC_DIR}/web.appsettings.json" ]     && cp -L "${ETC_DIR}/web.appsettings.json"     "${TMP_BACKUP}/etc.web.appsettings.json"
[ -f "${ETC_DIR}/worker.appsettings.json" ]  && cp -L "${ETC_DIR}/worker.appsettings.json"  "${TMP_BACKUP}/etc.worker.appsettings.json"
[ -f "${ETC_DIR}/.env" ]                     && cp -L "${ETC_DIR}/.env"                     "${TMP_BACKUP}/etc.env"

[ -f "${WEB_DIR}/appsettings.json" ]         && cp -L "${WEB_DIR}/appsettings.json"         "${TMP_BACKUP}/web.appsettings.json"
[ -f "${WEB_DIR}/nodes.json" ]               && cp -L "${WEB_DIR}/nodes.json"               "${TMP_BACKUP}/web.nodes.json"
[ -f "${WEB_DIR}/.env" ]                     && cp -L "${WEB_DIR}/.env"                     "${TMP_BACKUP}/web.env"
[ -f "${WORKER_DIR}/appsettings.json" ]      && cp -L "${WORKER_DIR}/appsettings.json"      "${TMP_BACKUP}/worker.appsettings.json"
[ -f "${WORKER_DIR}/nodes.json" ]            && cp -L "${WORKER_DIR}/nodes.json"            "${TMP_BACKUP}/worker.nodes.json"
[ -f "${WORKER_DIR}/.env" ]                  && cp -L "${WORKER_DIR}/.env"                  "${TMP_BACKUP}/worker.env"
[ -f "${APP_ROOT}/.env" ]                    && cp -L "${APP_ROOT}/.env"                    "${TMP_BACKUP}/root.env"

# Удаляем симлинки перед publish, чтобы dotnet publish не перезаписал файлы внутри /etc/doccontrol напрямую
[ -L "${WEB_DIR}/appsettings.json" ]    && rm -f "${WEB_DIR}/appsettings.json"
[ -L "${WEB_DIR}/nodes.json" ]          && rm -f "${WEB_DIR}/nodes.json"
[ -L "${WORKER_DIR}/appsettings.json" ] && rm -f "${WORKER_DIR}/appsettings.json"
[ -L "${WORKER_DIR}/nodes.json" ]       && rm -f "${WORKER_DIR}/nodes.json"

restore_configs() {
    mkdir -p "${ETC_DIR}" "${WEB_DIR}" "${WORKER_DIR}"
    if [ -f "${TMP_BACKUP}/etc.nodes.json" ]; then
        cp "${TMP_BACKUP}/etc.nodes.json" "${ETC_DIR}/nodes.json"
    elif [ -f "${TMP_BACKUP}/web.nodes.json" ]; then
        cp "${TMP_BACKUP}/web.nodes.json" "${ETC_DIR}/nodes.json"
    fi
    if [ -f "${TMP_BACKUP}/etc.web.appsettings.json" ]; then
        cp "${TMP_BACKUP}/etc.web.appsettings.json" "${ETC_DIR}/web.appsettings.json"
    elif [ -f "${TMP_BACKUP}/web.appsettings.json" ]; then
        cp "${TMP_BACKUP}/web.appsettings.json" "${ETC_DIR}/web.appsettings.json"
    fi
    if [ -f "${TMP_BACKUP}/etc.worker.appsettings.json" ]; then
        cp "${TMP_BACKUP}/etc.worker.appsettings.json" "${ETC_DIR}/worker.appsettings.json"
    elif [ -f "${TMP_BACKUP}/worker.appsettings.json" ]; then
        cp "${TMP_BACKUP}/worker.appsettings.json" "${ETC_DIR}/worker.appsettings.json"
    fi
    [ -f "${TMP_BACKUP}/etc.env" ]    && cp "${TMP_BACKUP}/etc.env"    "${ETC_DIR}/.env"
    [ -f "${TMP_BACKUP}/web.env" ]    && cp "${TMP_BACKUP}/web.env"    "${WEB_DIR}/.env"
    [ -f "${TMP_BACKUP}/worker.env" ] && cp "${TMP_BACKUP}/worker.env" "${WORKER_DIR}/.env"
    [ -f "${TMP_BACKUP}/root.env" ]   && cp "${TMP_BACKUP}/root.env"   "${APP_ROOT}/.env"

    if [ -f "${ETC_DIR}/nodes.json" ]; then
        ln -sf "${ETC_DIR}/nodes.json" "${WEB_DIR}/nodes.json"
        ln -sf "${ETC_DIR}/nodes.json" "${WORKER_DIR}/nodes.json"
    fi
    if [ -f "${ETC_DIR}/web.appsettings.json" ]; then
        ln -sf "${ETC_DIR}/web.appsettings.json" "${WEB_DIR}/appsettings.json"
    fi
    if [ -f "${ETC_DIR}/worker.appsettings.json" ]; then
        ln -sf "${ETC_DIR}/worker.appsettings.json" "${WORKER_DIR}/appsettings.json"
    fi
}

# 4. Публикация Web, Worker и Configurator
echo -e "\n${CYAN}[4/5] Публикация Web, Worker и Configurator (${RUNTIME}) в ${APP_ROOT}...${NC}"
mkdir -p "${WEB_DIR}" "${WORKER_DIR}" "${CONFIGURATOR_DIR}"

PUBLISH_OK=0
if command -v dotnet >/dev/null 2>&1 && [ -f "${REPO_ROOT}/src/DocumentControl.Web/DocumentControl.Web.csproj" ]; then
    if dotnet publish "${REPO_ROOT}/src/DocumentControl.Web/DocumentControl.Web.csproj" \
            -c Release -r "${RUNTIME}" --self-contained false -o "${WEB_DIR}" && \
       dotnet publish "${REPO_ROOT}/src/DocumentControl.Worker/DocumentControl.Worker.csproj" \
            -c Release -r "${RUNTIME}" --self-contained false -o "${WORKER_DIR}" && \
       dotnet publish "${REPO_ROOT}/tools/DocumentControl.Configurator/DocumentControl.Configurator.csproj" \
            -c Release -r "${RUNTIME}" --self-contained false -o "${CONFIGURATOR_DIR}"; then
        PUBLISH_OK=1
    fi
elif [ -d "${REPO_ROOT}/bin/publish/web" ] && [ -d "${REPO_ROOT}/bin/publish/worker" ]; then
    cp -r "${REPO_ROOT}/bin/publish/web/"* "${WEB_DIR}/"
    cp -r "${REPO_ROOT}/bin/publish/worker/"* "${WORKER_DIR}/"
    if [ -d "${REPO_ROOT}/bin/publish/configurator" ]; then
        cp -r "${REPO_ROOT}/bin/publish/configurator/"* "${CONFIGURATOR_DIR}/"
    fi
    PUBLISH_OK=1
fi

restore_configs

if [ "$PUBLISH_OK" -ne 1 ]; then
    echo -e "${RED}[ОШИБКА] Ошибка публикации бинарных файлов. Конфигурации восстановлены.${NC}" >&2
    exit 1
fi

# Обновляем копию update.sh в /opt/doccontrol и CLI /usr/local/bin/rev-dcs
SRC_UPDATE="${REPO_ROOT}/scripts/linux/update.sh"
DST_UPDATE="${APP_ROOT}/update.sh"
if [ -f "$SRC_UPDATE" ] && [ "$(readlink -f "$SRC_UPDATE" 2>/dev/null || echo "$SRC_UPDATE")" != "$(readlink -f "$DST_UPDATE" 2>/dev/null || echo "$DST_UPDATE")" ]; then
    install -m 0755 "$SRC_UPDATE" "$DST_UPDATE"
fi
if [ -f "${REPO_ROOT}/scripts/cli/rev-dcs" ]; then
    install -m 0755 "${REPO_ROOT}/scripts/cli/rev-dcs" /usr/local/bin/rev-dcs
fi
merge_paths_env "/etc/rev-dcs/paths.env" "MASTER_ROOT" "${REPO_ROOT}"
merge_paths_env "/etc/rev-dcs/paths.env" "MASTER_DEPLOY_DIR" "${APP_ROOT}"

# Права доступа
if id -u doccontrol >/dev/null 2>&1; then
    chown -R doccontrol:doccontrol "${APP_ROOT}" "${ETC_DIR}"
fi
chmod 0640 "${ETC_DIR}/"*.json 2>/dev/null || true
[ -f "${WEB_DIR}/DocumentControl.Web" ] && chmod +x "${WEB_DIR}/DocumentControl.Web"
[ -f "${WORKER_DIR}/DocumentControl.Worker" ] && chmod +x "${WORKER_DIR}/DocumentControl.Worker"
[ -f "${CONFIGURATOR_DIR}/DocumentControl.Configurator" ] && chmod +x "${CONFIGURATOR_DIR}/DocumentControl.Configurator"

# 5. Обновление systemd unit-файлов, перезапуск служб и проверка статуса
echo -e "\n${CYAN}[5/5] Обновление unit-файлов и запуск служб dcs-web.service и dcs-worker.service...${NC}"
if command -v systemctl >/dev/null 2>&1; then
    if [ -f "${REPO_ROOT}/scripts/linux/dcs-web.service" ]; then
        install -m 0644 "${REPO_ROOT}/scripts/linux/dcs-web.service" /etc/systemd/system/dcs-web.service
    fi
    if [ -f "${REPO_ROOT}/scripts/linux/dcs-worker.service" ]; then
        install -m 0644 "${REPO_ROOT}/scripts/linux/dcs-worker.service" /etc/systemd/system/dcs-worker.service
    fi
    systemctl daemon-reload
    systemctl restart dcs-web.service
    systemctl restart dcs-worker.service
    sleep 2

    FAILED=0
    for svc in dcs-web.service dcs-worker.service; do
        if systemctl is-active --quiet "$svc"; then
            echo -e "${GREEN}[OK] Служба ${svc} активна.${NC}"
        else
            echo -e "${RED}[ОШИБКА] Служба ${svc} не запустилась! Проверьте: journalctl -u ${svc} -n 50${NC}" >&2
            FAILED=1
        fi
    done
    [ "$FAILED" -ne 0 ] && exit 1
fi

echo -e "\n${GREEN}==================================================================${NC}"
echo -e "${GREEN}   Обновление DCS Master успешно завершено!                       ${NC}"
echo -e "${GREEN}==================================================================${NC}"
echo -e "БД (/var/lib/doccontrol/data), ключи (/var/lib/doccontrol/keys) и конфиги (${ETC_DIR}) сохранены."
