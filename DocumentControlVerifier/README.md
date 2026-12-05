# `rev-dcs` Node (`DocumentControlVerifier`)

Автономный публичный сервис мгновенной проверки подлинности и актуальности PDF-документов (чертежей, регламентов, спецификаций, договоров и других контролируемых документов) по QR-коду со штампа или по номеру версии.

Входит в состав экосистемы **`rev-dcs`** в роли внешнего или периметрового узла верификации (**`rev-dcs` Node / Verifier**), принимающего криптографически подписанные метаданные от Центра Управления (**`rev-dcs` Master / `DocumentControlSystem`**).

👉 Полная архитектурная спецификация и модель безопасности: **[VERIFIER_SPEC.md](VERIFIER_SPEC.md)**

> [!WARNING]
> **Не рекомендуется запускать верификатор в промышленной эксплуатации без `Nginx`.**
> Обратный прокси `Nginx` обеспечивает терминацию HTTPS/TLS, защиту от L7 DoS и брутфорса (`limit_req`), IP-фильтрацию `/api/v1/` и периметровый `Stealth 404`. Прямой запуск Kestrel без Nginx допустим только для локальной разработки и тестирования.

---

## Ключевые возможности

* **Изоляция Zero-Trust:** На узле верификации **нет PDF-файлов чертежей**, внутренних сетевых путей компании и закрытых ключей. Хранятся только публичные метаданные ревизий и контрольные суммы SHA-256 в автономной БД SQLite (`WAL`).
* **Асимметричная подпись Ed25519 (RFC 8032):** Пакеты синхронизации проверяются по 32-байтному открытому ключу Мастера (`X-DCS-Signature`, `X-DCS-Timestamp`, `X-DCS-Nonce`, каноническая строка `{timestamp}:{nonce}:{rawJsonBody}`) с отбраковкой нулевых ключей и **двухфазной защитой от Replay-атак** (`CheckTimestampAndNonce` → проверка Ed25519 → `CommitNonce`).
* **Динамические секретные маршруты и Stealth 404:** Эндпоинты синхронизации и мониторинга разнесены по независимым секретным путям `/api/v1/sync-{routeToken}` и `/api/v1/health-{healthToken}`. Любое нарушение подписи, токена, сетевого периметра или HTTP-метода (`401/403/405`) маскируется под **`404 Not Found`** в Kestrel и Nginx с журналированием IP клиента.
* **Масштабируемая нумерация (`1 .. 2 147 483 647`):** Поддержка полного диапазона `int.MaxValue` с каноническим форматированием `D6` (`000045` для 6 знаков и бесшовное расширение до 7–10 знаков `1000000+` без потери совместимости).
* **Zero-JS интерфейс со строгой CSP (`script-src 'none'`):** Мгновенная загрузка на мобильных устройствах в условиях стройплощадки, нативный раскрывающийся блок `<details>` («Дополнительная информация»), выделенный баннер примечания (`.note-banner`), настраиваемая подпись в подвале (`Branding:FooterText`, до 100 символов) и гибкие режимы часового пояса (`Time:Mode`).
* **Защита БД при старте и репликации:** Ранняя проверка структуры SQLite (`DatabaseFormatException`) предотвращает повреждение чужой или битой БД, а режим `ForeignKeys=false` гарантирует безошибочную пакетную ресинхронизацию миллионов записей.

---

## Быстрый старт (Разработка и проверка)

> [!WARNING]
> Консольный запуск ниже (`start-verifier.bat` / `start-verifier.sh`) поднимает Kestrel напрямую и предназначен **только для локальной проверки и отладки**. В продакшне **не рекомендуется запускать верификатор без `Nginx`** — используйте установщик `deploy/linux/install.sh` (настраивает Nginx автоматически) или разворачивайте сервис за обратным прокси.

Требуется установленный **.NET 8 SDK** (или Runtime для собранных пакетов).

### Windows
```bat
:: 1. Интерактивная настройка портов, открытого ключа Ed25519 и токенов маршрутов
.\run-configurator.bat

:: 2. Запуск узла верификации (по умолчанию http://127.0.0.1:5100)
.\start-verifier.bat
```

### Linux
```bash
# Скрипты уже имеют флаг исполнения (+x) в Git
# 1. Запуск интерактивного конфигуратора узла
./run-configurator.sh

# 2. Запуск узла верификации (по умолчанию http://127.0.0.1:5100)
./start-verifier.sh
```

В **Visual Studio 2022+** откройте решение `DocumentControlVerifier.slnx`.

---

## Глобальный CLI `rev-dcs`

При установке через штатные скрипты в `PATH` регистрируется единая кросс-платформенная команда **`rev-dcs`** (корректно работает как при установке только `Node`, так и на сервере, где одновременно развёрнуты `Master` и `Node`):

```bash
rev-dcs node conf      # Запуск интерактивного конфигуратора узла верификации
rev-dcs node update    # Безопасное обновление бинарных файлов узла с сохранением конфигов и БД
rev-dcs status         # Сводка зарегистрированных путей и статуса служб rev-dcs
rev-dcs help           # Справка по командам CLI
```

> На Windows при ручном клонировании репозитория зарегистрировать CLI можно скриптом `.\deploy\windows\register-cli.ps1`.

---

## Промышленное развёртывание

### Linux (`systemd` + `nginx`, песочница CIS)

Поддерживаются Debian 11/12, Ubuntu 22.04/24.04/26.04+, RHEL / Rocky / AlmaLinux 8/9.

> [!IMPORTANT]
> **Перед запуском установите системный `.NET 8 SDK`** в `/usr/bin/dotnet` (`apt-get install -y dotnet-sdk-8.0` или официальный `dotnet-install.sh --channel 8.0 --install-dir /usr/share/dotnet` на Ubuntu 26.04+ — **не используйте `snap`**). См. подробные команды в [корневом README](../README.md#установка-пакетов-и-sdk-на-linux).

```bash
sudo ./deploy/linux/install.sh
```

Скрипт автоматически:
1. Устанавливает `nginx` и настраивает обратный прокси (`deploy/nginx/dcs-verifier.conf` с `limit_req 30r/s`, защитными заголовками и `Stealth 404` для `/api/v1/`).
2. Создаёт системного пользователя `dcs-verifier` (`/usr/sbin/nologin`), добавляет пользователя Nginx (`www-data` / `nginx`) в группу `dcs-verifier` для доступа к UNIX-сокету (`0660`) и защищает каталоги `/opt/dcs-verifier`, `/etc/dcs-verifier`, `/var/lib/dcs-verifier`, `/var/log/dcs-verifier`.
3. Публикует `DocumentControl.Verifier` и конфигуратор, активирует `dcs-verifier.service` (`ProtectSystem=strict`, `NoNewPrivileges=true`, `PrivateTmp=true`, `UMask=0007`) и устанавливает `/usr/local/bin/rev-dcs`.
4. Для привязки к Мастеру запустите `sudo rev-dcs node conf`: пропишите `DcsPublicKey`, разрешите IP Мастера (для подсети с маской CIDR, например `192.168.20.0/24`) в Nginx (`3 → 4`) и в `Sync:ApiAllowedHosts` (`5`), затем проверьте `nginx -t` и сделайте `sudo systemctl restart nginx`. На Linux конфигуратор по умолчанию экспортирует конфиг сразу в системный путь Nginx (`/etc/nginx/sites-available/dcs-verifier.conf` или `/etc/nginx/conf.d/dcs-verifier.conf`).

### Windows Service

Запустите PowerShell **от имени Администратора**:

```powershell
.\deploy\windows\install-service.ps1 -Publish
```

* Публикует Release-сборку в `C:\DocControl\Verifier` (настраивается параметром `-InstallDir`), создаёт каталоги `data/` и `logs/`, регистрирует службу **`DCSVerifier`** с автоперезапуском при сбоях и добавляет `rev-dcs` в системный `PATH`.
* Удаление службы: `.\deploy\windows\uninstall-service.ps1`.

---

## Безопасное обновление с GitHub (Zero-Downtime / Zero-Config-Loss)

Обновление кода с сервера репозитория не затирает базу данных `public_registry.db`, файлы `.env` и рабочие `appsettings.json`:

### Linux
```bash
cd /path/to/DocumentControlVerifier
git pull --ff-only

# Обновление Nginx (zero-downtime reload после проверки nginx -t) + бинарников узла:
sudo ./deploy/linux/update.sh --all
# Либо через глобальный CLI (только приложение и конфигуратор):
sudo rev-dcs node update
```
Доступные режимы `deploy/linux/update.sh`: `--all` (по умолчанию), `--app` (только бинарники `dcs-verifier`), `--nginx` (только патчи безопасности `nginx`/`openssl` с `reload`).

### Windows
```powershell
cd C:\path\to\DocumentControlVerifier
git pull --ff-only

# В PowerShell от имени Администратора:
rev-dcs node update
# Или напрямую:
.\deploy\windows\install-service.ps1 -Publish
```

---

## Основные параметры конфигурации (`appsettings.json` / `.env`)

Переменные окружения из `.env` (или `/etc/dcs-verifier/dcs-verifier.env`) имеют приоритет и автоматически маппятся в секцию `Sync`:

| Параметр `appsettings.json` | Переменная `.env` | Назначение |
| :--- | :--- | :--- |
| `Sync:DcsPublicKey` | `DCS_PUBLIC_KEY` | Открытый ключ Ed25519 Мастера (32 байта: 64 hex или 44 Base64, ненулевой) |
| `Sync:RouteToken` | `DCS_SYNC_ROUTE_TOKEN` | Секретный токен маршрута `POST /api/v1/sync-{token}` |
| `Sync:HealthRouteToken` | `DCS_HEALTH_ROUTE_TOKEN` | Независимый токен маршрута `GET /api/v1/health-{token}` |
| `Sync:ApiAllowedHosts` | `Sync__ApiAllowedHosts` | Разрешённые `Host` для `/api/v1/*` (напр. `127.0.0.1;localhost`) |
| `Sync:AllowedSubnets` | `Sync__AllowedSubnets` | Разрешённые IP и CIDR-подсети Мастера для `/api/v1/*` |
| `Branding:FooterText` | `Branding__FooterText` | Подпись в подвале страниц (до 100 символов) |
| `Time:Mode` | `Time__Mode` | Формат времени в UI: `Utc` \| `System` \| `TimeZone` \| `ManualOffset` |
| `Time:TimeZoneId` | `Time__TimeZoneId` | Идентификатор часового пояса при `Time:Mode = "TimeZone"` |
| `Time:ManualOffsetMinutes` | `Time__ManualOffsetMinutes` | Ручное смещение в минутах (`-840..+840`) при `Time:Mode = "ManualOffset"` |

---

## Тестирование

```bash
dotnet test DocumentControlVerifier.slnx -c Release
```
