<div align="center">

<img src="DocumentControlSystem/src/DocumentControl.Web/wwwroot/favicon.svg" width="80" height="80" alt="rev-dcs logo" />

# rev-dcs

**Система контроля версий проектной и рабочей документации, автоматической QR-маркировки PDF-чертежей и автономной проверки их актуальности**

![Status: Beta](https://img.shields.io/badge/статус-Beta-f59e0b?style=flat-square)
![.NET 8](https://img.shields.io/badge/.NET-8.0-512bd4?style=flat-square&logo=dotnet&logoColor=white)
![Platform](https://img.shields.io/badge/платформа-Windows%20%7C%20Linux-2563eb?style=flat-square)
![Database](https://img.shields.io/badge/БД-SQLite%20WAL-0ea5e9?style=flat-square&logo=sqlite&logoColor=white)
![Crypto](https://img.shields.io/badge/подпись-Ed25519-10b981?style=flat-square)

[О проекте](#о-проекте) · [Архитектура](#архитектура) · [Возможности](#ключевые-возможности) · [Быстрый старт](#быстрый-старт) · [CLI `rev-dcs`](#единый-cli-rev-dcs) · [Документация](#документация)

</div>

---

> [!WARNING]
> **Проект находится на стадии Beta-тестирования.**
> Основной функционал, автоматические тесты и скрипты развёртывания готовы к пилотной эксплуатации, однако в ходе обкатки отдельные детали конфигурации, интерфейса и API могут дорабатываться. Перед обновлением на рабочих стендах рекомендуется создавать резервную копию базы данных и каталога ключей.

---

## О проекте

**`rev-dcs`** решает классическую проблему проектных и строительных организаций — попадание **устаревших или отозванных бумажных чертежей** на стройплощадку и в производство.

Система разделена на два независимых контура в одном репозитории:

| Контур | Каталог | Назначение |
| :--- | :--- | :--- |
| **`rev-dcs` Master** (Центр Управления) | [`DocumentControlSystem/`](DocumentControlSystem/) | Внутренний контур компании: веб-панель реестра комплектов и версий, пакетная регистрация, фоновая QR-штамповка PDF, контроль доступа (RBAC), журнал аудита и криптографическая синхронизация с узлами. |
| **`rev-dcs` Node** (Узел верификации) | [`DocumentControlVerifier/`](DocumentControlVerifier/) | Периметровый/внешний контур (Zero-Trust): лёгкий автономный веб-сервис проверки актуальности чертежа по QR-коду или номеру версии. Не хранит PDF-файлы и закрытые ключи. |

Такая структура позволяет хранить и развивать экосистему целиком в одном репозитории, но **развёртывать и обновлять Центр Управления и Узлы верификации независимо** на разных серверах.

> [!WARNING]
> **Ограничения сетевого периметра (обязательно к прочтению):**
> * **Веб-панель Центра Управления (`rev-dcs` Master)** **не предназначена для публичного доступа из интернета** — она должна работать исключительно во внутренней корпоративной сети (LAN / VPN).
> * **Узел верификации (`rev-dcs` Node)** **не рекомендуется запускать в продакшне напрямую без обратного прокси `Nginx`** — Nginx обеспечивает HTTPS/TLS, защиту от L7 DoS (`limit_req`), IP-фильтрацию `/api/v1/` и `Stealth 404` на периметре. Прямой запуск Kestrel допустим только для локальной отладки.

---

## Архитектура

```mermaid
flowchart LR
    subgraph Internal["Внутренний контур (rev-dcs Master)"]
        PTO["ПТО / Инженеры"] --> Web["DocumentControl.Web<br/>Веб-панель + SignalR"]
        FS["Файловое хранилище PDF"] --> Worker["DocumentControl.Worker<br/>QR-штамповка + Outbox"]
        Web <--> MasterDB[("SQLite WAL<br/>Реестр 2M+ версий")]
        Worker <--> MasterDB
    end

    Worker -- "HTTPS + Ed25519<br/>/api/v1/sync-{token}" --> Nginx

    subgraph Edge["Внешний / DMZ контур (rev-dcs Node)"]
        Nginx["Nginx Reverse Proxy<br/>Rate Limit + Stealth 404"] --> Verifier["DocumentControl.Verifier<br/>Zero-JS + CSP"]
        Verifier <--> NodeDB[("SQLite WAL<br/>Только метаданные")]
    end

    Site["Смартфон на стройплощадке<br/>(сканирование QR)"] --> Nginx
```

---

## Ключевые возможности

### Штамповка PDF и QR-маркировка
* **Умный поиск места (`SmartDetect`):** автоматический подбор свободной зоны над основной надписью чертежа по ГОСТ, автонормализация повёрнутых листов и адаптивный размер QR-кода.
* **Максимальная отказоустойчивость (`ECC Level H`):** до 30% площади QR-кода может быть повреждено или загрязнено на стройке без потери читаемости.
* **Векторная плашка с номером версии:** чёткая отрисовка идентификатора (`DCS 000045` и масштабирование до `2 000 000+`) без потери резкости при печати на плоттере.

### Безопасность и Zero-Trust
* **Нулевое хранение чертежей снаружи:** на `rev-dcs` Node попадают только публичные метаданные (статус, номер ревизии, дата, SHA-256, примечание) — сами PDF остаются внутри контура компании.
* **Подпись Ed25519 (RFC 8032) + Anti-Replay:** каждый пакет синхронизации подписывается закрытым ключом Мастера (`chmod 600` / строгий NTFS ACL) и проверяется на узле с защитой от повторов (`Timestamp` + двухфазный `Nonce`).
* **Stealth 404 и Zero-JS:** эндпоинты синхронизации и мониторинга вынесены на случайные секретные маршруты (`/api/v1/sync-{token}`, `/api/v1/health-{token}`); публичная карточка проверки работает вообще без JavaScript (`Content-Security-Policy: script-src 'none'`).
* **RBAC, Владелец и защита бэкапов:** роли `Администратор`, `Редактор`, `Гость`, защита от перебора паролей (lockout после 5 попыток), журнал аудита действий и подтверждение критических операций с бэкапами паролем Владельца.

### Масштабируемость и эксплуатация
* **Готовность к 2 000 000+ версий:** SQLite в режиме WAL, покрывающие индексы, курсорная пагинация без деградации `OFFSET`, фоновая полная ресинхронизация узлов с живым прогресс-баром через SignalR.
* **Защита от повреждения БД:** проверка сигнатуры и схемы базы при запуске (`DatabaseFormatException`) без аварийного падения и порчи файла.
* **Windows и Linux из коробки:** готовые скрипты установки служб (`Windows Services` и `systemd` + `Nginx`), безопасного обновления без затирания конфигов/БД и интерактивные консольные конфигураторы.

---

## Быстрый старт

### Требования
* **.NET 8 SDK** (для сборки из исходников)
* **Linux (для ЦУ):** системный шрифт TrueType для штамповки PDF (`fonts-dejavu-core` на Debian/Ubuntu или `dejavu-sans-fonts` на RHEL/Rocky/AlmaLinux)

### 1. Клонирование репозитория
```bash
git clone https://github.com/whymeqivi/rev-dcs.git
cd rev-dcs
```

### 2. Развёртывание нужного контура

<details open>
<summary><b>Центр Управления (rev-dcs Master)</b></summary>

> [!WARNING]
> Веб-панель ЦУ (`DocumentControl.Web`) **не предназначена для публикации в открытый интернет** — используйте её только во внутренней сети (LAN / VPN).

**Windows (PowerShell):**
```powershell
cd DocumentControlSystem
.\scripts\install.ps1
# Установка как Windows-службы (от имени Администратора):
.\scripts\install-service.ps1 -Publish
```

**Linux:**
```bash
cd DocumentControlSystem
chmod +x scripts/install.sh scripts/linux/install-systemd.sh
sudo ./scripts/linux/install-systemd.sh
```

**Локальный консольный запуск (без служб):** `run-configurator`, `start-web`, `start-worker` (`.bat` на Windows / `.sh` на Linux).

</details>

<details>
<summary><b>Узел верификации (rev-dcs Node)</b></summary>

> [!WARNING]
> **Не рекомендуется запускать верификатор в продакшне без `Nginx`.** Прямой запуск (`start-verifier` / Kestrel) предназначен только для локального тестирования; в боевой среде публикуйте узел исключительно за обратным прокси `Nginx` (скрипт `deploy/linux/install.sh` настраивает его автоматически).

**Windows (PowerShell от имени Администратора):**
```powershell
cd DocumentControlVerifier
.\deploy\windows\install-service.ps1 -Publish
```

**Linux (`systemd` + `nginx`):**
```bash
cd DocumentControlVerifier
chmod +x deploy/linux/install.sh deploy/linux/update.sh
sudo ./deploy/linux/install.sh
```

**Локальный консольный запуск (без служб):** `run-configurator`, `start-verifier` (`.bat` на Windows / `.sh` на Linux).

</details>

---

## Единый CLI `rev-dcs`

После установки в системный `PATH` регистрируется единая команда **`rev-dcs`** (работает одинаково на Windows и Linux):

| Команда | Описание |
| :--- | :--- |
| `rev-dcs master conf` | Запуск интерактивного конфигуратора Центра Управления |
| `rev-dcs master update` | Безопасное обновление ЦУ с сохранением конфигов, ключей и БД |
| `rev-dcs node conf` | Запуск интерактивного конфигуратора Узла верификации |
| `rev-dcs node update` | Безопасное обновление Узла с сохранением конфигов и БД |
| `rev-dcs status` | Проверка установленных компонентов и состояния служб |

---

## Проверка и тесты

В репозитории содержатся автоматические тесты для обоих контуров (модульные, граничные, криптография Ed25519, QR ECC `H`, интеграционные и E2E):

```bash
# Тесты Центра Управления (190 тестов)
dotnet test DocumentControlSystem/DocumentControlSystem.slnx

# Тесты Узла верификации (220 тестов)
dotnet test DocumentControlVerifier/DocumentControlVerifier.slnx
```

---

## Документация

* **[Центр Управления (`DocumentControlSystem/README.md`)](DocumentControlSystem/README.md)** — подробное описание архитектуры, ролей, настройки, служб и обновлений Мастера.
* **[Узел верификации (`DocumentControlVerifier/README.md`)](DocumentControlVerifier/README.md)** — установка, настройка Nginx/systemd/Windows Service, привязка к Мастеру.
* **[Спецификация безопасности (`DocumentControlVerifier/VERIFIER_SPEC.md`)](DocumentControlVerifier/VERIFIER_SPEC.md)** — криптографический протокол синхронизации, защита от атак и модель угроз.

---

## Обратная связь (Beta)

Если в ходе тестирования вы нашли ошибку, неточность в скриптах установки или предложение по улучшению — создайте **Issue** в репозитории с описанием ОС, шагов воспроизведения и фрагмента лога.

---

## О разработке

Проект разрабатывался с использованием ИИ-моделей **Gemini 4 Carbon** и **Claude Sonnet 5.5**.
