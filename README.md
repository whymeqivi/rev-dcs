<div align="center">

<img src="DocumentControlSystem/src/DocumentControl.Web/wwwroot/favicon.svg" width="80" height="80" alt="rev-dcs logo" />

# rev-dcs

**Система контроля версий проектной и рабочей документации, автоматической QR-маркировки PDF-чертежей и автономной проверки их актуальности**

![Status: Beta](https://img.shields.io/badge/статус-Beta-f59e0b?style=flat-square)
![AI-Assisted](https://img.shields.io/badge/AI--Assisted-Gemini%20%26%20Claude-8b5cf6?style=flat-square)
![.NET 8](https://img.shields.io/badge/.NET-8.0-512bd4?style=flat-square&logo=dotnet&logoColor=white)
![Platform](https://img.shields.io/badge/платформа-Windows%20%7C%20Linux-2563eb?style=flat-square)
![Storage: External FS | SMB](https://img.shields.io/badge/ФС-External%20FS%20%7C%20SMB-0284c7?style=flat-square)
![Database](https://img.shields.io/badge/БД-SQLite%20WAL-0ea5e9?style=flat-square&logo=sqlite&logoColor=white)
![Crypto](https://img.shields.io/badge/подпись-Ed25519-10b981?style=flat-square)

[О проекте](#о-проекте) · [Интерфейс](#интерфейс-системы) · [Внешняя ФС и SMB](#хранение-файлов-и-внешняя-фс) · [Пакеты и SDK для Linux](#установка-пакетов-и-sdk-на-linux) · [Быстрый старт](#быстрый-старт) · [Монтирование SMB на Linux](#монтирование-сетевой-папки-smb-на-linux) · [Связка Master и Node](#связка-master-и-node) · [CLI `rev-dcs`](#единый-cli-rev-dcs) · [Документация](#документация)

</div>

---

> [!WARNING]
> **Проект находится на стадии Beta-тестирования.**
> Основной функционал, автоматические тесты и скрипты развёртывания готовы к пилотной эксплуатации, однако в ходе обкатки отдельные детали конфигурации, интерфейса и API могут дорабатываться. Перед обновлением на рабочих стендах рекомендуется создавать резервную копию базы данных и каталога ключей.

---

## О проекте

**`rev-dcs`** решает классическую проблему проектных, производственных и корпоративных организаций — попадание **устаревших, черновых или отозванных бумажных и PDF-документов** в работу.

Хотя система изначально учитывает требования работы с чертежами (ГОСТ-штамповка, автопоиск поля, альбомы), она универсальна и может использоваться **не только для проектной и конструкторской документации, но и для любых задач контроля версий PDF-документов**: технических регламентов, инструкций, договоров, производственных спецификаций, смет и внутренних стандартов.

Проект **не хранит исходные документы в собственной файловой системе или базе данных** — он работает поверх **существующей внешней файловой системы** (локальные каталоги, Windows UNC-шары `\\SERVER\Share` или примонтированные сетевые диски **SMB/CIFS/NFS** на Linux). Подробнее об этом см. в разделе [Хранение файлов и внешняя ФС](#хранение-файлов-и-внешняя-фс).

Система разделена на два независимых контура в одном репозитории:

| Контур | Каталог | Назначение |
| :--- | :--- | :--- |
| **`rev-dcs` Master** (Центр Управления) | [`DocumentControlSystem/`](DocumentControlSystem/) | Внутренний контур компании: веб-панель реестра комплектов и версий, пакетная регистрация, мониторинг внешней ФС, фоновая QR-штамповка PDF, контроль доступа (RBAC), журнал аудита и криптографическая синхронизация с узлами. |
| **`rev-dcs` Node** (Узел верификации) | [`DocumentControlVerifier/`](DocumentControlVerifier/) | Периметровый/внешний контур (Zero-Trust): лёгкий автономный веб-сервис проверки актуальности документа по QR-коду или номеру версии. Не хранит PDF-файлы, внутренние пути и закрытые ключи. |

Такая структура позволяет развивать экосистему целиком в одном репозитории, но **развёртывать и обновлять Центр Управления и Узлы верификации независимо** на разных серверах.

> [!WARNING]
> **Ограничения сетевого периметра (обязательно к прочтению):**
> * **Веб-панель Центра Управления (`rev-dcs` Master)** **не предназначена для публичного доступа из интернета** — она должна работать исключительно во внутренней корпоративной сети (LAN / VPN).
> * **Узел верификации (`rev-dcs` Node)** **не рекомендуется запускать в продакшне напрямую без обратного прокси `Nginx`** — Nginx обеспечивает HTTPS/TLS, защиту от L7 DoS (`limit_req`), IP-фильтрацию `/api/v1/` и `Stealth 404` на периметре. Прямой запуск Kestrel допустим только для локальной отладки.

---

## Архитектура

```mermaid
flowchart LR
    subgraph ExternalFS["Сторонняя ФС компании (SMB / CIFS / UNC / Локальный диск)"]
        SrcFS["Папка Источник<br/>WatchPath / SourceRoot<br/>(достаточно Read-Only)"]
        OutFS["Папка Выход<br/>OutputDir / OutputRoot<br/>(проштампованные PDF)"]
    end

    subgraph Internal["Внутренний контур (rev-dcs Master)"]
        PTO["Специалисты / Администраторы"] --> Web["DocumentControl.Web<br/>Веб-панель + SignalR"]
        SrcFS --> Worker["DocumentControl.Worker<br/>QR-штамповка + Outbox"]
        Worker --> OutFS
        Web <--> MasterDB[("SQLite WAL<br/>Только метаданные, 2M+")]
        Worker <--> MasterDB
    end

    Worker -- "HTTPS + Ed25519<br/>/api/v1/sync-{token}" --> Nginx

    subgraph Edge["Внешний / DMZ контур (rev-dcs Node)"]
        Nginx["Nginx Reverse Proxy<br/>Rate Limit + Stealth 404"] --> Verifier["DocumentControl.Verifier<br/>Zero-JS + CSP"]
        Verifier <--> NodeDB[("SQLite WAL<br/>Только публичные метаданные")]
    end

    Site["Мобильное устройство / браузер<br/>(сканирование QR)"] --> Nginx
```

---

## Интерфейс системы

### Master — Центр управления (`DocumentControl.Web`)

**Панель управления:** статус подсистем (`Мониторинг`, `Выход`, `Воркер`, `Нода`), сводные счётчики комплектов и версий, быстрая регистрация комплектов, публикация версий и пакетная обработка файлов из отслеживаемой папки.

![Панель управления rev-dcs Master](docs/images/master-dashboard.png)

**Реестр комплектов и версий:** сквозной поиск по комплектам и 6-значным ID (`#000142`), фильтры статусов (`Активные`, `Новые`, `В очереди`, `Отозванные`, `Ошибок`), история редакций и мгновенный отзыв устаревших выпусков.

![Реестр комплектов и версий rev-dcs Master](docs/images/master-packages.png)

### Node — Публичный верификатор QR-штампов (`DocumentControl.Verifier`)

Zero-JS мобильная карточка проверки статуса документа по QR-коду с криптографической верификацией целостности (`SHA-256`), настраиваемым часовым поясом и автоматическим переходом на актуальную заменяющую редакцию.

<table>
  <tr>
    <th align="center">Актуальная версия (<code>/v/000142</code>)</th>
    <th align="center">Устаревшая версия (<code>/v/000138</code>)</th>
  </tr>
  <tr>
    <td align="center">
      <img src="docs/images/verifier-actual.png" alt="Верификатор rev-dcs: актуальная версия" width="340" />
    </td>
    <td align="center">
      <img src="docs/images/verifier-obsolete.png" alt="Верификатор rev-dcs: устаревшая версия со ссылкой на замену" width="340" />
    </td>
  </tr>
</table>

---

## Хранение файлов и внешняя ФС

Одна из ключевых особенностей **`rev-dcs`** — отсутствие собственного закрытого блоб-хранилища документов:

1. **Файлы остаются на стороне компании.** Система не копирует исходные чертежи к себе во внутренние каталоги (`/opt/doccontrol`, `/var/lib/doccontrol`) и не помещает PDF-файлы в базу данных.
2. **БД хранит только метаданные.** В SQLite (`WAL`) записываются реестр комплектов и версий, пути к файлам, контрольные суммы `SHA-256`, статусы актуальности, примечания, учётные записи и очередь доставки `Outbox`.
3. **Разделение прав между Источником и Выходом:**
   * **Источник (`WatchPath` / `SourceRoot`)** — каталог или сетевая шара, куда сотрудники или смежные системы складывают оригиналы PDF. Мастеру достаточно прав **только на чтение (`Read-Only`)** — исходные файлы никогда не изменяются на месте.
   * **Выход (`OutputDir` / `Storage:OutputRoot`)** — целевой каталог или отдельная шара, куда `DocumentControl.Worker` записывает копии PDF с векторным QR-штампом, автоматически воспроизводя дерево подпапок из Источника. На этот каталог службе требуются **права на запись**. Если `OutputRoot` не задан, используется локальная папка `_output` рядом с комплектом.
4. **Нулевое присутствие файлов на Node.** Узел верификации работает по модели *Zero-Trust*: он вообще не подключается к хранилищу файлов и получает от Мастера только подписанные Ed25519 метаданные ревизий.

👉 Для Linux смотрите пошаговую инструкцию: **[Монтирование сетевой папки SMB на Linux](#монтирование-сетевой-папки-smb-на-linux)**.

---

## Ключевые возможности

### Штамповка PDF и QR-маркировка
* **Умный поиск места (`SmartDetect`):** автоматический подбор свободной зоны над основной надписью чертежа по ГОСТ, автонормализация повёрнутых листов и адаптивный размер QR-кода.
* **Максимальная отказоустойчивость (`ECC Level H`):** до 30% площади QR-кода может быть повреждено или загрязнено на стройке без потери читаемости.
* **Векторная плашка с номером версии:** чёткая отрисовка идентификатора (`DCS 000045` и масштабирование до `2 000 000+`) без потери резкости при печати на плоттере.

### Безопасность и Zero-Trust
* **Нулевое хранение чертежей снаружи:** на `rev-dcs` Node попадают только публичные метаданные (статус, номер ревизии, дата, SHA-256, примечание) — сами PDF остаются внутри контура компании. Удаление версии на Мастере переводит карточку на Узле в необратимый статус **«Аннулирован» (`Canceled`)** (сброс возможен только через принудительный `Full Resync` администратором).
* **Подпись `Ed25519 Sync v2` (RFC 8032) + Anti-Replay (`UsedNonces`):** каждый пакет синхронизации подписывается закрытым ключом Мастера (`chmod 600` / строгий NTFS ACL) с заголовком `X-DCS-Sig-Version: 2` и канонической привязкой к HTTP-методу, пути и `Host` целевого узла. На узле действует двухуровневая защита от повторов (`Timestamp` + L1 `IMemoryCache` + персистентная таблица `UsedNonces` в SQLite WAL), а клиент синхронизации защищён от SSRF (`AllowAutoRedirect = false`, блокировка `0.0.0.0/8`, `169.254.0.0/16` и loopback в Production без `VerifierNodes:AllowLoopbackNodes: true`).
* **Stealth 404, строгий CSP и периметр Nginx:** эндпоинты синхронизации и мониторинга вынесены на секретные маршруты (`/api/v1/sync-{token}`, `/api/v1/health-{token}`) в блоке `location ~* ^/api/v1/` с сохранением порта в `proxy_set_header Host $http_host;` и независимой проверкой `Sync:AllowedSubnets` / `Sync:ApiAllowedHosts` (включая работу за UNIX-сокетом). Публичная карточка проверки работает вообще без JavaScript (`script-src 'none'`), а веб-панель Master — под строгим CSP `script-src 'self'`.
* **Учётные записи, транспорт TLS и переносимые бэкапы:** при первом запуске генерируется случайный первичный пароль `admin` с обязательной сменой при первом входе (`MustChangePassword`) и возможностью просмотра до смены через `DocumentControl.Configurator`; реализованы отзыв сессий (`SecurityStamp`), защита от перебора по паре `(username + IP)` и журнал аудита (включён по умолчанию, события администраторов скрыты от `Editor`). В Production действует режим `Fail-Fast` TLS (`CookieSecurePolicy.Always`, `Security:TrustedProxies` через `UseForwardedHeaders`, флаг `Security:AllowInsecureHttp` только для закрытых тестовых стендов), а полные бэкапы (БД + ключи + конфиги) переносимы между серверами без Windows DPAPI за счёт файловых прав `0600`/`0700` или ACL сервисной УЗ.

### Масштабируемость и эксплуатация
* **Готовность к 2 000 000+ версий:** SQLite в режиме WAL, покрывающие индексы, курсорная пагинация без деградации `OFFSET`, фоновая полная ресинхронизация узлов с живым прогресс-баром через SignalR.
* **Гибкий мониторинг SMB на Linux:** автоматический фоновый поллинг каталогов на Linux в дополнение к `inotify` (так как ядро Linux не получает удалённые события изменения файлов по CIFS/NFS), с сохранением буфера событий на диск и защитой от кратковременных обрывов сети.
* **Настройка часовых поясов и защита БД:** единая конфигурация `Time:Mode` / `TimeZone` (для Master и Node), ранняя проверка схемы SQLite (`DatabaseFormatException`) и готовые инсталляторы для **Windows Services** и **Linux `systemd` + `Nginx`**.

---

## Установка пакетов и SDK на Linux

> [!IMPORTANT]
> **Установите системный `.NET 8 SDK` ДО запуска установочных скриптов** (`install-systemd.sh` для Master или `deploy/linux/install.sh` для Node).
> **Не ставьте .NET через Snap (`sudo snap install dotnet-sdk-80`)**: Snap не прописывает `/usr/bin/dotnet` для `sudo` и не виден `systemd`-службам (`doccontrol` / `dcs-verifier`), работающим в песочнице `ProtectSystem=strict` (приложения публикуются как `--self-contained false` и требуют системный рантайм в `/usr/share/dotnet`).

### 1. Установка .NET 8 SDK

Выберите вариант под ваш дистрибутив:

<details open>
<summary><b>Ubuntu 22.04 / 24.04 LTS (из официальных репозиториев)</b></summary>

```bash
sudo apt-get update
sudo apt-get install -y dotnet-sdk-8.0
```

</details>

<details>
<summary><b>Ubuntu 26.04 LTS и новее / любой Linux, где <code>dotnet-sdk-8.0</code> отсутствует в <code>apt</code></b></summary>

В новых релизах Ubuntu пакета `dotnet-sdk-8.0` нет в базовых источниках — используйте официальный скрипт Microsoft, который ставит `.NET 8.0` напрямую в системный `/usr/share/dotnet`:

```bash
sudo apt-get update && sudo apt-get install -y curl ca-certificates libicu-dev
curl -sSL https://dot.net/v1/dotnet-install.sh -o dotnet-install.sh
chmod +x dotnet-install.sh
sudo ./dotnet-install.sh --channel 8.0 --install-dir /usr/share/dotnet
sudo chmod -R a+rX /usr/share/dotnet
sudo ln -sf /usr/share/dotnet/dotnet /usr/bin/dotnet
rm -f dotnet-install.sh
```

</details>

<details>
<summary><b>Debian 12 (через репозиторий пакетов Microsoft)</b></summary>

```bash
sudo apt-get update && sudo apt-get install -y wget ca-certificates
wget https://packages.microsoft.com/config/debian/12/packages-microsoft-prod.deb -O packages-microsoft-prod.deb
sudo dpkg -i packages-microsoft-prod.deb
rm -f packages-microsoft-prod.deb
sudo apt-get update
sudo apt-get install -y dotnet-sdk-8.0
```

</details>

<details>
<summary><b>RHEL / Rocky / AlmaLinux 8–9</b></summary>

```bash
sudo dnf install -y dotnet-sdk-8.0
```

</details>

**Проверка после установки:**
```bash
which dotnet
dotnet --list-sdks
dotnet --list-runtimes
```
Команда `which dotnet` должна вернуть `/usr/bin/dotnet`, а в списках должны присутствовать `8.0.xxx` и `Microsoft.AspNetCore.App 8.0.x`.

### 2. Системные шрифты TrueType (обязательно для Мастера)

Используются модулем `PdfQrStampService` для векторной отрисовки текста на QR-плашках PDF (`DejaVuSans-Bold` / `LiberationSans-Bold`):

* **Debian / Ubuntu:**
  ```bash
  sudo apt-get update && sudo apt-get install -y fonts-dejavu-core
  ```
* **RHEL / Rocky / AlmaLinux:**
  ```bash
  sudo dnf install -y dejavu-sans-fonts
  ```

### 3. Пакет `cifs-utils` для сетевых папок SMB (для Мастера)

Мастер настройки SMB в конфигураторе умеет устанавливать `cifs-utils` сам, но при желании можно поставить пакет заранее:

* **Debian / Ubuntu:** `sudo apt-get update && sudo apt-get install -y cifs-utils`
* **RHEL / Rocky / AlmaLinux:** `sudo dnf install -y cifs-utils`

---

## Быстрый старт

Перед началом на Linux выполните шаги из раздела **[Установка пакетов и SDK на Linux](#установка-пакетов-и-sdk-на-linux)**. На Windows требуется установленный **.NET 8 SDK**.

### 1. Клонирование репозитория

```bash
git clone https://github.com/whymeqivi/rev-dcs.git
cd rev-dcs
```

> **Совет для Linux-серверов:** размещайте репозиторий в системном каталоге исходников (например, `sudo mkdir -p /opt/src && cd /opt/src && sudo git clone https://github.com/whymeqivi/rev-dcs.git`), а не в `/home`. Флаг исполнения (`+x`) для всех `.sh`-скриптов и CLI `rev-dcs` уже сохранён в Git. Если после ручного `chmod` команда `git pull` будет жаловаться на изменение прав файлов, выполните один раз: `git config core.fileMode false`.

### 2. Развёртывание нужного контура

<details open>
<summary><b>Центр Управления (rev-dcs Master)</b></summary>

> [!WARNING]
> Веб-панель ЦУ (`DocumentControl.Web`) **не предназначена для публикации в открытый интернет** — используйте её только во внутренней сети (LAN / VPN).

**Windows (PowerShell):**
```powershell
cd DocumentControlSystem
.\scripts\install.ps1

# Установка как Windows-служб DocControl.Web и DocControl.Worker (от имени Администратора):
.\scripts\install-service.ps1
```

**Linux (`systemd`):**
```bash
# Предварительно установите .NET 8 SDK и шрифты (см. раздел «Установка пакетов и SDK на Linux»)
cd DocumentControlSystem
sudo ./scripts/linux/install-systemd.sh

# Первичная настройка (сеть/TLS, внешние папки/SMB, время, привязка узлов):
sudo rev-dcs master conf
```

* Службы работают от непривилегированного пользователя `doccontrol` (`/usr/sbin/nologin`); `dcs-web.service` имеет `CAP_NET_BIND_SERVICE` для прослушивания портов `80`/`443` без прав `root`.
* Для подключения сетевых дисков см. **[Монтирование сетевой папки SMB на Linux](#монтирование-сетевой-папки-smb-на-linux)**.
* **Локальный консольный запуск (без служб):** `run-configurator`, `start-web` (по умолчанию `http://localhost:5237`), `start-worker` (`.bat` на Windows / `.sh` на Linux).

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
# Предварительно установите .NET 8 SDK (см. раздел «Установка пакетов и SDK на Linux»)
cd DocumentControlVerifier
sudo ./deploy/linux/install.sh

# Настройка домена, SSL, IP-фильтра Nginx, токенов и публичного ключа Мастера:
sudo rev-dcs node conf
```

* Подробности по связке с Мастером, конфигу Nginx и самоподписанному HTTPS: **[Связка Master и Node](#связка-master-и-node)**.
* **Локальный консольный запуск (без служб):** `run-configurator`, `start-verifier` (по умолчанию `http://127.0.0.1:5100`) (`.bat` на Windows / `.sh` на Linux).

</details>

---

## Монтирование сетевой папки SMB на Linux

> [!CAUTION]
> **Не монтируйте сетевые шары внутрь `/root/...` или `/home/...`!**
> Службы `dcs-web.service` и `dcs-worker.service` работают от системного пользователя `doccontrol` в изолированной песочнице (`ProtectHome=true`, `ProtectSystem=strict`). Каталоги `/root` и `/home` для служб полностью скрыты, а запись разрешена только в `/var/lib/doccontrol`, `/var/log/doccontrol`, `/etc/doccontrol` и **`/srv/doccontrol`**. Используйте точки монтирования внутри `/srv/doccontrol/` (например, `/srv/doccontrol/source` и `/srv/doccontrol/output`).

### Способ 1. Через встроенный мастер конфигуратора (рекомендуется)

1. Откройте конфигуратор Мастера:
   ```bash
   sudo rev-dcs master conf
   ```
2. Перейдите в **Раздел 3 (`Хранилище, папки и безопасность`)**:
   * **`1`** — добавить/настроить **`WatchPath` (Источник)** → выберите **`2. Сетевая SMB/Windows-шара`**;
   * **`2`** — добавить/настроить **`OutputDir` (Выход)** → выберите **`2. Сетевая SMB/Windows-шара`**.
3. Мастер автоматически:
   * проверит и при необходимости установит `cifs-utils`;
   * сохранит логин/пароль SMB в `/etc/doccontrol/smb-source.cred` / `smb-output.cred` с правами `chmod 600`;
   * создаст каталог в `/srv/doccontrol/...`, пропишет монтирование в `/etc/fstab` с `uid`/`gid` пользователя `doccontrol` (`_netdev,nofail,x-systemd.automount`) и сразу примонтирует шару;
   * проверит чтение и запись **именно от имени службы `doccontrol`**, добавит путь в `Security:AllowedRoots` и сохранит в оба конфига (`Web` и `Worker`).
4. Чтобы заменить или полностью удалить примонтированную шару (из ОС, `systemd-automount`, `/etc/fstab`, `.cred` и конфигов ЦУ), используйте **Раздел 3 → `6. Удалить / отмонтировать SMB-шару`**.

### Способ 2. Ручное монтирование через `cifs-utils` и `/etc/fstab`

```bash
# 1. Установка клиента SMB и подготовка точек монтирования
sudo apt-get update && sudo apt-get install -y cifs-utils
sudo mkdir -p /srv/doccontrol/source /srv/doccontrol/output
sudo chown -R doccontrol:doccontrol /srv/doccontrol

# 2. Файл учётных данных SMB (на файловом сервере лучше завести отдельную учётку для DCS)
sudo tee /etc/doccontrol/smb.cred > /dev/null <<'EOF'
username=dcs_service
password=YOUR_PASSWORD
domain=YOUR_DOMAIN_OR_WORKGROUP
EOF
sudo chmod 600 /etc/doccontrol/smb.cred
```

Добавьте строки в `/etc/fstab` (пробелы в пути к шаре обязательно экранируются как `\040`):

```fstab
//192.168.1.10/share/Источник  /srv/doccontrol/source  cifs  ro,credentials=/etc/doccontrol/smb.cred,uid=doccontrol,gid=doccontrol,forceuid,forcegid,dir_mode=0750,file_mode=0640,iocharset=utf8,_netdev,nofail,x-systemd.automount  0  0
//192.168.1.10/share/Выход     /srv/doccontrol/output  cifs  credentials=/etc/doccontrol/smb.cred,uid=doccontrol,gid=doccontrol,forceuid,forcegid,dir_mode=0770,file_mode=0660,iocharset=utf8,_netdev,nofail,x-systemd.automount  0  0
```

Примените монтирование и проверьте реальные права **от имени пользователя `doccontrol`**:

```bash
sudo systemctl daemon-reload
sudo mount -a

sudo -u doccontrol ls -la /srv/doccontrol/source
sudo -u doccontrol touch /srv/doccontrol/output/.write_test && sudo -u doccontrol rm /srv/doccontrol/output/.write_test
```

> [!TIP]
> Если от `root` и `doccontrol` при проверке записи возвращается `Permission denied` — проверьте на стороне **Windows Server** оба уровня прав на шаре: вкладку **Доступ → Расширенная настройка → Разрешения** (там часто стоит только *Чтение* по умолчанию!) и вкладку **Безопасность (NTFS)**. Для `Источник` достаточно `Read-Only`, для `Выход` нужна запись на обоих уровнях.

---

## Связка Master и Node

> [!IMPORTANT]
> **Обязательное обновление всех нод при переходе на `Ed25519 Sync v2`:**
> Начиная с версии с протоколом **`Sync v2`** (`X-DCS-Sig-Version: 2`), старые запросы `v1` отклоняются узлами со `Stealth 404`. При обновлении Мастера **обязательно обновите все подключённые узлы `DocumentControlVerifier`** (`rev-dcs node update`). При первом входе после обновления администратор видит в веб-панели одноразовый баннер **«Что изменилось после обновления»** (его содержимое считывается из верхнего блока [`CHANGES_notification.md`](CHANGES_notification.md)), а при недоступности необновлённой ноды — диагностическую подсказку (tooltip) у индикатора узла.

Чтобы Центр Управления и Узел верификации на Linux гарантированно связались после установки:

1. **На сервере Node (`sudo rev-dcs node conf`):**
   * В разделе **3 (Nginx)** укажите путь экспорта `/etc/nginx/sites-available/dcs-verifier.conf` (на Debian/Ubuntu) или `/etc/nginx/conf.d/dcs-verifier.conf` (на RHEL/Rocky/AlmaLinux) — на Debian/Ubuntu `deploy/linux/install.sh` автоматически подключает его в `sites-enabled`. Убедитесь, что используется актуальный шаблон с `location ~* ^/api/v1/` и `proxy_set_header Host $http_host;` (проверяется и обновляется через `rev-dcs node conf` → диагностика).
   * В разделе **3 → 4** добавьте IP-адрес сервера Master в белый список `location ~* ^/api/v1/` (для подсети обязательно указывайте маску CIDR, например `192.0.2.0/24`, а не просто `192.0.2.0`). Примените конфиг и перезапустите Nginx: `sudo nginx -t && sudo systemctl restart nginx` *(именно `restart`, чтобы процесс `www-data` подхватил группу `dcs-verifier` для доступа к UNIX-сокету)*.
   * В разделе **4** сгенерируйте/скопируйте `RouteToken` и `HealthRouteToken` и впишите **публичный ключ Ed25519 Мастера** (`DcsPublicKey` — его можно взять на Мастере в `rev-dcs master conf` → раздел 7 или в веб-панели `/settings`).
   * В разделе **5** настройте независимый IP-периметр `Sync:AllowedSubnets` (CIDR/IP Мастера) и список хостов `Sync:ApiAllowedHosts` (например: `127.0.0.1;localhost;dcs-node-1.company.local;192.0.2.39`), которые применяются в том числе при работе Kestrel за UNIX-сокетом.
2. **На сервере Master (`sudo rev-dcs master conf`):**
   * В разделе **7** добавьте узел (`https://dcs-node-1.company.local`, `RouteToken`, `HealthRouteToken`). Там же отображается **публичный ключ Ed25519** Мастера для переноса на Ноду. В Production адреса loopback (`127.0.0.1` / `localhost`) для новых нод заблокированы SSRF-фильтром, если явно не включён флаг `VerifierNodes:AllowLoopbackNodes = true` (для закрытых тестовых конфигураций).
   * **Если на Node используется самоподписанный SSL-сертификат**, добавьте его в доверенные корневые ЦС на сервере **Master** (иначе `.NET HttpClient` отклонит HTTPS-соединение):
     ```bash
     # Выполняется на сервере Master (Debian / Ubuntu):
     openssl s_client -showcerts -connect dcs-node-1.company.local:443 -servername dcs-node-1.company.local </dev/null 2>/dev/null \
       | openssl x509 -outform PEM \
       | sudo tee /usr/local/share/ca-certificates/dcs-node-1.crt > /dev/null
     sudo update-ca-certificates
     sudo systemctl restart dcs-web dcs-worker
     ```
     *(На RHEL / Rocky / AlmaLinux сохраните `.crt` в `/etc/pki/ca-trust/source/anchors/dcs-node-1.crt` и выполните `sudo update-ca-trust`.)*
3. **Время и NTP:** включите `systemd-timesyncd` или `chrony` на обоих серверах (`timedatectl status` → `System clock synchronized: yes`, допустимый дрейф для Anti-Replay — `300` сек). Для отображения локального времени в панелях и логах выберите часовой пояс в конфигураторах (**6 → 4** в Master, **9** в Node).
4. **Быстрая проверка связи с сервера Master:**
   ```bash
   curl -v https://dcs-node-1.company.local/api/v1/health-<HealthRouteToken>
   ```
   Ожидаемый ответ — `200 OK` с JSON-статусом.

---

## Единый CLI `rev-dcs`

После установки в системный `PATH` регистрируется единая команда **`rev-dcs`** (работает одинаково на Windows и Linux):

| Команда | Описание |
| :--- | :--- |
| `rev-dcs master conf` | Запуск интерактивного конфигуратора Центра Управления |
| `rev-dcs master update` | Безопасное обновление ЦУ из GitHub с сохранением конфигов, ключей и БД |
| `rev-dcs node conf` | Запуск интерактивного конфигуратора Узла верификации |
| `rev-dcs node update` | Безопасное обновление Узла и Nginx с сохранением конфигов и БД |
| `rev-dcs status` | Проверка зарегистрированных путей и состояния служб экосистемы |

---

## Проверка и тесты

В репозитории содержатся автоматические тесты для обоих контуров (модульные, граничные, криптография Ed25519, QR ECC `H`, интеграционные и E2E):

```bash
# Автоматические тесты Центра Управления
dotnet test DocumentControlSystem/DocumentControlSystem.slnx -c Release

# Автоматические тесты Узла верификации
dotnet test DocumentControlVerifier/DocumentControlVerifier.slnx -c Release
```

---

## Документация

* **[Центр Управления (`DocumentControlSystem/README.md`)](DocumentControlSystem/README.md)** — подробное описание архитектуры, ролей, настройки, служб и обновлений Мастера.
* **[Узел верификации (`DocumentControlVerifier/README.md`)](DocumentControlVerifier/README.md)** — установка, настройка Nginx/systemd/Windows Service, привязка к Мастеру.
* **[Спецификация безопасности (`DocumentControlVerifier/VERIFIER_SPEC.md`)](DocumentControlVerifier/VERIFIER_SPEC.md)** — криптографический протокол синхронизации, защита от атак и модель угроз.

---

## Обратная связь

Если в ходе Beta-тестирования вы нашли ошибку, неточность в скриптах установки или предложение по улучшению — создайте **Issue** в репозитории с описанием ОС, шагов воспроизведения и фрагмента лога.

---

## О разработке

Проект разрабатывался с использованием ИИ-моделей **Gemini 4 Carbon** и **Claude Sonnet 5.5**.
