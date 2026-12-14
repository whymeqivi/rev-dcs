#!/usr/bin/env bash
# ==============================================================================
# DocumentControlVerifier — Automated Security Patching & Update Script
#
# ПАСПОРТ СКРИПТА:
# Назначение: Быстрое наложение патчей безопасности на Nginx и бесшовное
# обновление бинарников службы Verifier + Configurator по команде администратора.
#
# РЕЖИМЫ РАБОТЫ:
#   ./update.sh --nginx               : Только обновление и патчи безопасности Nginx
#   ./update.sh --app [--skip-pull]   : Только обновление Verifier + Configurator
#   ./update.sh --all [--skip-pull]   : Комплексное обновление Nginx + Verifier (по умолчанию)
#
# БЕЗОПАСНОСТЬ:
# 1. Zero-Downtime Reload для Nginx (сигнал reload не разрывает активные TCP-соединения).
# 2. Обязательная предварительная валидация синтаксиса `nginx -t` перед применением.
# 3. База данных SQLite (/var/lib/dcs-verifier/), конфиги и ключи НЕ затираются.
# ==============================================================================

set -euo pipefail

RED='\033[0;31m'
GREEN='\033[0;32m'
CYAN='\033[0;36m'
YELLOW='\033[1;33m'
NC='\033[0m'

if [ "$EUID" -ne 0 ]; then
    echo -e "${RED}[ОШИБКА] Скрипт обновления должен быть запущен с правами root (sudo)!${NC}"
    exit 1
fi

MODE="--all"
SKIP_PULL=0

while [ $# -gt 0 ]; do
    case "$1" in
        --nginx|--app|--all)
            MODE="$1"
            ;;
        --skip-pull)
            SKIP_PULL=1
            ;;
        -h|--help)
            echo -e "${YELLOW}Использование: $0 [--nginx | --app | --all] [--skip-pull]${NC}"
            exit 0
            ;;
        *)
            echo -e "${YELLOW}Использование: $0 [--nginx | --app | --all] [--skip-pull]${NC}" >&2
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
CANDIDATE_ROOT="$(cd "${SCRIPT_DIR}/../.." 2>/dev/null && pwd || true)"

ROOT_DIR="${DCS_NODE_ROOT:-}"
if [ -z "$ROOT_DIR" ] && [ -n "$CANDIDATE_ROOT" ] && [ -f "${CANDIDATE_ROOT}/DocumentControlVerifier.slnx" ]; then
    ROOT_DIR="$CANDIDATE_ROOT"
fi
if [ -z "$ROOT_DIR" ]; then
    ROOT_DIR="$(read_env_key "/etc/rev-dcs/paths.env" "NODE_ROOT")"
fi
if [ -z "$ROOT_DIR" ] && [ -n "${SUDO_USER:-}" ] && [ "${SUDO_USER}" != "root" ]; then
    SUDO_HOME="$(getent passwd "${SUDO_USER}" 2>/dev/null | cut -d: -f6 || true)"
    [ -n "$SUDO_HOME" ] && ROOT_DIR="$(read_env_key "${SUDO_HOME}/.config/rev-dcs/paths.env" "NODE_ROOT")"
fi
if [ -z "$ROOT_DIR" ] && [ -n "${HOME:-}" ]; then
    ROOT_DIR="$(read_env_key "${HOME}/.config/rev-dcs/paths.env" "NODE_ROOT")"
fi
if [ -z "$ROOT_DIR" ]; then
    ROOT_DIR="$CANDIDATE_ROOT"
fi

APP_DIR="${DCS_NODE_DEPLOY_DIR:-}"
if [ -z "$APP_DIR" ]; then
    APP_DIR="$(read_env_key "/etc/rev-dcs/paths.env" "NODE_DEPLOY_DIR")"
fi
if [ -z "$APP_DIR" ]; then
    APP_DIR="/opt/dcs-verifier"
fi
CONFIGURATOR_DIR="${APP_DIR}/configurator"
RUNTIME="${DCS_RUNTIME:-linux-x64}"

update_nginx() {
    echo -e "\n${CYAN}>>> [Патчинг безопасности Nginx] Загрузка последних обновлений из системных репозиториев...${NC}"

    if command -v apt-get >/dev/null 2>&1; then
        export DEBIAN_FRONTEND=noninteractive
        apt-get update -qq
        apt-get install -y --only-upgrade nginx openssl || apt-get install -y nginx openssl
    elif command -v dnf >/dev/null 2>&1; then
        dnf upgrade -y nginx openssl
    elif command -v yum >/dev/null 2>&1; then
        yum update -y nginx openssl
    fi

    echo -e "${CYAN}Проверка синтаксиса Nginx после обновления (nginx -t)...${NC}"
    if nginx -t; then
        echo -e "${GREEN}[OK] Синтаксис корректен. Применение патча с нулевым временем простоя (zero-downtime reload)...${NC}"
        systemctl reload nginx
        echo -e "${GREEN}[УСПЕХ] Nginx успешно обновлён и пропатчен.${NC}"
        nginx -v
    else
        echo -e "${RED}[КРИТИЧЕСКАЯ ОШИБКА] Синтаксис Nginx нарушен! Перезагрузка отменена во избежание сбоя.${NC}"
        exit 1
    fi
}

update_app() {
    if [ "$SKIP_PULL" -eq 0 ] && [ -n "$ROOT_DIR" ] && command -v git >/dev/null 2>&1; then
        GIT_TOPLEVEL="$(git -C "${ROOT_DIR}" -c safe.directory='*' rev-parse --show-toplevel 2>/dev/null || true)"
        if [ -n "$GIT_TOPLEVEL" ] && [ -d "${GIT_TOPLEVEL}/.git" ]; then
            echo -e "\n${CYAN}>>> [Git] Проверка обновлений исходного кода (${GIT_TOPLEVEL})...${NC}"
            GIT_STATUS="$(git -C "${GIT_TOPLEVEL}" -c safe.directory="${GIT_TOPLEVEL}" status --porcelain 2>/dev/null || true)"
            if [ -z "$GIT_STATUS" ]; then
                REPO_OWNER="$(stat -c '%U' "${GIT_TOPLEVEL}/.git" 2>/dev/null || true)"
                if [ -n "$REPO_OWNER" ] && [ "$REPO_OWNER" != "root" ] && command -v sudo >/dev/null 2>&1; then
                    sudo -u "$REPO_OWNER" git -C "${GIT_TOPLEVEL}" pull --ff-only
                else
                    git -C "${GIT_TOPLEVEL}" -c safe.directory="${GIT_TOPLEVEL}" pull --ff-only
                fi
                echo -e "${GREEN}[OK] Исходный код обновлён.${NC}"
            else
                echo -e "${YELLOW}[ВНИМАНИЕ] В репозитории есть локальные изменения — git pull пропущен.${NC}"
            fi
        fi
    fi

    echo -e "\n${CYAN}>>> [Обновление приложения Verifier] Остановка службы...${NC}"
    systemctl stop dcs-verifier.service || true

    TMP_CFG_BACKUP="$(mktemp -d)"
    [ -f "${APP_DIR}/appsettings.json" ] && cp "${APP_DIR}/appsettings.json" "${TMP_CFG_BACKUP}/appsettings.json"
    [ -f "${APP_DIR}/.env" ] && cp "${APP_DIR}/.env" "${TMP_CFG_BACKUP}/.env"

    mkdir -p "${APP_DIR}" "${CONFIGURATOR_DIR}"

    if [ -n "$ROOT_DIR" ] && [ -d "${ROOT_DIR}/bin/publish/${RUNTIME}" ]; then
        echo -e "${CYAN}Установка новой версии из bin/publish/${RUNTIME}...${NC}"
        cp -r "${ROOT_DIR}/bin/publish/${RUNTIME}/"* "${APP_DIR}/"
        if [ -d "${ROOT_DIR}/bin/publish/configurator" ]; then
            cp -r "${ROOT_DIR}/bin/publish/configurator/"* "${CONFIGURATOR_DIR}/"
        fi
    elif [ -n "$ROOT_DIR" ] && command -v dotnet >/dev/null 2>&1 && [ -f "${ROOT_DIR}/src/DocumentControl.Verifier/DocumentControl.Verifier.csproj" ]; then
        echo -e "${CYAN}Публикация новой версии DocumentControl.Verifier и Configurator (${RUNTIME})...${NC}"
        export DOTNET_CLI_TELEMETRY_OPTOUT=1
        export DOTNET_NOLOGO=1
        dotnet publish "${ROOT_DIR}/src/DocumentControl.Verifier/DocumentControl.Verifier.csproj" \
            -c Release -r "${RUNTIME}" --self-contained false -o "${APP_DIR}"
        if [ -f "${ROOT_DIR}/tools/DocumentControl.Verifier.Configurator/DocumentControl.Verifier.Configurator.csproj" ]; then
            dotnet publish "${ROOT_DIR}/tools/DocumentControl.Verifier.Configurator/DocumentControl.Verifier.Configurator.csproj" \
                -c Release -r "${RUNTIME}" --self-contained false -o "${CONFIGURATOR_DIR}"
        fi
    fi

    [ -f "${TMP_CFG_BACKUP}/appsettings.json" ] && cp "${TMP_CFG_BACKUP}/appsettings.json" "${APP_DIR}/appsettings.json"
    [ -f "${TMP_CFG_BACKUP}/.env" ] && cp "${TMP_CFG_BACKUP}/.env" "${APP_DIR}/.env"
    rm -rf "${TMP_CFG_BACKUP}"

    if [ -n "$ROOT_DIR" ]; then
        [ -f "${ROOT_DIR}/start-verifier.sh" ] && chmod +x "${ROOT_DIR}/start-verifier.sh"
        SRC_UPDATE="${ROOT_DIR}/deploy/linux/update.sh"
        DST_UPDATE="${APP_DIR}/update.sh"
        if [ -f "$SRC_UPDATE" ] && [ "$(readlink -f "$SRC_UPDATE" 2>/dev/null || echo "$SRC_UPDATE")" != "$(readlink -f "$DST_UPDATE" 2>/dev/null || echo "$DST_UPDATE")" ]; then
            install -m 0755 "$SRC_UPDATE" "$DST_UPDATE"
        fi
        if [ -f "${ROOT_DIR}/deploy/cli/rev-dcs" ]; then
            install -m 0755 "${ROOT_DIR}/deploy/cli/rev-dcs" /usr/local/bin/rev-dcs
        fi
        merge_paths_env "/etc/rev-dcs/paths.env" "NODE_ROOT" "${ROOT_DIR}"
    fi
    merge_paths_env "/etc/rev-dcs/paths.env" "NODE_DEPLOY_DIR" "${APP_DIR}"

    if [ -f "${APP_DIR}/DocumentControl.Verifier" ]; then
        chown -R dcs-verifier:dcs-verifier "${APP_DIR}"
        chmod +x "${APP_DIR}/DocumentControl.Verifier"
        [ -f "${CONFIGURATOR_DIR}/DocumentControl.Verifier.Configurator" ] && chmod +x "${CONFIGURATOR_DIR}/DocumentControl.Verifier.Configurator"
        echo -e "${GREEN}[OK] Файлы обновлены с сохранением конфигурации.${NC}"
    fi

    if [ -n "$ROOT_DIR" ] && [ -f "${ROOT_DIR}/deploy/systemd/dcs-verifier.service" ]; then
        install -m 0644 "${ROOT_DIR}/deploy/systemd/dcs-verifier.service" /etc/systemd/system/dcs-verifier.service
        systemctl daemon-reload
    fi

    echo -e "${CYAN}Запуск службы dcs-verifier...${NC}"
    systemctl start dcs-verifier.service

    sleep 2
    if systemctl is-active --quiet dcs-verifier.service; then
        echo -e "${GREEN}[УСПЕХ] Служба dcs-verifier успешно запущена после обновления.${NC}"
    else
        echo -e "${RED}[ОШИБКА] Служба не смогла запуститься! Проверьте логи: journalctl -u dcs-verifier -n 50${NC}"
        exit 1
    fi
}

case "${MODE}" in
    --nginx)
        update_nginx
        ;;
    --app)
        update_app
        ;;
    --all)
        update_nginx
        update_app
        ;;
esac

echo -e "\n${GREEN}Обновление завершено!${NC}"
