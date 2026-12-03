#!/usr/bin/env bash
set -euo pipefail

# ==========================================================
#   DOCUMENT CONTROL SYSTEM — СКРИПТ УСТАНОВКИ (LINUX)
# ==========================================================

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
cd "$REPO_ROOT"

echo "=========================================================="
echo "  DOCUMENT CONTROL SYSTEM — СКРИПТ УСТАНОВКИ (LINUX)      "
echo "=========================================================="
echo ""

# 1. Проверка .NET SDK
echo "[1/5] Проверка .NET SDK..."
if ! command -v dotnet >/dev/null 2>&1; then
    echo "Ошибка: .NET SDK не найден в PATH! Установите .NET 8 SDK или выше."
    exit 1
fi
DOTNET_VER=$(dotnet --version)
echo "  -> Обнаружен .NET SDK: $DOTNET_VER"

# 2. Проверка шрифтов для генерации плашек QR-штампов PDF (PdfQrStampService)
echo "[2/5] Проверка системных шрифтов TrueType (DejaVuSans-Bold / LiberationSans-Bold)..."
FONT_FOUND=0
for font_path in \
    "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf" \
    "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf" \
    "/usr/share/fonts/TTF/DejaVuSans-Bold.ttf" \
    "/usr/share/fonts/dejavu/DejaVuSans-Bold.ttf" \
    "/usr/share/fonts/dejavu-sans-fonts/DejaVuSans-Bold.ttf"; do
    if [ -f "$font_path" ]; then
        echo "  -> Обнаружен шрифт: $font_path"
        FONT_FOUND=1
        break
    fi
done

if [ "$FONT_FOUND" -eq 0 ]; then
    echo "  [ВНИМАНИЕ] Шрифты DejaVuSans-Bold.ttf / LiberationSans-Bold.ttf не найдены!"
    echo "             Для корректной отрисовки текста на QR-штампах PDF установите пакет шрифтов:"
    echo "             Debian/Ubuntu : sudo apt-get update && sudo apt-get install -y fonts-dejavu-core"
    echo "             RHEL/Rocky/Alma: sudo dnf install -y dejavu-sans-fonts"
fi

# 3. Создание единых корневых каталогов данных, ключей и логов + права на скрипты
echo "[3/5] Подготовка каталогов данных, ключей и логов..."
mkdir -p "$REPO_ROOT/data"
mkdir -p "$REPO_ROOT/data/keys"
mkdir -p "$REPO_ROOT/logs"
chmod 700 "$REPO_ROOT/data/keys"

chmod +x "$REPO_ROOT/run-configurator.sh" \
         "$REPO_ROOT/start-web.sh" \
         "$REPO_ROOT/start-worker.sh"
if [ -f "$REPO_ROOT/scripts/linux/install-systemd.sh" ]; then
    chmod +x "$REPO_ROOT/scripts/linux/install-systemd.sh"
fi
if [ -f "$REPO_ROOT/scripts/linux/update.sh" ]; then
    chmod +x "$REPO_ROOT/scripts/linux/update.sh"
fi
if [ -f "$REPO_ROOT/scripts/cli/rev-dcs" ]; then
    chmod +x "$REPO_ROOT/scripts/cli/rev-dcs"
fi
echo "  -> Каталоги готовы: data/, data/keys/ (700), logs/"
echo "  -> Выставлен флаг +x для скриптов запуска и обновления"

# 4. Восстановление зависимостей и сборка
echo "[4/5] Восстановление зависимостей и компиляция..."
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
SLN_FILE="DocumentControlSystem.slnx"
[ ! -f "$SLN_FILE" ] && SLN_FILE="DocumentControlSystem.sln"
dotnet restore "$SLN_FILE" -m:1
dotnet build "$SLN_FILE" -c Release --no-restore -m:1

# 5. Регистрация глобального CLI rev-dcs и сохранение MASTER_ROOT (без затирания NODE_*)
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

echo ""
echo "[5/5] Регистрация CLI rev-dcs и завершение установки..."
if [ "$EUID" -eq 0 ]; then
    PATHS_ENV="/etc/rev-dcs/paths.env"
    CLI_TARGET="/usr/local/bin/rev-dcs"
else
    PATHS_ENV="${HOME}/.config/rev-dcs/paths.env"
    mkdir -p "${HOME}/.local/bin"
    CLI_TARGET="${HOME}/.local/bin/rev-dcs"
fi

merge_paths_env "$PATHS_ENV" "MASTER_ROOT" "$REPO_ROOT"
if [ -f "$REPO_ROOT/scripts/cli/rev-dcs" ]; then
    install -m 0755 "$REPO_ROOT/scripts/cli/rev-dcs" "$CLI_TARGET"
    echo "  -> Установлена CLI-команда : $CLI_TARGET"
    echo "  -> Зарегистрирован путь    : $PATHS_ENV (MASTER_ROOT)"
    if [ "$EUID" -ne 0 ] && [[ ":${PATH}:" != *":${HOME}/.local/bin:"* ]]; then
        echo "  [ИНФО] Добавьте ~/.local/bin в PATH: export PATH=\"\$HOME/.local/bin:\$PATH\""
    fi
fi

echo ""
echo "Установка успешно завершена!"
echo "=========================================================="
echo "ИНСТРУКЦИЯ ПО ЗАПУСКУ НА LINUX:"
echo " 1. Конфигуратор мастера : rev-dcs master conf  (или ./run-configurator.sh)"
echo " 2. Безопасное обновление: rev-dcs master update"
echo " 3. Статус экосистемы    : rev-dcs status"
echo " 4. Веб-панель управления: ./start-web.sh"
echo " 5. Фоновый воркер       : ./start-worker.sh"
echo " 6. Службы systemd (prod): sudo ./scripts/linux/install-systemd.sh"
echo "=========================================================="
