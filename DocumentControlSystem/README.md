# `rev-dcs` Master — Центр Управления (`DocumentControlSystem`)

Промышленная система контроля версий проектной и рабочей документации, автоматической QR-маркировки PDF-чертежей и криптографически защищённой синхронизации с внешними узлами верификации.

Является ядром экосистемы **`rev-dcs`** (**`rev-dcs` Master / Центр Управления**) и работает в связке с автономными публичными узлами проверки актуальности чертежей **`rev-dcs` Node (`DocumentControlVerifier`)**.

---

## 1. Архитектура системы

Решение построено на базе **.NET 8** и принципов Чистой Архитектуры (`Domain` → `Application` → `Infrastructure`) и включает три исполняемых контура:

* **`DocumentControl.Web` — Веб-панель Центра Управления:**
  * Интерфейс на ASP.NET Core Razor Pages + **SignalR** (`NotificationHub`) для мгновенного обновления статусов обработки, индикаторов здоровья хранилища/воркера/узлов и живого прогресса ресинхронизации без перезагрузки страниц.
  * Управление комплектами и версиями (ручная, пакетная иерархическая регистрация, отзыв и замена ревизий), ролевое управление доступом (RBAC), журнал действий пользователей и защищённое резервное копирование.
* **`DocumentControl.Worker` — Фоновый конвейер обработки и синхронизации:**
  * **Штамповка PDF (`PdfQrStampService`):** автоматическое нанесение векторной плашки с QR-кодом и идентификатором версии (напр. `DCS #000045`), интеллектуальный поиск свободной зоны над основной надписью чертежа по ГОСТ (**`SmartDetect`**), автонормализация повёрнутых листов, адаптивный подбор размера QR и максимальный уровень коррекции ошибок **ECC Level `H` (до 30% повреждения штампа на стройплощадке)**.
  * **Файловый монитор (`FileSystemMonitorService`):** отслеживание входного каталога `Storage:SourceRoot` с контролем готовности файлов (`FileReadinessHelper`) и защитой от обхода разрешённых корней (`IPathValidator`).
  * **Гарантированная доставка на узлы (`SyncOutboxWorker`):** паттерн *Transactional Outbox* — метаданные выпущенных и отозванных версий записываются в очередь в одной транзакции с реестром и асинхронно доставляются на все активные узлы `rev-dcs` Node с подписью **Ed25519**.
* **`DocumentControl.Configurator` — Консольный конфигуратор Мастера:**
  * Интерактивная настройка сетевых адресов, путей хранения и базы данных, генерация ключевой пары Ed25519, привязка узлов верификации (`nodes.json`), управление учётными записями и диагностика окружения.

```text
DocumentControlSystem/
├── src/
│   ├── DocumentControl.Domain/          # Сущности комплектов, версий и доменные статусы
│   ├── DocumentControl.Application/     # Бизнес-сервисы, контракты синхронизации, валидация путей
│   ├── DocumentControl.Infrastructure/  # SQLite WAL, PDF/QR (iText + QRCoder), Ed25519, RBAC, Outbox
│   ├── DocumentControl.Web/             # Веб-панель Центра Управления + SignalR
│   └── DocumentControl.Worker/          # Фоновая служба обработки PDF и доставки синхронизации
├── tools/
│   └── DocumentControl.Configurator/    # Интерактивный CLI-конфигуратор Центра Управления
├── tests/
│   └── DocumentControl.Tests/           # Модульные, граничные, попарные и E2E-тесты (Master + Verifier)
└── scripts/                             # Скрипты установки, служб Windows/systemd, обновлений и CLI
```

---

## 2. Масштабируемость и безопасность

* **Готовность к 2 000 000+ версий:**
  * Единая встроенная БД SQLite в режиме **WAL (`journal_mode = WAL`, `synchronous = NORMAL`)** с покрывающими составными индексами (*covering indexes*) и курсорной пагинацией (*keyset pagination* без деградации `OFFSET`), обеспечивающая стабильное время отклика и низкое потребление памяти на многомиллионных реестрах.
* **Криптостойкая аутентификация и RBAC:**
  * Пароли хэшируются алгоритмом **PBKDF2-HMAC-SHA256** (`100 000` итераций, 16 байт криптостойкой соли, сравнение за константное время через `CryptographicOperations.FixedTimeEquals`).
  * Встроенная защита от перебора паролей (**Brute-Force Lockout**): автоматическая блокировка учётной записи на 5 минут после 5 неудачных попыток входа.
  * Ролевая модель: **`Администратор`**, **`Редактор`**, **`Гость`**. При первом запуске автоматически создаётся только первичный аккаунт администратора (`admin` — рекомендуется сменить пароль сразу после установки через конфигуратор или панель).
* **Защита Владельца (`Primary Admin`) и резервных копий:**
  * Первичный администратор системы имеет статус **Владельца (`Владелец`)**: вторичные администраторы не могут удалить, заблокировать, понизить в правах или сбросить пароль Владельца.
  * Критические операции с резервными копиями (создание, скачивание архива, восстановление настроек/БД и удаление бэкапов) защищены обязательным подтверждением **текущим паролем Владельца**.
* **Асимметричная подпись Ed25519 и контроль прав на ключи (`ACL` / `chmod 600`):**
  * Все пакеты синхронизации подписываются закрытым ключом Мастера (`data/keys/dcs_master.key`, RFC 8032), тогда как внешние узлы хранят только открытый ключ и работают по секретным маршрутам `/api/v1/sync-{token}` со `Stealth 404`.
  * Сервис `KeyPermissionValidator` проверяет права файла закрытого ключа на уровне ОС: на **Linux** требуется строгий режим **`chmod 600`** (запрет любых прав группы и остальных пользователей), на **Windows** — отключённое наследование NTFS ACL с доступом исключительно для `SYSTEM` и учётной записи службы/владельца.
* **Фоновая полная ресинхронизация (`Background Full Resync`):**
  * Позволяет наполнить новый или восстановленный узел верификации миллионами записей в фоновом потоке (пачками по 500 записей через `AsNoTracking` + курсорную выборку) с трансляцией живого прогресса в веб-интерфейс через SignalR.
* **Защита целостности БД при старте (`DatabaseFormatException`):**
  * При запуске система проверяет сигнатуру и структуру таблиц SQLite до выполнения миграций и запросов: при случайном указании чужой (например, от `Verifier`) или повреждённой БД служба выводит понятную диагностику и штатно останавливается без повреждения файла и без аварийного `Fatal`-сбоя.

---

## 3. Быстрый старт (Разработка и локальный запуск)

### Предварительные требования
* **.NET 8 SDK** или новее.
* **Для Linux:** системные шрифты TrueType (`DejaVuSans-Bold` или `LiberationSans-Bold`) для векторной отрисовки текста на PDF-штампах:
  * Debian / Ubuntu: `sudo apt-get update && sudo apt-get install -y fonts-dejavu-core`
  * RHEL / Rocky / AlmaLinux: `sudo dnf install -y dejavu-sans-fonts`

### Windows (Plug & Play)
```powershell
# Первичная сборка, создание каталогов data/, data/keys/, logs/ и регистрация CLI rev-dcs
.\scripts\install.ps1
```
Консольный запуск из корня репозитория:
```bat
.\run-configurator.bat   :: 1. Настройка путей хранения, ключей Ed25519 и узлов верификации
.\start-web.bat          :: 2. Запуск веб-панели Центра Управления (по умолчанию http://localhost:5000)
.\start-worker.bat       :: 3. Запуск фонового обработчика комплектов и синхронизации
```

### Linux
```bash
chmod +x scripts/install.sh
./scripts/install.sh
```
Консольный запуск из корня репозитория:
```bash
./run-configurator.sh    # 1. Интерактивный конфигуратор Мастера
./start-web.sh           # 2. Веб-панель Центра Управления
./start-worker.sh        # 3. Фоновый воркер обработки PDF и синхронизации
```

### Visual Studio 2022+
Откройте современное решение **`DocumentControlSystem.slnx`**. В репозитории уже настроен файл профилей мультизапуска **`DocumentControlSystem.slnLaunch`** с тремя готовыми сценариями в выпадающем списке запуска IDE:
1. **`Web + Worker (Full System)`** — одновременный старт веб-панели и фонового воркера.
2. **`Web Panel Only`** — запуск только веб-интерфейса.
3. **`Configurator (Console)`** — запуск консольного конфигуратора без отладчика.

---

## 4. Глобальный CLI `rev-dcs`

Скрипты установки автоматически регистрируют в системном (или пользовательском) `PATH` единую кросс-платформенную утилиту **`rev-dcs`**. Она поддерживает как раздельную установку, так и размещение **Master + Node на одной машине** без перезаписи путей друг друга:

```bash
rev-dcs master conf      # Запуск интерактивного конфигуратора Центра Управления (Master)
rev-dcs master update    # Безопасное обновление служб Master с сохранением конфигов, БД и ключей
rev-dcs node conf        # Запуск конфигуратора узла верификации (если установлен Node)
rev-dcs node update      # Безопасное обновление узла верификации (если установлен Node)
rev-dcs status           # Просмотр зарегистрированных путей и состояния служб Master и Node
rev-dcs help             # Справка по доступным командам
```

> При необходимости вручную зарегистрировать `rev-dcs` в `PATH` на Windows выполните `.\scripts\register-cli.ps1`.

---

## 5. Установка в качестве системных служб (Production)

### Windows Service (`DocControl.Web` + `DocControl.Worker`)

Запустите PowerShell **от имени Администратора**:

```powershell
.\scripts\install-service.ps1 -InstallDir "C:\DocControl"
```

* Публикует Release-сборку `Web`, `Worker` и `Configurator`, создаёт общие рабочие каталоги `C:\DocControl\Data`, `C:\DocControl\Data\keys` и `C:\DocControl\Logs`.
* Регистрирует и запускает службы **`DocControl.Web`** и **`DocControl.Worker`** с единым путём к БД SQLite (`Database__Path`), единым закрытым ключом Ed25519 (`Security__Ed25519__PrivateKeyPath`) и политикой автоматического перезапуска при сбоях (`5с / 10с / 60с`).
* Для удаления служб (с сохранением данных в `Data/` и `Logs/`): `.\scripts\uninstall-service.ps1`.

### Linux `systemd` (`dcs-web.service` + `dcs-worker.service`)

```bash
sudo chmod +x scripts/linux/install-systemd.sh
sudo ./scripts/linux/install-systemd.sh
```

* Проверяет (и при необходимости доустанавливает) шрифты `DejaVuSans-Bold` для генерации PDF-штампов.
* Создаёт единого системного пользователя `doccontrol` (`/usr/sbin/nologin`), публикует `Web`, `Worker` и `Configurator` в `/opt/doccontrol/`.
* Размещает общие конфигурационные файлы в `/etc/doccontrol/` (`web.appsettings.json`, `worker.appsettings.json` и единый `nodes.json`, подключённый симлинками к обоим сервисам), базу данных в `/var/lib/doccontrol/data/document_control.db` и закрытый ключ в `/var/lib/doccontrol/keys/dcs_master.key` с правами **`0600`**.
* Активирует и запускает `dcs-web.service` и `dcs-worker.service` (`Type=notify`, песочница `ProtectSystem=strict`, `NoNewPrivileges=true`) и устанавливает глобальную команду `/usr/local/bin/rev-dcs`.

---

## 6. Запуск тестов и требование к расположению репозиториев

Набор автоматических тестов `tests/DocumentControl.Tests` включает сквозные **End-to-End (E2E)** интеграционные сценарии (подписание пакетов Ed25519 в Мастере → HTTP-отправка → верификация и запись в реальный конвейер `DocumentControl.Verifier` через `WebApplicationFactory`).

> [!IMPORTANT]
> Проект `DocumentControl.Tests.csproj` содержит прямую ссылку на проект узла верификации (`..\..\..\DocumentControlVerifier\src\DocumentControl.Verifier\DocumentControl.Verifier.csproj`). Для сборки и прогона тестов **оба репозитория должны располагаться в одной родительской директории бок о бок**:

```text
repos/
├── DocumentControlSystem/      # rev-dcs Master (текущий репозиторий)
└── DocumentControlVerifier/    # rev-dcs Node / Verifier (соседний каталог ../DocumentControlVerifier)
```

Клонирование и запуск полного набора тестов:
```bash
git clone <url>/DocumentControlSystem.git
git clone <url>/DocumentControlVerifier.git

cd DocumentControlSystem
dotnet test DocumentControlSystem.slnx -c Release
```

---

## 7. Пошаговый регламент обновления сервера из GitHub

Штатные скрипты обновления спроектированы по принципу **Zero-Config-Loss**: при выкатке новой версии кода автоматически резервируются и сохраняются рабочие `appsettings.json`, `nodes.json`, `.env`, база данных `*.db` (`WAL`) и ключевая пара `keys/*.key`.

### Сценарий А — Сервер Linux (`systemd`)

1. Перейдите в каталог клонированного репозитория и получите проверенные изменения из ветки релиза:
   ```bash
   cd /path/to/DocumentControlSystem
   git fetch origin
   git pull --ff-only
   ```
2. Запустите безопасное обновление служб через глобальный CLI или скрипт обновления:
   ```bash
   sudo rev-dcs master update
   # эквивалентно прямому вызову:
   # sudo ./scripts/linux/update.sh
   ```
   *Что делает скрипт:* аккуратно останавливает `dcs-worker` и `dcs-web`, создаёт резервную копию текущих конфигураций, публикует свежие Release-бинарники `Web`, `Worker` и `Configurator` в `/opt/doccontrol`, восстанавливает все настройки и симлинки `/etc/doccontrol/*`, проверяет права `0600` на `dcs_master.key` и запускает службы обратно.
3. Убедитесь, что обе службы активны:
   ```bash
   rev-dcs status
   sudo systemctl status dcs-web dcs-worker
   ```

### Сценарий Б — Сервер Windows (`Windows Services`)

1. Откройте PowerShell **от имени Администратора**, перейдите в папку репозитория и подтяните обновления из GitHub:
   ```powershell
   cd C:\path\to\DocumentControlSystem
   git fetch origin
   git pull --ff-only
   ```
2. Выполните обновление опубликованных служб с сохранением всех настроек, ключей и БД:
   ```powershell
   rev-dcs master update
   # эквивалентно прямому вызову:
   # .\scripts\update.ps1   (или .\scripts\install-service.ps1)
   ```
   *Что делает скрипт:* останавливает `DocControl.Worker` и `DocControl.Web`, сохраняет пользовательские `appsettings.json`, `nodes.json` и `.env` во временный бэкап, публикует свежие бинарники, возвращает конфигурации на место (не затрагивая `Data\document_control.db` и `Data\keys\dcs_master.key`) и запускает обе службы.
3. Проверьте состояние служб:
   ```powershell
   rev-dcs status
   Get-Service DocControl.Web, DocControl.Worker
   ```
