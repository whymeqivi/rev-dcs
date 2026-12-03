using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

try { Console.OutputEncoding = Encoding.UTF8; } catch { }
try { Console.Title = "DocumentControl Verifier — Консольный конфигуратор ноды"; } catch { }

string baseDir = AppDomain.CurrentDomain.BaseDirectory;
var (repoRoot, settingsPath) = ResolveVerifierConfiguratorLayout(baseDir);

LoadDotEnvFiles(repoRoot);

while (true)
{
    try { Console.Clear(); } catch { }
    PrintHeader();
    Console.WriteLine($"[Корень репозитория] : {repoRoot}");
    Console.WriteLine($"[Файл конфигурации]  : {(File.Exists(settingsPath) ? settingsPath : "ОТСУТСТВУЕТ!")}");
    Console.WriteLine($"[ОС]                 : {(OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : "Other")}");
    Console.WriteLine();

    // Security alert banner if Kestrel is listening externally
    CheckAndDisplaySecurityWarning(settingsPath);

    Console.ForegroundColor = ConsoleColor.White;
    Console.WriteLine("  1. 📊 Просмотр текущей конфигурации узла");
    Console.WriteLine("  2. 🌐 Хостинг и изоляция Kestrel (127.0.0.1 Loopback / UNIX Domain Socket)");
    Console.WriteLine("  3. 🛡️ Веб-сервер Nginx (просмотр, изменение, экспорт конфига, SSL)");
    Console.WriteLine("  4. 🔐 Токены доступа и Ed25519 (RouteToken, HealthRouteToken, DcsPublicKey)");
    Console.WriteLine("  5. 🛡️ Белый список хостов и IP (AllowedHosts, ApiAllowedHosts)");
    Console.WriteLine("  6. 🗄️ База данных SQLite (путь к БД, проверка прав)");
    Console.WriteLine("  7. 📝 Логирование Serilog (уровни, ротация)");
    Console.WriteLine("  8. 🧪 Диагностика готовности узла (Self-Check: порты, токены, база)");
    Console.WriteLine("  9. 🕒 Время, часовой пояс и подпись сайта (Branding & Time)");
    Console.WriteLine("  0. 🚪 Выход из конфигуратора");
    Console.ResetColor();
    Console.WriteLine();
    Console.Write("Выберите раздел [0-9]: ");

    var rawKey = Console.ReadLine();
    if (rawKey == null) return;
    var key = rawKey.Trim().Trim('"', '\'');

    switch (key)
    {
        case "1":
            ShowConfig(settingsPath, repoRoot);
            break;
        case "2":
            MenuHosting(settingsPath);
            break;
        case "3":
            MenuNginx(settingsPath, repoRoot);
            break;
        case "4":
            MenuSecurityTokens(settingsPath, repoRoot);
            break;
        case "5":
            MenuAllowedHosts(settingsPath);
            break;
        case "6":
            MenuDatabase(settingsPath, repoRoot);
            break;
        case "7":
            MenuLogging(settingsPath);
            break;
        case "8":
            RunDiagnostics(settingsPath, repoRoot);
            break;
        case "9":
            MenuBrandingAndTime(settingsPath);
            break;
        case "0":
            Console.WriteLine("Выход из конфигуратора.");
            return;
        default:
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("Неизвестный пункт меню.");
            Console.ResetColor();
            Thread.Sleep(800);
            break;
    }
}

static void PrintHeader()
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("===============================================================");
    Console.WriteLine("    DOCUMENT CONTROL VERIFIER — КОНСОЛЬНЫЙ КОНФИГУРАТОР        ");
    Console.WriteLine("          Настройка, изоляция и интеграция с Nginx             ");
    Console.WriteLine("===============================================================");
    Console.ResetColor();
}

static void CheckAndDisplaySecurityWarning(string path)
{
    if (!File.Exists(path)) return;
    try
    {
        var doc = JsonNode.Parse(File.ReadAllText(path));
        string mode = doc?["Hosting"]?["Mode"]?.ToString() ?? "Http";
        string ip = doc?["Hosting"]?["Http"]?["Ip"]?.ToString() ?? "127.0.0.1";

        if (mode.Equals("Http", StringComparison.OrdinalIgnoreCase) || mode.Equals("Dual", StringComparison.OrdinalIgnoreCase))
        {
            if (ip == "0.0.0.0" || ip == "*" || (!ip.StartsWith("127.") && ip != "localhost" && ip != "::1"))
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("  ⚠️  ВНИМАНИЕ: Kestrel привязан к внешнему адресу (" + ip + ")!");
                Console.WriteLine("      Верификатор НИКОГДА не должен общаться со внешним миром напрямую!");
                Console.WriteLine("      Привяжите Kestrel к 127.0.0.1 или UNIX-сокету и используйте Nginx.");
                Console.ResetColor();
                Console.WriteLine();
            }
        }
    }
    catch { }
}

// ══════════════════════════════════════════════════════════════════════
// 1. ПРОСМОТР ТЕКУЩЕЙ КОНФИГУРАЦИИ
// ══════════════════════════════════════════════════════════════════════
static void ShowConfig(string path, string repoRoot)
{
    try { Console.Clear(); } catch { }
    PrintHeader();

    if (!File.Exists(path))
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[ОШИБКА] Файл конфигурации не найден: {path}");
        Console.ResetColor();
        Pause();
        return;
    }

    try
    {
        var doc = JsonNode.Parse(File.ReadAllText(path));
        if (doc == null) return;

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("─── 🌐 Хостинг и сетевая изоляция (Kestrel) ───");
        Console.ResetColor();
        string mode = doc["Hosting"]?["Mode"]?.ToString() ?? "Http";
        string ip = doc["Hosting"]?["Http"]?["Ip"]?.ToString() ?? "127.0.0.1";
        string port = doc["Hosting"]?["Http"]?["Port"]?.ToString() ?? "5100";
        string socketPath = doc["Hosting"]?["UnixSocket"]?["Path"]?.ToString() ?? "/run/dcs-verifier/dcs-verifier.sock";

        Console.WriteLine($"  Режим хостинга (Mode) : {mode}");
        Console.WriteLine($"  TCP Loopback привязка : {ip}:{port}");
        Console.WriteLine($"  UNIX Domain Socket    : {socketPath}");

        bool isSecureBinding = (ip.StartsWith("127.") || ip == "localhost" || ip == "::1") || mode.Equals("UnixSocket", StringComparison.OrdinalIgnoreCase);
        Console.ForegroundColor = isSecureBinding ? ConsoleColor.Green : ConsoleColor.Red;
        Console.WriteLine($"  Статус изоляции       : {(isSecureBinding ? "ИЗОЛИРОВАН (только локальные подключения через Nginx)" : "НЕБЕЗОПАСНО: доступен извне без Nginx!")}");
        Console.ResetColor();

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n─── 🔐 Безопасность и токены синхронизации (Sync) ───");
        Console.ResetColor();
        string? envSyncToken = Environment.GetEnvironmentVariable("DCS_SYNC_ROUTE_TOKEN");
        string? envHealthToken = Environment.GetEnvironmentVariable("DCS_HEALTH_ROUTE_TOKEN");
        string? envDcsKey = Environment.GetEnvironmentVariable("DCS_PUBLIC_KEY");

        string syncToken = !string.IsNullOrWhiteSpace(envSyncToken)
            ? envSyncToken
            : (doc["Sync"]?["RouteToken"]?.ToString() ?? "(не задан)");
        string healthToken = !string.IsNullOrWhiteSpace(envHealthToken)
            ? envHealthToken
            : (doc["Sync"]?["HealthRouteToken"]?.ToString() ?? "(не задан)");
        string skew = doc["Sync"]?["AllowedTimestampSkewSeconds"]?.ToString() ?? "300";
        string apiAllowedHosts = doc["Sync"]?["ApiAllowedHosts"]?.ToString() ?? "127.0.0.1;localhost";

        Console.WriteLine($"  Sync RouteToken   : {syncToken}  -> /api/v1/sync-{syncToken}");
        Console.WriteLine($"  Health RouteToken : {healthToken}  -> /api/v1/health-{healthToken}");
        Console.WriteLine($"  Допустимый дрейф  : {skew} сек.");
        Console.WriteLine($"  Периметр API Hosts: {apiAllowedHosts}");

        string dcsKey = !string.IsNullOrWhiteSpace(envDcsKey)
            ? envDcsKey
            : (doc["Sync"]?["DcsPublicKey"]?.ToString() ?? "");
        if (string.IsNullOrWhiteSpace(dcsKey))
        {
            var keys = doc["Sync"]?["TrustedPublicKeys"]?.AsArray();
            if (keys != null && keys.Count > 0)
                dcsKey = string.Join(", ", keys.Select(k => k?.ToString()));
        }
        Console.WriteLine($"  Ed25519 Public Key: {(string.IsNullOrWhiteSpace(dcsKey) ? "(НЕ ЗАДАН! Синхронизация не будет работать!)" : dcsKey)}");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n─── 🛡️ Веб-сервер Nginx и публичный периметр ───");
        Console.ResetColor();
        var nginxCfg = GetNginxConfigSettings(path, repoRoot);
        Console.WriteLine($"  Домен Nginx       : {nginxCfg.DomainName}");
        Console.WriteLine($"  Порт Nginx        : {nginxCfg.ListenPort} ({(nginxCfg.EnableSsl ? "HTTPS/SSL" : "HTTP")})");
        Console.WriteLine($"  Конфиг Nginx      : {nginxCfg.ExportPath}");
        Console.WriteLine($"  AllowedHosts      : {doc["AllowedHosts"] ?? "*"}");
        Console.WriteLine($"  Кэш верификации   : {doc["Cache"]?["VerificationTtlSeconds"] ?? 60} сек.");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n─── 🗄️ База данных SQLite ───");
        Console.ResetColor();
        string dbPath = ResolveVerifierDbPath(doc["Database"]?["Path"]?.ToString(), repoRoot);
        Console.WriteLine($"  Путь к БД         : {dbPath}");
        Console.WriteLine($"  Существует на диске: {(File.Exists(dbPath) ? "Да" : "Нет (будет создана при запуске)")}");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n─── 📝 Логирование (Serilog) ───");
        Console.ResetColor();
        Console.WriteLine($"  Уровень логирования: {doc["Serilog"]?["MinimumLevel"]?["Default"] ?? "Information"}");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n─── 🕒 Время, часовой пояс и подпись сайта (Branding & Time) ───");
        Console.ResetColor();
        string timeMode = doc["Time"]?["Mode"]?.ToString() ?? "Utc";
        string timeZoneId = doc["Time"]?["TimeZoneId"]?.ToString() ?? "";
        string manualOffsetMin = doc["Time"]?["ManualOffsetMinutes"]?.ToString() ?? "0";
        string footerText = doc["Branding"]?["FooterText"]?.ToString() ?? "Система контроля версий проектной документации";
        Console.WriteLine($"  Режим времени     : {timeMode}{(timeMode == "TimeZone" ? $" ({timeZoneId})" : timeMode == "ManualOffset" ? $" ({manualOffsetMin} мин.)" : "")}");
        Console.WriteLine($"  Подпись сайта     : {footerText}");
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"Ошибка чтения конфига: {ex.Message}");
        Console.ResetColor();
    }

    Pause();
}

// ══════════════════════════════════════════════════════════════════════
// 2. ХОСТИНГ И ИЗОЛЯЦИЯ KESTREL
// ══════════════════════════════════════════════════════════════════════
static void MenuHosting(string path)
{
    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("          ХОСТИНГ И СЕТЕВЫЕ ИНТЕРФЕЙСЫ KESTREL                 ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();
        Console.WriteLine("  РЕКОМЕНДАЦИЯ БЕЗОПАСНОСТИ: При работе за Nginx верификатор должен слушать");
        Console.WriteLine("  локальный интерфейс (127.0.0.1) или UNIX Domain Socket.");
        Console.WriteLine("  При прямом подключении можно выбрать конкретный сетевой адаптер ПК (без localhost).");
        Console.WriteLine();

        string currentMode = "Http";
        string currentIp = "127.0.0.1";
        int currentPort = 5100;
        string currentSocket = "/run/dcs-verifier/dcs-verifier.sock";

        if (File.Exists(path))
        {
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(path));
                currentMode = doc?["Hosting"]?["Mode"]?.ToString() ?? currentMode;
                currentIp = doc?["Hosting"]?["Http"]?["Ip"]?.ToString() ?? currentIp;
                currentPort = int.TryParse(doc?["Hosting"]?["Http"]?["Port"]?.ToString(), out var p) ? p : 5100;
                currentSocket = doc?["Hosting"]?["UnixSocket"]?["Path"]?.ToString() ?? currentSocket;
            }
            catch { }
        }

        var activeIps = GetActiveLocalAdapterIps();

        Console.WriteLine($"  Текущий режим хостинга : {currentMode}");
        Console.WriteLine($"  TCP привязка IP:Порт   : {currentIp}:{currentPort}");
        Console.WriteLine($"  UNIX Domain Socket путь: {currentSocket}");
        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine("  [Активные сетевые интерфейсы этого компьютера]:");
        if (activeIps.Count == 0)
            Console.WriteLine("    (внешние интерфейсы не обнаружены)");
        else
            foreach (var (name, ip) in activeIps)
                Console.WriteLine($"    • {ip,-16} ({name})");
        Console.ResetColor();
        Console.WriteLine();
        Console.WriteLine("  1. Режим TCP Loopback (127.0.0.1) — только локально (за обратным прокси Nginx)");
        Console.WriteLine("  2. Режим UNIX Domain Socket       — максимальная скорость и изоляция на Linux");
        Console.WriteLine("  3. Режим Dual (TCP + UNIX Socket) — комбинированный режим");
        Console.WriteLine("  4. Выбрать конкретный интерфейс   — привязать Kestrel ТОЛЬКО к выбранному IP адаптера (без localhost)");
        Console.WriteLine("  5. Все сетевые интерфейсы (0.0.0.0) — слушать на всех адаптерах");
        Console.WriteLine("  6. Изменить TCP порт прослушивания (по умолчанию: 5100)");
        Console.WriteLine("  7. Изменить путь к UNIX Domain Socket");
        Console.WriteLine("  0. Назад в главное меню");
        Console.WriteLine();
        Console.Write("Выберите действие [0-7]: ");

        var choice = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(choice) || choice == "0") return;

        switch (choice)
        {
            case "1":
                UpdateConfig(path, doc =>
                {
                    EnsureSection(doc, "Hosting")["Mode"] = "Http";
                    EnsureSection(EnsureSection(doc, "Hosting"), "Http")["Ip"] = "127.0.0.1";
                });
                PrintSuccess("Режим переключен на TCP Loopback (127.0.0.1). Внешний доступ изолирован.");
                Pause();
                break;

            case "2":
                UpdateConfig(path, doc =>
                {
                    EnsureSection(doc, "Hosting")["Mode"] = "UnixSocket";
                });
                PrintSuccess("Режим переключен на UNIX Domain Socket. Прямой TCP-порт закрыт.");
                Pause();
                break;

            case "3":
                UpdateConfig(path, doc =>
                {
                    EnsureSection(doc, "Hosting")["Mode"] = "Dual";
                    EnsureSection(EnsureSection(doc, "Hosting"), "Http")["Ip"] = "127.0.0.1";
                });
                PrintSuccess("Режим переключен на Dual (TCP Loopback + UNIX Socket).");
                Pause();
                break;

            case "4":
                if (activeIps.Count == 0)
                {
                    PrintError("Активные внешние сетевые интерфейсы не найдены.");
                    Pause();
                    break;
                }
                Console.WriteLine("\nВыберите сетевой интерфейс для привязки Kestrel (localhost слушать НЕ будет):");
                for (int i = 0; i < activeIps.Count; i++)
                {
                    Console.WriteLine($"  {i + 1}. {activeIps[i].Ip,-16} ({activeIps[i].Name})");
                }
                Console.Write($"Введите номер [1-{activeIps.Count}]: ");
                var idxIn = Console.ReadLine()?.Trim();
                if (int.TryParse(idxIn, out int selIdx) && selIdx >= 1 && selIdx <= activeIps.Count)
                {
                    string selectedIp = activeIps[selIdx - 1].Ip;
                    UpdateConfig(path, doc =>
                    {
                        EnsureSection(doc, "Hosting")["Mode"] = "Http";
                        EnsureSection(EnsureSection(doc, "Hosting"), "Http")["Ip"] = selectedIp;
                    });
                    PrintSuccess($"Kestrel привязан строго к интерфейсу {selectedIp}:{currentPort} (localhost отключен).");
                }
                Pause();
                break;

            case "5":
                UpdateConfig(path, doc =>
                {
                    EnsureSection(doc, "Hosting")["Mode"] = "Http";
                    EnsureSection(EnsureSection(doc, "Hosting"), "Http")["Ip"] = "0.0.0.0";
                });
                PrintSuccess($"Kestrel привязан ко всем сетевым интерфейсам (0.0.0.0:{currentPort}).");
                Pause();
                break;

            case "6":
                Console.Write($"Введите локальный порт [текущий: {currentPort}]: ");
                var portStr = Console.ReadLine()?.Trim();
                if (int.TryParse(portStr, out int newPort) && newPort > 0 && newPort <= 65535)
                {
                    UpdateConfig(path, doc =>
                    {
                        EnsureSection(EnsureSection(doc, "Hosting"), "Http")["Port"] = newPort;
                    });
                    PrintSuccess($"Порт изменен на {newPort}. Не забудьте обновить upstream в nginx.conf!");
                }
                else
                {
                    PrintError("Некорректный номер порта (допустимо: 1-65535).");
                }
                Pause();
                break;

            case "7":
                Console.Write($"Введите путь к UNIX-сокету [текущий: {currentSocket}]: ");
                var newSock = Console.ReadLine()?.Trim();
                if (!string.IsNullOrWhiteSpace(newSock))
                {
                    UpdateConfig(path, doc =>
                    {
                        EnsureSection(EnsureSection(doc, "Hosting"), "UnixSocket")["Path"] = newSock;
                    });
                    PrintSuccess($"Путь к сокету изменен на '{newSock}'.");
                }
                Pause();
                break;

            default:
                break;
        }
    }
}

static List<(string Name, string Ip)> GetActiveLocalAdapterIps()
{
    var list = new List<(string Name, string Ip)>();
    try
    {
        foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (iface.OperationalStatus != OperationalStatus.Up || iface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            foreach (var addr in iface.GetIPProperties().UnicastAddresses)
            {
                if (addr.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(addr.Address))
                {
                    list.Add((iface.Name, addr.Address.ToString()));
                }
            }
        }
    }
    catch { }
    return list;
}

// ══════════════════════════════════════════════════════════════════════
// 3. ВЕБ-СЕРВЕР NGINX (ГЕНЕРАЦИЯ, ЭКСПОРТ И УПРАВЛЕНИЕ)
// ══════════════════════════════════════════════════════════════════════
static void MenuNginx(string path, string repoRoot)
{
    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("       ВЕБ-СЕРВЕР NGINX: ИНТЕГРАЦИЯ, SSL И IP-ПЕРИМЕТР         ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        string? nginxCliPath = FindNginxExecutable();
        bool nginxFound = !string.IsNullOrEmpty(nginxCliPath);
        var (upstream, _) = GetNginxParamsFromConfig(path);
        var cfg = GetNginxConfigSettings(path, repoRoot);

        Console.WriteLine($"  Исполняемый файл Nginx : {(nginxFound ? $"{nginxCliPath} (найден)" : "Не найден в PATH (можно экспортировать конфиг)")}");
        Console.WriteLine($"  Домен узла (server_name): {cfg.DomainName}");
        Console.WriteLine($"  Порт Nginx (listen)    : {cfg.ListenPort} ({(cfg.EnableSsl ? "HTTPS/SSL" : "HTTP")})");
        Console.WriteLine($"  Бэкенд Kestrel upstream: {upstream}");
        Console.WriteLine($"  Файл конфига Nginx     : {cfg.ExportPath}");

        var (portInUse, portListeners, portOwners) = InspectPortUsage(cfg.ListenPort);
        if (portInUse)
        {
            bool onlyNginx = portOwners.Count > 0 && portOwners.All(o => o.Contains("nginx", StringComparison.OrdinalIgnoreCase));
            Console.ForegroundColor = onlyNginx ? ConsoleColor.Green : ConsoleColor.Yellow;
            string ownersText = portOwners.Count > 0 ? $" [Процессы: {string.Join(", ", portOwners)}]" : "";
            Console.WriteLine($"  Статус порта {cfg.ListenPort,-5}     : ЗАНЯТ ({string.Join(", ", portListeners)}){ownersText}");
            if (!onlyNginx)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"  ⚠️  ПРЕДУПРЕЖДЕНИЕ: На порту {cfg.ListenPort} уже слушает другой сервис!");
                Console.WriteLine($"      В Windows сокет на конкретном IP (127.0.0.1:{cfg.ListenPort}) перехватывает трафик раньше Nginx (0.0.0.0:{cfg.ListenPort}).");
                Console.WriteLine($"      Рекомендуется сменить порт прослушивания Nginx (напр. 8080).");
            }
            Console.ResetColor();
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"  Статус порта {cfg.ListenPort,-5}     : СВОБОДЕН (готов к запуску Nginx)");
            Console.ResetColor();
        }

        Console.WriteLine();
        Console.WriteLine("  1. 📄 Сгенерировать и просмотреть конфигурацию Nginx для этого узла");
        Console.WriteLine("  2. 💾 Экспортировать конфигурацию Nginx в файл (deploy/nginx или /etc/nginx)");
        Console.WriteLine("  3. 🌐 Изменить домен (server_name) и порт прослушивания Nginx (listen)");
        Console.WriteLine("  4. 🛡️ Настроить белый список IP в Nginx для Sync API (location /api/v1/)");
        Console.WriteLine("  5. 🔒 Настроить SSL/TLS терминацию (HTTPS сертификаты)");
        Console.WriteLine("  6. 🧪 Проверить синтаксис Nginx конфигурации (nginx -t)");
        Console.WriteLine("  7. 🔄 Перезагрузить Nginx (nginx -s reload)");
        Console.WriteLine("  8. 🔐 Сгенерировать самоподписанный SSL-сертификат (.crt + .key) для Nginx");
        Console.WriteLine("  0. Назад в главное меню");
        Console.WriteLine();
        Console.Write("Выберите действие [0-8]: ");

        var choice = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(choice) || choice == "0") return;

        switch (choice)
        {
            case "1":
                PreviewNginxConfig(path, repoRoot);
                Pause();
                break;

            case "2":
                ExportNginxConfig(path, repoRoot);
                Pause();
                break;

            case "3":
                ConfigureNginxDomainAndPort(path, repoRoot);
                Pause();
                break;

            case "4":
                ConfigureNginxIpWhitelist(path);
                Pause();
                break;

            case "5":
                ConfigureNginxSsl(path, repoRoot);
                Pause();
                break;

            case "6":
                TestNginxSyntax(nginxCliPath, repoRoot);
                Pause();
                break;

            case "7":
                ReloadNginx(nginxCliPath);
                Pause();
                break;

            case "8":
                GenerateSelfSignedNginxCert(path, repoRoot);
                Pause();
                break;

            default:
                break;
        }
    }
}

static string GenerateNginxConfigText(
    string domainName,
    int listenPort,
    bool enableSsl,
    string? sslCertPath,
    string? sslKeyPath,
    string upstreamTarget,
    List<string> allowedApiIps)
{
    var sb = new StringBuilder();
    sb.AppendLine("# ==============================================================================");
    sb.AppendLine("# DocumentControlVerifier — конфигурация Nginx");
    sb.AppendLine($"# Сгенерировано: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
    sb.AppendLine("# ПАСПОРТ БЕЗОПАСНОСТИ:");
    sb.AppendLine("#  - Kestrel изолирован: внешние клиенты взаимодействуют ТОЛЬКО через Nginx");
    sb.AppendLine("#  - Защита от L7 DoS / Brute-Force: rate limiting 30 r/s с буфером 50");
    sb.AppendLine("#  - Защита заголовков: скрытие версии, запрет iframe, nosniff");
    sb.AppendLine("#  - Изоляция Sync API: доступ к /api/v1/ разрешен только авторизованным IP");
    sb.AppendLine("# ==============================================================================");
    sb.AppendLine();
    sb.AppendLine("limit_req_zone $binary_remote_addr zone=verifier_ip_limit:10m rate=30r/s;");
    sb.AppendLine("limit_req_status 429;");
    sb.AppendLine();
    sb.AppendLine("upstream dcs_verifier_backend {");
    sb.AppendLine($"    server {upstreamTarget} fail_timeout=0;");
    sb.AppendLine("    keepalive 32;");
    sb.AppendLine("}");
    sb.AppendLine();
    if (enableSsl)
    {
        // Редирект с HTTP (порт 80) на HTTPS
        sb.AppendLine("server {");
        sb.AppendLine("    listen 80;");
        sb.AppendLine($"    server_name {domainName};");
        sb.AppendLine("    server_tokens off;");
        sb.AppendLine("    return 301 https://$host$request_uri;");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("server {");
        sb.AppendLine($"    listen {listenPort} ssl;");
        sb.AppendLine($"    server_name {domainName};");
        sb.AppendLine();
        sb.AppendLine($"    ssl_certificate \"{sslCertPath ?? "/etc/ssl/certs/verifier.crt"}\";");
        sb.AppendLine($"    ssl_certificate_key \"{sslKeyPath ?? "/etc/ssl/private/verifier.key"}\";");
        sb.AppendLine("    ssl_protocols TLSv1.2 TLSv1.3;");
        sb.AppendLine("    ssl_ciphers ECDHE-ECDSA-AES256-GCM-SHA384:ECDHE-RSA-AES256-GCM-SHA384:ECDHE-ECDSA-CHACHA20-POLY1305:ECDHE-RSA-CHACHA20-POLY1305:ECDHE-ECDSA-AES128-GCM-SHA256:ECDHE-RSA-AES128-GCM-SHA256;");
        sb.AppendLine("    ssl_prefer_server_ciphers on;");
        sb.AppendLine("    ssl_session_cache shared:SSL:10m;");
        sb.AppendLine("    ssl_session_timeout 1d;");
    }
    else
    {
        sb.AppendLine("server {");
        sb.AppendLine($"    listen {listenPort};");
        sb.AppendLine($"    server_name {domainName};");
    }

    sb.AppendLine();
    sb.AppendLine("    server_tokens off;");
    sb.AppendLine("    client_max_body_size 10M;");
    sb.AppendLine("    client_header_timeout 5s;");
    sb.AppendLine("    client_body_timeout 10s;");
    sb.AppendLine("    send_timeout 10s;");
    sb.AppendLine();
    sb.AppendLine("    # Защитные HTTP-заголовки");
    sb.AppendLine("    add_header X-Frame-Options \"DENY\" always;");
    sb.AppendLine("    add_header X-Content-Type-Options \"nosniff\" always;");
    sb.AppendLine("    add_header Referrer-Policy \"no-referrer\" always;");
    sb.AppendLine("    add_header X-XSS-Protection \"1; mode=block\" always;");
    sb.AppendLine();
    sb.AppendLine("    # ─── Публичный интерфейс (Верификация чертежей по QR) ───");
    sb.AppendLine("    location / {");
    sb.AppendLine("        limit_req zone=verifier_ip_limit burst=50 nodelay;");
    sb.AppendLine();
    sb.AppendLine("        proxy_pass http://dcs_verifier_backend;");
    sb.AppendLine("        proxy_http_version 1.1;");
    sb.AppendLine("        proxy_set_header Host $host;");
    sb.AppendLine("        proxy_set_header X-Real-IP $remote_addr;");
    sb.AppendLine("        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;");
    sb.AppendLine("        proxy_set_header X-Forwarded-Proto $scheme;");
    sb.AppendLine("        proxy_set_header Connection \"\";");
    sb.AppendLine();
    sb.AppendLine("        proxy_connect_timeout 5s;");
    sb.AppendLine("        proxy_send_timeout 10s;");
    sb.AppendLine("        proxy_read_timeout 10s;");
    sb.AppendLine("        proxy_buffering on;");
    sb.AppendLine("        proxy_buffer_size 8k;");
    sb.AppendLine("        proxy_buffers 8 8k;");
    sb.AppendLine("    }");
    sb.AppendLine();
    sb.AppendLine("    # ─── Изолированный периметр Sync & Health API (Мастер -> Верификатор) ───");
    sb.AppendLine("    location /api/v1/ {");
    sb.AppendLine("        # IP-фильтрация на уровне Nginx (Defense-in-Depth)");

    if (allowedApiIps.Count > 0)
    {
        foreach (var ip in allowedApiIps)
        {
            sb.AppendLine($"        allow {ip};");
        }
    }
    else
    {
        sb.AppendLine("        allow 127.0.0.1;");
    }

    sb.AppendLine("        deny all;");
    sb.AppendLine();
    sb.AppendLine("        error_page 403 401 405 =404 /api_stealth_404;");
    sb.AppendLine();
    sb.AppendLine("        proxy_pass http://dcs_verifier_backend;");
    sb.AppendLine("        proxy_http_version 1.1;");
    sb.AppendLine("        proxy_set_header Host $host;");
    sb.AppendLine("        proxy_set_header X-Real-IP $remote_addr;");
    sb.AppendLine("        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;");
    sb.AppendLine("        proxy_set_header X-Forwarded-Proto $scheme;");
    sb.AppendLine("        proxy_set_header Connection \"\";");
    sb.AppendLine("    }");
    sb.AppendLine();
    sb.AppendLine("    location = /api_stealth_404 {");
    sb.AppendLine("        internal;");
    sb.AppendLine("        return 404;");
    sb.AppendLine("    }");
    sb.AppendLine();
    sb.AppendLine("    # ─── Кэширование статических ресурсов ───");
    sb.AppendLine("    location /css/ {");
    sb.AppendLine("        proxy_pass http://dcs_verifier_backend;");
    sb.AppendLine("        proxy_http_version 1.1;");
    sb.AppendLine("        proxy_set_header Host $host;");
    sb.AppendLine("        expires 1d;");
    sb.AppendLine("        add_header Cache-Control \"public, no-transform\";");
    sb.AppendLine("    }");
    sb.AppendLine("}");

    return sb.ToString();
}

static void PreviewNginxConfig(string path, string repoRoot)
{
    var (upstream, ips) = GetNginxParamsFromConfig(path);
    var cfg = GetNginxConfigSettings(path, repoRoot);

    string conf = GenerateNginxConfigText(
        domainName: cfg.DomainName,
        listenPort: cfg.ListenPort,
        enableSsl: cfg.EnableSsl,
        sslCertPath: cfg.SslCertPath,
        sslKeyPath: cfg.SslKeyPath,
        upstreamTarget: upstream,
        allowedApiIps: ips);

    Console.ForegroundColor = ConsoleColor.DarkYellow;
    Console.WriteLine($"\n─── Предварительный просмотр Nginx конфигурации (домен: {cfg.DomainName}, порт: {cfg.ListenPort}) ───");
    Console.ResetColor();
    Console.WriteLine(conf);
}

static void ExportNginxConfig(string path, string repoRoot)
{
    var (upstream, ips) = GetNginxParamsFromConfig(path);
    var cfg = GetNginxConfigSettings(path, repoRoot);

    Console.Write($"\nВведите доменное имя узла [текущее: {cfg.DomainName}]: ");
    var domain = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(domain)) domain = cfg.DomainName;

    string defaultSslPrompt = cfg.EnableSsl ? "y" : "n";
    Console.Write($"Включить SSL/TLS (HTTPS)? (y/n) [{defaultSslPrompt}]: ");
    var sslChoice = Console.ReadLine()?.Trim().ToLowerInvariant();
    bool enableSsl = string.IsNullOrEmpty(sslChoice)
        ? cfg.EnableSsl
        : (sslChoice == "y" || sslChoice == "д" || sslChoice == "yes");

    int defaultPort = enableSsl != cfg.EnableSsl ? (enableSsl ? 443 : 80) : cfg.ListenPort;
    Console.Write($"Введите порт прослушивания Nginx (listen) [текущий: {defaultPort}]: ");
    var portStr = Console.ReadLine()?.Trim();
    int port = int.TryParse(portStr, out int parsedPort) && parsedPort > 0 && parsedPort <= 65535
        ? parsedPort
        : defaultPort;

    CheckAndWarnPortConflict(port);

    string? certPath = cfg.SslCertPath;
    string? keyPath = cfg.SslKeyPath;

    if (enableSsl)
    {
        Console.Write($"Путь к SSL сертификату (.crt) [{certPath}]: ");
        var certIn = Console.ReadLine()?.Trim();
        if (!string.IsNullOrWhiteSpace(certIn)) certPath = certIn;

        Console.Write($"Путь к закрытому ключу SSL (.key) [{keyPath}]: ");
        var keyIn = Console.ReadLine()?.Trim();
        if (!string.IsNullOrWhiteSpace(keyIn)) keyPath = keyIn;
    }

    Console.Write($"\nУкажите путь для сохранения файла [по умолчанию: {cfg.ExportPath}]: ");
    var exportPath = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(exportPath)) exportPath = cfg.ExportPath;

    // Сохраняем выбранные параметры в appsettings.json, чтобы они не сбрасывались на verify.company.local!
    SaveNginxConfigSettings(path, domain, port, enableSsl, certPath, keyPath, exportPath);

    string confText = GenerateNginxConfigText(domain, port, enableSsl, certPath, keyPath, upstream, ips);

    try
    {
        string? dir = Path.GetDirectoryName(exportPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllText(exportPath, confText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        PrintSuccess($"Настройки сохранены в appsettings.json, а конфигурация Nginx записана в: {exportPath}");
        string nginxIncludePath = Path.GetFullPath(exportPath).Replace('\\', '/');
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n  Для подключения в основной nginx.conf (внутри блока http { ... }) добавьте строку");
        Console.WriteLine("  (ВАЖНО: в Nginx на Windows используйте только прямые слэши '/'):");
        Console.ForegroundColor = ConsoleColor.White;
        Console.WriteLine($"  include \"{nginxIncludePath}\";");
        Console.ResetColor();
    }
    catch (Exception ex)
    {
        PrintError($"Ошибка сохранения конфигурации: {ex.Message}");
    }
}

static void ConfigureNginxDomainAndPort(string path, string repoRoot)
{
    var cfg = GetNginxConfigSettings(path, repoRoot);
    var (upstream, ips) = GetNginxParamsFromConfig(path);

    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── Настройка доменного имени (server_name) и порта прослушивания Nginx (listen) ───");
    Console.ResetColor();
    Console.WriteLine($"  Текущий домен (server_name) : {cfg.DomainName}");
    Console.WriteLine($"  Текущий порт Nginx (listen) : {cfg.ListenPort}");
    Console.WriteLine("  Примечание: Для локального тестирования можно задать 'verify.company.local' или 'localhost'.");
    Console.WriteLine("  Если порт 80 на этом ПК уже занят Веб-панелью ЦУ (DocumentControl.Web),");
    Console.WriteLine("  задайте для Nginx свободный порт (например, 8080) или перенесите ЦУ на другой порт.");
    Console.WriteLine();

    Console.Write($"Введите доменное имя узла [текущее: {cfg.DomainName}]: ");
    var domainInput = Console.ReadLine()?.Trim();
    string newDomain = string.IsNullOrWhiteSpace(domainInput) ? cfg.DomainName : domainInput;

    Console.Write($"Введите порт прослушивания Nginx (1-65535) [текущий: {cfg.ListenPort}]: ");
    var portInput = Console.ReadLine()?.Trim();
    int newPort = cfg.ListenPort;
    if (!string.IsNullOrWhiteSpace(portInput))
    {
        if (!int.TryParse(portInput, out newPort) || newPort < 1 || newPort > 65535)
        {
            PrintError("Некорректный номер порта (допустимо: 1-65535).");
            return;
        }
    }

    CheckAndWarnPortConflict(newPort);

    SaveNginxConfigSettings(path, newDomain, newPort, cfg.EnableSsl, cfg.SslCertPath, cfg.SslKeyPath, cfg.ExportPath);
    PrintSuccess($"Настройки Nginx сохранены в appsettings.json: домен='{newDomain}', порт={newPort}.");

    try
    {
        string? dir = Path.GetDirectoryName(cfg.ExportPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        string confText = GenerateNginxConfigText(newDomain, newPort, cfg.EnableSsl, cfg.SslCertPath, cfg.SslKeyPath, upstream, ips);
        File.WriteAllText(cfg.ExportPath, confText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        PrintSuccess($"Файл конфигурации Nginx автоматически обновлен: {cfg.ExportPath}");
        Console.WriteLine("  Используйте пункт 7 ('Перезагрузить Nginx'), чтобы применить изменения на лету.");
    }
    catch (Exception ex)
    {
        PrintError($"Не удалось автоматически обновить файл {cfg.ExportPath}: {ex.Message}");
    }
}

static void ConfigureNginxIpWhitelist(string path)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── Настройка белого списка IP в Nginx для Sync API (/api/v1/) ───");
    Console.ResetColor();
    Console.WriteLine("Разрешает доступ к api-эндпоинтам ТОЛЬКО серверам DCS Master.");
    Console.WriteLine("Все остальные входящие подключения получат скрытый ответ HTTP 404 Not Found (Stealth-режим) от Nginx.");
    Console.WriteLine();

    string current = "127.0.0.1;localhost";
    try
    {
        var doc = JsonNode.Parse(File.ReadAllText(path));
        current = doc?["Sync"]?["ApiAllowedHosts"]?.ToString() ?? current;
    }
    catch { }

    Console.WriteLine($"  Текущие разрешенные IP в appsettings.json: {current}");
    Console.Write("Введите IP-адрес или подсеть для добавления (напр. 10.0.0.5 или 192.168.1.0/24): ");
    var newIp = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(newIp)) return;

    UpdateConfig(path, doc =>
    {
        string existing = doc?["Sync"]?["ApiAllowedHosts"]?.ToString() ?? "127.0.0.1";
        var list = existing.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (!list.Contains(newIp, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(newIp);
            EnsureSection(doc, "Sync")["ApiAllowedHosts"] = string.Join(";", list);
        }
    });

    PrintSuccess($"IP '{newIp}' добавлен в белый список API. Следует перегенерировать конфиг и перезагрузить Nginx.");
}

static void ConfigureNginxSsl(string path, string repoRoot)
{
    var cfg = GetNginxConfigSettings(path, repoRoot);

    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── Настройка SSL/TLS терминации в Nginx ───");
    Console.ResetColor();
    Console.WriteLine("Для развертывания рекомендуется Let's Encrypt / Certbot:");
    Console.WriteLine("  Linux  : certbot --nginx -d verify.company.ru");
    Console.WriteLine("  Windows: win-acme (WACS) или самоподписанный PFX/CRT.");
    Console.WriteLine();
    Console.WriteLine($"  Текущий режим SSL : {(cfg.EnableSsl ? "Включен (HTTPS)" : "Выключен (HTTP)")}");
    Console.WriteLine($"  Путь к сертификату: {cfg.SslCertPath}");
    Console.WriteLine($"  Путь к ключу      : {cfg.SslKeyPath}");
    Console.WriteLine();

    Console.Write($"Включить SSL/TLS? (y/n) [{(cfg.EnableSsl ? "y" : "n")}]: ");
    var sslChoice = Console.ReadLine()?.Trim().ToLowerInvariant();
    if (string.IsNullOrEmpty(sslChoice)) return;

    bool enableSsl = sslChoice == "y" || sslChoice == "д" || sslChoice == "yes";
    string certPath = cfg.SslCertPath;
    string keyPath = cfg.SslKeyPath;
    int port = cfg.ListenPort;

    if (enableSsl)
    {
        if (port == 80) port = 443;
        Console.Write($"Путь к SSL сертификату (.crt) [{certPath}]: ");
        var cIn = Console.ReadLine()?.Trim();
        if (!string.IsNullOrWhiteSpace(cIn)) certPath = cIn;

        Console.Write($"Путь к закрытому ключу SSL (.key) [{keyPath}]: ");
        var kIn = Console.ReadLine()?.Trim();
        if (!string.IsNullOrWhiteSpace(kIn)) keyPath = kIn;
    }
    else if (port == 443)
    {
        port = 80;
    }

    SaveNginxConfigSettings(path, cfg.DomainName, port, enableSsl, certPath, keyPath, cfg.ExportPath);
    PrintSuccess($"Настройки SSL сохранены (SSL={(enableSsl ? "ON" : "OFF")}, порт={port}).");
}

static void GenerateSelfSignedNginxCert(string path, string repoRoot)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── Генерация криптостойкого TLS/SSL-сертификата (.crt + .key) для Nginx и Kestrel ───");
    Console.ResetColor();

    var cfg = GetNginxConfigSettings(path, repoRoot);
    var (upstream, ips) = GetNginxParamsFromConfig(path);

    Console.WriteLine("Выберите криптографический алгоритм ключа сертификата:");
    Console.WriteLine("  1. ECDSA P-256 (256 бит, NIST secp256r1 + SHA-256, TLS 1.3 AES-256-GCM) [По умолчанию — современный стандарт 256 бит]");
    Console.WriteLine("  2. ECDSA P-384 (384 бит, NIST secp384r1 + SHA-384, повышенная стойкость 384 бит)");
    Console.WriteLine("  3. RSA-4096    (4096 бит + SHA-384, классическая криптостойкость >128 бит)");
    Console.Write("Ваш выбор [1-3, по умолчанию 1]: ");
    var algChoice = Console.ReadLine()?.Trim();

    string defaultDomain = string.IsNullOrWhiteSpace(cfg.DomainName) ? "verify.company.local" : cfg.DomainName;
    Console.Write($"\nВведите домен или IP узла для SSL-сертификата [по умолчанию: {defaultDomain}]: ");
    var domInput = Console.ReadLine()?.Trim();
    string domain = string.IsNullOrWhiteSpace(domInput) ? defaultDomain : domInput
        .Replace("http://", "", StringComparison.OrdinalIgnoreCase)
        .Replace("https://", "", StringComparison.OrdinalIgnoreCase)
        .TrimEnd('/');

    Console.Write("Срок действия сертификата в годах [по умолчанию: 5]: ");
    var yearsInput = Console.ReadLine()?.Trim();
    int years = int.TryParse(yearsInput, out var y) && y > 0 && y <= 30 ? y : 5;

    try
    {
        string certsDir = (OperatingSystem.IsLinux() && string.IsNullOrEmpty(FindRepoRoot(repoRoot)) && Directory.Exists("/etc/dcs-verifier"))
            ? "/etc/dcs-verifier/certs"
            : Path.Combine(repoRoot, "deploy", "nginx", "certs");
        Directory.CreateDirectory(certsDir);

        string crtPath = Path.Combine(certsDir, "verifier.crt");
        string keyPath = Path.Combine(certsDir, "verifier.key");
        string pfxPath = Path.Combine(certsDir, "verifier.pfx");

        var sanBuilder = new SubjectAlternativeNameBuilder();
        var dnsList = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost", Environment.MachineName };
        if (IPAddress.TryParse(domain, out var domIp))
            sanBuilder.AddIpAddress(domIp);
        else
            dnsList.Add(domain);

        foreach (var dns in dnsList)
        {
            if (!IPAddress.TryParse(dns, out _))
                sanBuilder.AddDnsName(dns);
        }

        sanBuilder.AddIpAddress(IPAddress.Loopback);
        sanBuilder.AddIpAddress(IPAddress.IPv6Loopback);

        foreach (var (_, ipStr) in GetActiveLocalAdapterIps())
        {
            if (IPAddress.TryParse(ipStr, out var ip) && !ip.Equals(domIp))
                sanBuilder.AddIpAddress(ip);
        }

        var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        var notAfter = notBefore.AddYears(years);
        string algDescription;
        string crtPem;
        string keyPem;
        byte[] pfxBytes;
        // 256-битный ключ защиты PFX (32 байта = 256 бит энтропии)
        string pfxPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        if (algChoice == "3")
        {
            algDescription = "RSA-4096 / SHA-384 (ключ 4096 бит, TLS AES-256-GCM)";
            using var rsa = RSA.Create(4096);
            var req = new CertificateRequest($"CN={domain}", rsa, HashAlgorithmName.SHA384, RSASignaturePadding.Pkcs1);
            AddStandardVerifierTlsExtensions(req, sanBuilder, isEcdsa: false);
            using var cert = req.CreateSelfSigned(notBefore, notAfter);
            crtPem = cert.ExportCertificatePem();
            keyPem = rsa.ExportPkcs8PrivateKeyPem();
            pfxBytes = cert.Export(X509ContentType.Pfx, pfxPassword);
        }
        else if (algChoice == "2")
        {
            algDescription = "ECDSA P-384 / SHA-384 (ключ 384 бит, TLS AES-256-GCM)";
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            var req = new CertificateRequest($"CN={domain}", ecdsa, HashAlgorithmName.SHA384);
            AddStandardVerifierTlsExtensions(req, sanBuilder, isEcdsa: true);
            using var cert = req.CreateSelfSigned(notBefore, notAfter);
            crtPem = cert.ExportCertificatePem();
            keyPem = ecdsa.ExportPkcs8PrivateKeyPem();
            pfxBytes = cert.Export(X509ContentType.Pfx, pfxPassword);
        }
        else
        {
            algDescription = "ECDSA P-256 / SHA-256 (ключ 256 бит, TLS AES-256-GCM)";
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest($"CN={domain}", ecdsa, HashAlgorithmName.SHA256);
            AddStandardVerifierTlsExtensions(req, sanBuilder, isEcdsa: true);
            using var cert = req.CreateSelfSigned(notBefore, notAfter);
            crtPem = cert.ExportCertificatePem();
            keyPem = ecdsa.ExportPkcs8PrivateKeyPem();
            pfxBytes = cert.Export(X509ContentType.Pfx, pfxPassword);
        }

        File.WriteAllText(crtPath, crtPem, new UTF8Encoding(false));
        File.WriteAllText(keyPath, keyPem, new UTF8Encoding(false));
        File.WriteAllBytes(pfxPath, pfxBytes);

        SetSecureFilePermissions(keyPath);
        SetSecureFilePermissions(pfxPath);

        string configCertPath = crtPath.Replace('\\', '/');
        string configKeyPath = keyPath.Replace('\\', '/');

        int sslPort = 443;
        SaveNginxConfigSettings(path, domain, sslPort, true, configCertPath, configKeyPath, cfg.ExportPath);

        string confText = GenerateNginxConfigText(domain, sslPort, true, configCertPath, configKeyPath, upstream, ips);
        File.WriteAllText(cfg.ExportPath, confText, new UTF8Encoding(false));

        PrintSuccess("TLS/SSL-сертификат и закрытый ключ успешно созданы!");
        Console.WriteLine($"  Алгоритм ключа : {algDescription}");
        Console.WriteLine($"  Сертификат PEM : {crtPath}");
        Console.WriteLine($"  Ключ PEM (600) : {keyPath}");
        Console.WriteLine($"  Контейнер PFX  : {pfxPath} (ключ 256 бит)");
        Console.WriteLine($"  Конфиг Nginx   : {cfg.ExportPath} (порт 443 ssl + HTTP->HTTPS 301 редирект)");

        Console.Write("\nУстановить сертификат в системное хранилище доверенных корневых ЦС на этом компьютере? (y/n) [y]: ");
        var trustAns = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(trustAns) || trustAns == "y" || trustAns == "д" || trustAns == "yes")
        {
            TryInstallVerifierCertToRoot(crtPath);
        }

        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── Команды установки сертификата на клиентских ПК (Windows / Linux) ───");
        Console.ResetColor();
        Console.WriteLine($"  • Windows (CMD/PowerShell от Админа): certutil -addstore -f \"ROOT\" \"{crtPath}\"");
        Console.WriteLine($"  • Linux (Ubuntu/Debian/Astra)       : sudo cp \"{configCertPath}\" /usr/local/share/ca-certificates/dcs_verifier.crt && sudo update-ca-certificates");
        Console.WriteLine($"  • Linux (RHEL/Alma/ALT/RED OS)      : sudo cp \"{configCertPath}\" /etc/pki/ca-trust/source/anchors/dcs_verifier.crt && sudo update-ca-trust");
        Console.WriteLine("  Используйте пункт 7 ('Перезагрузить Nginx') для применения.");
    }
    catch (Exception ex)
    {
        PrintError($"Не удалось сгенерировать сертификат: {ex.Message}");
    }
}

static void AddStandardVerifierTlsExtensions(CertificateRequest req, SubjectAlternativeNameBuilder sanBuilder, bool isEcdsa)
{
    req.CertificateExtensions.Add(sanBuilder.Build());
    req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
    req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
        new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
    var keyUsage = isEcdsa
        ? X509KeyUsageFlags.DigitalSignature
        : (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment);
    req.CertificateExtensions.Add(new X509KeyUsageExtension(keyUsage, true));
    req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
}

static void TryInstallVerifierCertToRoot(string crtPath)
{
    try
    {
        using var publicCert = new X509Certificate2(crtPath);
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(publicCert);
        store.Close();
        PrintSuccess("  [OK] Сертификат добавлен в Доверенные корневые центры сертификации (CurrentUser\\Root)!");
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"  [!] Не удалось автоматически импортировать сертификат: {ex.Message}");
        Console.ResetColor();
    }
}

static void SetSecureFilePermissions(string keyFilePath)
{
    if (string.IsNullOrWhiteSpace(keyFilePath) || !File.Exists(keyFilePath)) return;

    try
    {
        if (OperatingSystem.IsWindows())
        {
            var fileInfo = new FileInfo(keyFilePath);
            var fileSecurity = new System.Security.AccessControl.FileSecurity();
            fileSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var currentUser = System.Security.Principal.WindowsIdentity.GetCurrent().User;
            if (currentUser != null)
            {
                fileSecurity.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    currentUser,
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.AccessControlType.Allow));
            }

            var systemSid = new System.Security.Principal.SecurityIdentifier(
                System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
            fileSecurity.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                systemSid,
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.AccessControlType.Allow));

            fileInfo.SetAccessControl(fileSecurity);
        }
        else if (!OperatingSystem.IsWindows())
        {
            var mode = string.Equals(Path.GetFullPath(keyFilePath), "/etc/dcs-verifier/dcs-verifier.env", StringComparison.Ordinal)
                ? (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead)
                : (UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(keyFilePath, mode);
        }
    }
    catch { }
}

static void TestNginxSyntax(string? nginxCli, string repoRoot)
{
    if (string.IsNullOrEmpty(nginxCli))
    {
        PrintError("Утилита nginx не найдена в системе. Установите Nginx или добавьте его в системный PATH.");
        return;
    }

    string? nginxDir = Path.GetDirectoryName(nginxCli);
    string defaultMainConf = OperatingSystem.IsWindows() && !string.IsNullOrEmpty(nginxDir)
        ? Path.Combine(nginxDir, "conf", "nginx.conf")
        : "/etc/nginx/nginx.conf";

    Console.Write($"Укажите путь к основному nginx.conf [по умолчанию: {defaultMainConf}]: ");
    var input = Console.ReadLine()?.Trim();
    string confPath = !string.IsNullOrWhiteSpace(input) ? input : defaultMainConf;

    if (!File.Exists(confPath))
    {
        PrintError($"Файл конфигурации не найден: {confPath}.");
        return;
    }

    try
    {
        string args = !string.IsNullOrEmpty(nginxDir) && OperatingSystem.IsWindows()
            ? $"-t -p \"{nginxDir}\" -c \"{confPath}\""
            : $"-t -c \"{confPath}\"";

        var psi = new ProcessStartInfo(nginxCli, args)
        {
            WorkingDirectory = nginxDir ?? Directory.GetCurrentDirectory(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        // Переменная окружения NGINX зарезервирована самим Nginx для передачи дескрипторов сокетов при hot-upgrade
        psi.Environment.Remove("NGINX");

        using var proc = Process.Start(psi);
        if (proc != null)
        {
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();

            if (!string.IsNullOrWhiteSpace(stdout))
                Console.WriteLine(stdout);
            if (!string.IsNullOrWhiteSpace(stderr))
                Console.WriteLine(stderr);

            if (proc.ExitCode == 0)
                PrintSuccess("Синтаксис Nginx конфигурации успешно проверен (тест пройден)!");
            else
                PrintError($"Обнаружены ошибки синтаксиса (код возврата {proc.ExitCode}).");
        }
    }
    catch (Exception ex)
    {
        PrintError($"Ошибка запуска проверки Nginx: {ex.Message}");
    }
}

static void ReloadNginx(string? nginxCli)
{
    if (string.IsNullOrEmpty(nginxCli))
    {
        PrintError("Утилита nginx не найдена в системе.");
        return;
    }

    try
    {
        string? nginxDir = Path.GetDirectoryName(nginxCli);
        string args = !string.IsNullOrEmpty(nginxDir) && OperatingSystem.IsWindows()
            ? $"-p \"{nginxDir}\" -s reload"
            : "-s reload";

        var psi = new ProcessStartInfo(nginxCli, args)
        {
            WorkingDirectory = nginxDir ?? Directory.GetCurrentDirectory(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.Environment.Remove("NGINX");

        using var proc = Process.Start(psi);
        if (proc != null)
        {
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            if (!string.IsNullOrWhiteSpace(stderr))
                Console.WriteLine(stderr);

            if (proc.ExitCode == 0)
                PrintSuccess("Команда reload успешно отправлена в Nginx.");
            else
                PrintError("Не удалось отправить сигнал перезагрузки. Убедитесь, что Nginx запущен.");
        }
    }
    catch (Exception ex)
    {
        PrintError($"Ошибка: {ex.Message}");
    }
}

static (string upstream, List<string> ips) GetNginxParamsFromConfig(string path)
{
    string upstream = "127.0.0.1:5100";
    var ips = new List<string> { "127.0.0.1" };

    if (File.Exists(path))
    {
        try
        {
            var doc = JsonNode.Parse(File.ReadAllText(path));
            string mode = doc?["Hosting"]?["Mode"]?.ToString() ?? "Http";
            if (mode.Equals("UnixSocket", StringComparison.OrdinalIgnoreCase))
            {
                string sock = doc?["Hosting"]?["UnixSocket"]?["Path"]?.ToString() ?? "/run/dcs-verifier/dcs-verifier.sock";
                upstream = $"unix:{sock}";
            }
            else
            {
                string ip = doc?["Hosting"]?["Http"]?["Ip"]?.ToString() ?? "127.0.0.1";
                string port = doc?["Hosting"]?["Http"]?["Port"]?.ToString() ?? "5100";
                upstream = $"{ip}:{port}";
            }

            string rawIps = doc?["Sync"]?["ApiAllowedHosts"]?.ToString() ?? "127.0.0.1;localhost";
            var parts = rawIps.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var p in parts)
            {
                // Директива allow в Nginx принимает только IP-адреса, CIDR-подсети (x.x.x.x/24), unix: или all (не доменные имена)
                string ipPart = p.Contains('/') ? p.Split('/')[0] : p;
                bool isValidNginxAllow = IPAddress.TryParse(ipPart, out _) ||
                                         p.Equals("all", StringComparison.OrdinalIgnoreCase) ||
                                         p.StartsWith("unix:", StringComparison.OrdinalIgnoreCase);

                if (isValidNginxAllow && !ips.Contains(p, StringComparer.OrdinalIgnoreCase))
                    ips.Add(p);
            }
        }
        catch { }
    }

    return (upstream, ips);
}

static (string DomainName, int ListenPort, bool EnableSsl, string SslCertPath, string SslKeyPath, string ExportPath) GetNginxConfigSettings(string path, string repoRoot)
{
    string domain = "verify.company.local";
    int port = 80;
    bool enableSsl = false;
    string certPath = "/etc/ssl/certs/verifier.crt";
    string keyPath = "/etc/ssl/private/verifier.key";
    string exportPath = (OperatingSystem.IsLinux() && string.IsNullOrEmpty(FindRepoRoot(repoRoot)))
        ? (Directory.Exists("/etc/nginx/sites-available")
            ? "/etc/nginx/sites-available/dcs-verifier.conf"
            : "/etc/nginx/conf.d/dcs-verifier.conf")
        : Path.Combine(repoRoot, "deploy", "nginx", "dcs-verifier.conf");

    if (File.Exists(path))
    {
        try
        {
            var doc = JsonNode.Parse(File.ReadAllText(path));
            var nginx = doc?["Nginx"];
            if (nginx != null)
            {
                string? d = nginx["DomainName"]?.ToString();
                if (!string.IsNullOrWhiteSpace(d)) domain = d;

                if (int.TryParse(nginx["ListenPort"]?.ToString(), out int p) && p > 0 && p <= 65535)
                    port = p;

                if (bool.TryParse(nginx["EnableSsl"]?.ToString(), out bool ssl))
                    enableSsl = ssl;

                string? c = nginx["SslCertPath"]?.ToString();
                if (!string.IsNullOrWhiteSpace(c)) certPath = c;

                string? k = nginx["SslKeyPath"]?.ToString();
                if (!string.IsNullOrWhiteSpace(k)) keyPath = k;

                string? e = nginx["ExportPath"]?.ToString();
                if (!string.IsNullOrWhiteSpace(e)) exportPath = e;
            }
        }
        catch { }
    }

    return (domain, port, enableSsl, certPath, keyPath, exportPath);
}

static void SaveNginxConfigSettings(
    string path,
    string domainName,
    int listenPort,
    bool enableSsl,
    string? sslCertPath,
    string? sslKeyPath,
    string? exportPath)
{
    UpdateConfig(path, doc =>
    {
        var nginx = EnsureSection(doc, "Nginx");
        nginx["DomainName"] = domainName;
        nginx["ListenPort"] = listenPort;
        nginx["EnableSsl"] = enableSsl;
        if (!string.IsNullOrWhiteSpace(sslCertPath))
            nginx["SslCertPath"] = sslCertPath;
        if (!string.IsNullOrWhiteSpace(sslKeyPath))
            nginx["SslKeyPath"] = sslKeyPath;
        if (!string.IsNullOrWhiteSpace(exportPath))
            nginx["ExportPath"] = exportPath;

        // Если в корневом AllowedHosts задан конкретный список (не '*'), добавляем туда новый домен
        string currentAllowedHosts = doc["AllowedHosts"]?.ToString() ?? "*";
        if (!string.IsNullOrWhiteSpace(currentAllowedHosts) && currentAllowedHosts != "*")
        {
            var hostList = currentAllowedHosts
                .Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            if (!hostList.Contains(domainName, StringComparer.OrdinalIgnoreCase) && !hostList.Contains("*"))
            {
                hostList.Add(domainName);
                doc["AllowedHosts"] = string.Join(";", hostList);
            }
        }
    });
}

static (bool IsInUse, List<string> Endpoints, List<string> ProcessDescriptions) InspectPortUsage(int port)
{
    var endpoints = new List<string>();
    var processes = new List<string>();
    try
    {
        var activeListeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
        foreach (var ep in activeListeners.Where(e => e.Port == port))
        {
            string epStr = $"{ep.Address}:{ep.Port}";
            if (!endpoints.Contains(epStr))
                endpoints.Add(epStr);
        }

        if (endpoints.Count > 0 && OperatingSystem.IsWindows())
        {
            try
            {
                var psi = new ProcessStartInfo("netstat", "-ano -p tcp")
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    string output = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(1500);
                    var pids = new HashSet<int>();
                    foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (!line.Contains("LISTENING", StringComparison.OrdinalIgnoreCase)) continue;
                        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 5 && parts[1].EndsWith($":{port}", StringComparison.Ordinal))
                        {
                            if (int.TryParse(parts[^1], out int pid) && pid > 0)
                                pids.Add(pid);
                        }
                    }

                    foreach (int pid in pids)
                    {
                        try
                        {
                            using var p = Process.GetProcessById(pid);
                            processes.Add($"{p.ProcessName} (PID {pid})");
                        }
                        catch
                        {
                            processes.Add($"PID {pid}");
                        }
                    }
                }
            }
            catch { }
        }
    }
    catch { }

    return (endpoints.Count > 0, endpoints, processes);
}

static void CheckAndWarnPortConflict(int port)
{
    var (inUse, endpoints, owners) = InspectPortUsage(port);
    if (!inUse) return;

    bool onlyNginx = owners.Count > 0 && owners.All(o => o.Contains("nginx", StringComparison.OrdinalIgnoreCase));
    if (onlyNginx)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"\n  [i] Порт {port} сейчас прослушивается запущенным процессом Nginx ({string.Join(", ", owners)}).");
        Console.ResetColor();
        return;
    }

    string ownersText = owners.Count > 0 ? $" Процессы: {string.Join(", ", owners)}." : "";
    Console.ForegroundColor = ConsoleColor.Yellow;
    Console.WriteLine($"\n  ⚠️  [ПРЕДУПРЕЖДЕНИЕ О КОНФЛИКТЕ ПОРТА {port}]");
    Console.WriteLine($"      На порту {port} уже слушает другой сервис ({string.Join(", ", endpoints)}).{ownersText}");
    Console.WriteLine($"      Если на этом порту запущена Веб-панель ЦУ (127.0.0.1:{port}), ОС Windows будет отдавать");
    Console.WriteLine($"      весь локальный трафик (localhost:{port}) в ЦУ в обход Nginx (0.0.0.0:{port}), либо Nginx");
    Console.WriteLine($"      не сможет занять порт при запуске (bind failed).");
    Console.ResetColor();
}

// ══════════════════════════════════════════════════════════════════════
// 4. ТОКЕНЫ ДОСТУПА И ED25519
// ══════════════════════════════════════════════════════════════════════
static void MenuSecurityTokens(string path, string repoRoot)
{
    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("       ТОКЕНЫ СИНХРОНИЗАЦИИ И ПУБЛИЧНЫЙ КЛЮЧ ED25519           ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        string syncToken = "";
        string healthToken = "";
        string dcsKey = "";
        int skew = 300;

        if (File.Exists(path))
        {
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(path));
                syncToken = doc?["Sync"]?["RouteToken"]?.ToString() ?? "";
                healthToken = doc?["Sync"]?["HealthRouteToken"]?.ToString() ?? "";
                dcsKey = doc?["Sync"]?["DcsPublicKey"]?.ToString() ?? "";
                if (int.TryParse(doc?["Sync"]?["AllowedTimestampSkewSeconds"]?.ToString(), out int s))
                    skew = s;
            }
            catch { }
        }

        string? envSync = Environment.GetEnvironmentVariable("DCS_SYNC_ROUTE_TOKEN");
        if (!string.IsNullOrWhiteSpace(envSync)) syncToken = envSync.Trim();

        string? envHealth = Environment.GetEnvironmentVariable("DCS_HEALTH_ROUTE_TOKEN");
        if (!string.IsNullOrWhiteSpace(envHealth)) healthToken = envHealth.Trim();

        string? envKey = Environment.GetEnvironmentVariable("DCS_PUBLIC_KEY");
        if (!string.IsNullOrWhiteSpace(envKey)) dcsKey = envKey.Trim();

        if (string.IsNullOrWhiteSpace(syncToken))
        {
            syncToken = "sec-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            UpdateConfig(path, doc => EnsureSection(doc, "Sync")["RouteToken"] = syncToken);
        }

        if (string.IsNullOrWhiteSpace(healthToken))
        {
            healthToken = "hlt-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            UpdateConfig(path, doc => EnsureSection(doc, "Sync")["HealthRouteToken"] = healthToken);
        }

        string dotEnvPath = (OperatingSystem.IsLinux() && string.IsNullOrEmpty(FindRepoRoot(repoRoot)) && Directory.Exists("/etc/dcs-verifier"))
            ? "/etc/dcs-verifier/dcs-verifier.env"
            : Path.Combine(repoRoot, ".env");
        Console.WriteLine($"  Файл секретов (.env)   : {(File.Exists(dotEnvPath) ? $"{dotEnvPath} (активен)" : "не создан (используется appsettings.json)")}");
        Console.WriteLine();
        Console.WriteLine($"  1. Sync RouteToken     : {syncToken}");
        Console.WriteLine($"     Маршрут синхронизации: /api/v1/sync-{syncToken}");
        Console.WriteLine();
        Console.WriteLine($"  2. Health RouteToken   : {healthToken}");
        Console.WriteLine($"     Маршрут проверки     : /api/v1/health-{healthToken}");
        Console.WriteLine();
        Console.WriteLine($"  3. DCS Master Public Key: {(string.IsNullOrEmpty(dcsKey) ? "(НЕ ЗАДАН)" : dcsKey)}");
        Console.WriteLine();
        Console.WriteLine($"  4. Допустимый дрейф времени (Skew): {skew} сек.");
        Console.WriteLine();
        Console.WriteLine("  5. 🎲 Сгенерировать новую пару криптостойких токенов (Route + Health)");
        Console.WriteLine("  6. 🛡️ Экспортировать токены и ключ в защищённый файл .env (Cross-Platform)");
        Console.WriteLine("  0. Назад в главное меню");
        Console.WriteLine();
        Console.Write("Выберите действие [0-6]: ");

        var choice = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(choice) || choice == "0") return;

        switch (choice)
        {
            case "1":
                Console.Write("\nВведите новый Sync RouteToken (8-64 символа): ");
                var newToken = Console.ReadLine()?.Trim();
                if (!string.IsNullOrWhiteSpace(newToken) && newToken.Length >= 8)
                {
                    UpdateConfig(path, doc => EnsureSection(doc, "Sync")["RouteToken"] = newToken);
                    Environment.SetEnvironmentVariable("DCS_SYNC_ROUTE_TOKEN", newToken);
                    if (File.Exists(dotEnvPath))
                        SaveSecretsToDotEnv(dotEnvPath, newToken, healthToken, dcsKey);
                    PrintSuccess($"Sync RouteToken обновлен на: {newToken}");
                }
                else
                {
                    PrintError("Токен должен содержать не менее 8 символов.");
                }
                Pause();
                break;

            case "2":
                Console.Write("\nВведите новый Health RouteToken (8-64 символа): ");
                var newHltToken = Console.ReadLine()?.Trim();
                if (!string.IsNullOrWhiteSpace(newHltToken) && newHltToken.Length >= 8)
                {
                    UpdateConfig(path, doc => EnsureSection(doc, "Sync")["HealthRouteToken"] = newHltToken);
                    Environment.SetEnvironmentVariable("DCS_HEALTH_ROUTE_TOKEN", newHltToken);
                    if (File.Exists(dotEnvPath))
                        SaveSecretsToDotEnv(dotEnvPath, syncToken, newHltToken, dcsKey);
                    PrintSuccess($"Health RouteToken обновлен на: {newHltToken}");
                }
                else
                {
                    PrintError("Токен должен содержать не менее 8 символов.");
                }
                Pause();
                break;

            case "3":
                Console.WriteLine("\nПубличный ключ DCS Master (32 байта) — 64 символа в Hex [0-9a-fA-F] или 44 символа в Base64 (с '=' на конце).");
                Console.Write("Введите публичный ключ DCS Master: ");
                var keyInput = Console.ReadLine()?.Trim();
                if (TryValidateEd25519PublicKey(keyInput, out string keyError))
                {
                    UpdateConfig(path, doc => EnsureSection(doc, "Sync")["DcsPublicKey"] = keyInput!);
                    Environment.SetEnvironmentVariable("DCS_PUBLIC_KEY", keyInput!);
                    if (File.Exists(dotEnvPath))
                        SaveSecretsToDotEnv(dotEnvPath, syncToken, healthToken, keyInput!);
                    PrintSuccess("Публичный ключ DCS Master (Ed25519, 32 байта) криптографически проверен и сохранен.");
                }
                else
                {
                    PrintError(keyError);
                }
                Pause();
                break;

            case "4":
                Console.Write($"\nВведите допустимый дрейф времени в секундах [текущий: {skew}]: ");
                if (int.TryParse(Console.ReadLine()?.Trim(), out int newSkew) && newSkew >= 30)
                {
                    UpdateConfig(path, doc => EnsureSection(doc, "Sync")["AllowedTimestampSkewSeconds"] = newSkew);
                    PrintSuccess($"Дрейф времени обновлен на {newSkew} сек.");
                }
                Pause();
                break;

            case "5":
                string genSync = "sec-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                string genHealth = "hlt-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                UpdateConfig(path, doc =>
                {
                    var syncSec = EnsureSection(doc, "Sync");
                    syncSec["RouteToken"] = genSync;
                    syncSec["HealthRouteToken"] = genHealth;
                });
                Environment.SetEnvironmentVariable("DCS_SYNC_ROUTE_TOKEN", genSync);
                Environment.SetEnvironmentVariable("DCS_HEALTH_ROUTE_TOKEN", genHealth);
                if (File.Exists(dotEnvPath))
                    SaveSecretsToDotEnv(dotEnvPath, genSync, genHealth, dcsKey);
                PrintSuccess($"Сгенерированы новые криптостойкие токены:");
                Console.WriteLine($"  Sync RouteToken   : {genSync}");
                Console.WriteLine($"  Health RouteToken : {genHealth}");
                Console.WriteLine("\n[ВАЖНО] Скопируйте эти токены в nodes.json на стороне DCS Master!");
                Pause();
                break;

            case "6":
                SaveSecretsToDotEnv(dotEnvPath, syncToken, healthToken, dcsKey);
                PrintSuccess($"Секреты (DCS_SYNC_ROUTE_TOKEN, DCS_HEALTH_ROUTE_TOKEN, DCS_PUBLIC_KEY) сохранены в защищённый файл: {dotEnvPath}");
                Console.WriteLine("  Права доступа к файлу ограничены текущим пользователем и SYSTEM (ACL / chmod 600).");
                Pause();
                break;

            default:
                break;
        }
    }
}

// ══════════════════════════════════════════════════════════════════════
// 5. БЕЛЫЙ СПИСОК ХОСТОВ И IP
// ══════════════════════════════════════════════════════════════════════
static void MenuAllowedHosts(string path)
{
    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("           БЕЛЫЙ СПИСОК ХОСТОВ И IP (ALLOWED HOSTS)            ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        string allowedHosts = "*";
        string apiAllowed = "127.0.0.1;localhost";

        if (File.Exists(path))
        {
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(path));
                allowedHosts = doc?["AllowedHosts"]?.ToString() ?? allowedHosts;
                apiAllowed = doc?["Sync"]?["ApiAllowedHosts"]?.ToString() ?? apiAllowed;
            }
            catch { }
        }

        Console.WriteLine($"  1. Публичный периметр UI (AllowedHosts): {allowedHosts}");
        Console.WriteLine("     Применяется к публичным страницам карточек чертежей (/ и /v/).");
        Console.WriteLine();
        Console.WriteLine($"  2. Внутренний периметр API (Sync:ApiAllowedHosts): {apiAllowed}");
        Console.WriteLine("     Применяется к /api/v1/sync-* и /api/v1/health-* ");
        Console.WriteLine();
        Console.WriteLine("  0. Назад в главное меню");
        Console.WriteLine();
        Console.Write("Выберите действие [0-2]: ");

        var choice = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(choice) || choice == "0") return;

        switch (choice)
        {
            case "1":
                Console.Write("\nВведите AllowedHosts (напр. * или verify.company.ru;localhost): ");
                var newAh = Console.ReadLine()?.Trim();
                if (!string.IsNullOrWhiteSpace(newAh))
                {
                    UpdateConfig(path, doc => doc["AllowedHosts"] = newAh);
                    PrintSuccess($"AllowedHosts обновлен на: {newAh}");
                }
                Pause();
                break;

            case "2":
                Console.Write("\nВведите Sync:ApiAllowedHosts (через ';', напр. 127.0.0.1;localhost;10.0.0.15): ");
                var newApiAh = Console.ReadLine()?.Trim();
                if (!string.IsNullOrWhiteSpace(newApiAh))
                {
                    UpdateConfig(path, doc => EnsureSection(doc, "Sync")["ApiAllowedHosts"] = newApiAh);
                    PrintSuccess($"ApiAllowedHosts обновлен на: {newApiAh}");
                }
                Pause();
                break;

            default:
                break;
        }
    }
}

// ══════════════════════════════════════════════════════════════════════
// 6. БАЗА ДАННЫХ SQLITE
// ══════════════════════════════════════════════════════════════════════
static void MenuDatabase(string path, string repoRoot)
{
    try { Console.Clear(); } catch { }
    PrintHeader();
    Console.WriteLine("─── 🗄️ База данных SQLite (Public Registry) ───\n");

    string? rawDbPath = null;
    if (File.Exists(path))
    {
        try
        {
            var doc = JsonNode.Parse(File.ReadAllText(path));
            rawDbPath = doc?["Database"]?["Path"]?.ToString();
        }
        catch { }
    }

    string dbPath = ResolveVerifierDbPath(rawDbPath, repoRoot);

    Console.WriteLine($"  Текущий путь: {dbPath}");
    bool exists = File.Exists(dbPath);
    Console.WriteLine($"  Существует  : {(exists ? "Да" : "Нет")}");
    if (exists)
    {
        var fi = new FileInfo(dbPath);
        Console.WriteLine($"  Размер файла: {fi.Length / 1024.0:F2} КБ");
    }

    Console.WriteLine();
    Console.Write("Введите новый путь к базе данных (или Enter, чтобы оставить без изменений): ");
    var input = Console.ReadLine()?.Trim();
    if (!string.IsNullOrWhiteSpace(input))
    {
        UpdateConfig(path, doc => EnsureSection(doc, "Database")["Path"] = input);
        PrintSuccess($"Путь к базе данных обновлен на: {input}");
    }
    Pause();
}

// ══════════════════════════════════════════════════════════════════════
// 7. ЛОГИРОВАНИЕ SERILOG
// ══════════════════════════════════════════════════════════════════════
static void MenuLogging(string path)
{
    try { Console.Clear(); } catch { }
    PrintHeader();
    Console.WriteLine("─── 📝 Логирование (Serilog) ───\n");

    string currentLvl = "Information";
    if (File.Exists(path))
    {
        try
        {
            var doc = JsonNode.Parse(File.ReadAllText(path));
            currentLvl = doc?["Serilog"]?["MinimumLevel"]?["Default"]?.ToString() ?? currentLvl;
        }
        catch { }
    }

    Console.WriteLine($"  Текущий уровень: {currentLvl}");
    Console.WriteLine();
    Console.WriteLine("  1. Information (рекомендуется для Production)");
    Console.WriteLine("  2. Debug       (подробная отладка для поиска ошибок)");
    Console.WriteLine("  3. Warning     (только предупреждения и ошибки)");
    Console.WriteLine("  0. Отмена");
    Console.WriteLine();
    Console.Write("Выберите уровень [0-3]: ");

    var choice = Console.ReadLine()?.Trim();
    string? selected = choice switch
    {
        "1" => "Information",
        "2" => "Debug",
        "3" => "Warning",
        _ => null
    };

    if (selected != null)
    {
        UpdateConfig(path, doc =>
        {
            var serilog = EnsureSection(doc, "Serilog");
            var minLvl = EnsureSection(serilog, "MinimumLevel");
            minLvl["Default"] = selected;
        });
        PrintSuccess($"Уровень логирования изменен на: {selected}");
    }
    Pause();
}

// ══════════════════════════════════════════════════════════════════════
// 8. САМОДИАГНОСТИКА ГОТОВНОСТИ УЗЛА
// ══════════════════════════════════════════════════════════════════════
static void RunDiagnostics(string path, string repoRoot)
{
    try { Console.Clear(); } catch { }
    PrintHeader();
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("─── 🧪 ДИАГНОСТИКА ГОТОВНОСТИ EDGE-УЗЛА ВЕРИФИКАТОРА ───");
    Console.ResetColor();
    Console.WriteLine();

    if (!File.Exists(path))
    {
        PrintError($"[CRITICAL] Файл конфигурации appsettings.json не найден!");
        Pause();
        return;
    }

    var doc = JsonNode.Parse(File.ReadAllText(path));
    if (doc == null) return;

    // 1. Проверка изоляции хостинга
    Console.WriteLine("[1/5] Проверка изоляции Kestrel...");
    string mode = doc["Hosting"]?["Mode"]?.ToString() ?? "Http";
    string ip = doc["Hosting"]?["Http"]?["Ip"]?.ToString() ?? "127.0.0.1";
    int port = int.TryParse(doc["Hosting"]?["Http"]?["Port"]?.ToString(), out var p) ? p : 5100;

    bool isLoopback = ip.StartsWith("127.") || ip == "localhost" || ip == "::1";
    if (mode.Equals("UnixSocket", StringComparison.OrdinalIgnoreCase))
    {
        PrintSuccess("  [+] Kestrel работает через UNIX Domain Socket.");
    }
    else if (isLoopback)
    {
        PrintSuccess($"  [+] Kestrel привязан к локальному Loopback ({ip}:{port}). Прямой доступ извне заблокирован.");
    }
    else
    {
        PrintError($"  [-] ВНИМАНИЕ: Kestrel слушает '{ip}:{port}'! Верификатор в публичной сети без Nginx!");
    }

    // 2. Проверка токенов синхронизации
    Console.WriteLine("\n[2/5] Проверка токенов маскирования маршрутов...");
    string syncToken = Environment.GetEnvironmentVariable("DCS_SYNC_ROUTE_TOKEN")
        ?? doc["Sync"]?["RouteToken"]?.ToString()
        ?? "";
    string healthToken = Environment.GetEnvironmentVariable("DCS_HEALTH_ROUTE_TOKEN")
        ?? doc["Sync"]?["HealthRouteToken"]?.ToString()
        ?? "";

    if (string.IsNullOrWhiteSpace(syncToken) || syncToken.Length < 8)
    {
        PrintError("  [-] Sync RouteToken не настроен или формат неверный.");
    }
    else
    {
        PrintSuccess($"  [+] Sync RouteToken корректен (длина: {syncToken.Length}).");
    }

    if (string.IsNullOrWhiteSpace(healthToken) || healthToken.Length < 8)
    {
        PrintError("  [-] Health RouteToken не настроен или формат неверный.");
    }
    else if (healthToken.Equals(syncToken, StringComparison.OrdinalIgnoreCase))
    {
        PrintError("  [-] ОШИБКА: HealthRouteToken совпадает с SyncRouteToken! Значения токенов должны отличаться.");
    }
    else
    {
        PrintSuccess($"  [+] Health RouteToken корректен и отличается от Sync токена.");
    }

    // 3. Проверка ключа DCS Master
    Console.WriteLine("\n[3/5] Проверка публичного ключа DCS Master (Ed25519)...");
    string pubKey = Environment.GetEnvironmentVariable("DCS_PUBLIC_KEY")
        ?? doc["Sync"]?["DcsPublicKey"]?.ToString()
        ?? "";
    if (string.IsNullOrWhiteSpace(pubKey))
    {
        var trusted = doc["Sync"]?["TrustedPublicKeys"]?.AsArray();
        if (trusted != null && trusted.Count > 0)
            pubKey = trusted[0]?.ToString() ?? "";
    }

    if (string.IsNullOrWhiteSpace(pubKey))
    {
        PrintError("  [-] Публичный ключ DCS Master отсутствует! Синхронизация версий работать не будет.");
    }
    else if (TryValidateEd25519PublicKey(pubKey, out string keyValidationError))
    {
        PrintSuccess($"  [+] Публичный ключ Ed25519 криптографически валиден (32 байта, {pubKey.Length} симв.).");
    }
    else
    {
        PrintError($"  [-] Невалидный публичный ключ Ed25519: {keyValidationError}");
    }

    // 4. Проверка базы данных SQLite
    Console.WriteLine("\n[4/5] Проверка хранилища SQLite...");
    string fullDbPath = ResolveVerifierDbPath(doc["Database"]?["Path"]?.ToString(), repoRoot);
    string? dbDir = Path.GetDirectoryName(fullDbPath);

    try
    {
        if (!string.IsNullOrEmpty(dbDir) && !Directory.Exists(dbDir))
            Directory.CreateDirectory(dbDir);

        string testFile = Path.Combine(dbDir ?? ".", $".test_perm_{Guid.NewGuid():N}.tmp");
        File.WriteAllText(testFile, "test");
        File.Delete(testFile);
        PrintSuccess($"  [+] Директория базы данных доступна на запись: {dbDir}");
    }
    catch (Exception ex)
    {
        PrintError($"  [-] Ошибка доступа к директории базы данных: {ex.Message}");
    }

    // 5. Проверка Nginx
    Console.WriteLine("\n[5/5] Проверка веб-сервера Nginx...");
    string? nginxExe = FindNginxExecutable();
    if (!string.IsNullOrEmpty(nginxExe))
    {
        PrintSuccess($"  [+] Nginx обнаружен в системе: {nginxExe}");
    }
    else
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("  [!] Nginx не найден в системном PATH. Убедитесь, что веб-сервер установлен и настроен.");
        Console.ResetColor();
    }

    Console.WriteLine("\nДиагностика завершена.");
    Pause();
}

// ══════════════════════════════════════════════════════════════════════
// 9. ВРЕМЯ, ЧАСОВОЙ ПОЯС И ПОДПИСЬ САЙТА (BRANDING & TIME)
// ══════════════════════════════════════════════════════════════════════
static void MenuBrandingAndTime(string path)
{
    const string DefaultFooter = "Система контроля версий проектной документации";

    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("      ВРЕМЯ, ЧАСОВОЙ ПОЯС И ПОДПИСЬ САЙТА (BRANDING & TIME)    ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        string timeMode = "Utc";
        string timeZoneId = "";
        int manualOffsetMinutes = 0;
        string footerText = DefaultFooter;

        if (File.Exists(path))
        {
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(path));
                timeMode = doc?["Time"]?["Mode"]?.ToString() ?? "Utc";
                timeZoneId = doc?["Time"]?["TimeZoneId"]?.ToString() ?? "";
                if (int.TryParse(doc?["Time"]?["ManualOffsetMinutes"]?.ToString(), out int off))
                    manualOffsetMinutes = off;
                footerText = doc?["Branding"]?["FooterText"]?.ToString() ?? DefaultFooter;
            }
            catch { }
        }

        Console.WriteLine($"  Текущий режим времени (Time:Mode)       : {timeMode}");
        if (timeMode.Equals("TimeZone", StringComparison.OrdinalIgnoreCase))
            Console.WriteLine($"  Часовой пояс (Time:TimeZoneId)          : {timeZoneId}");
        else if (timeMode.Equals("ManualOffset", StringComparison.OrdinalIgnoreCase))
            Console.WriteLine($"  Ручное смещение (ManualOffsetMinutes)   : {manualOffsetMinutes} мин. (UTC{(manualOffsetMinutes >= 0 ? "+" : "")}{manualOffsetMinutes / 60.0:0.##})");
        Console.WriteLine($"  Подпись сайта (Branding:FooterText)     : {footerText} ({footerText.Length}/100 симв.)");
        Console.WriteLine();
        Console.WriteLine("  ─── Режим отображения времени на карточках (Time:Mode) ───");
        Console.WriteLine("  1. Utc          — Всегда всемирное координированное время (UTC)");
        Console.WriteLine("  2. System       — Системное время и часовой пояс этого сервера");
        Console.WriteLine("  3. TimeZone     — Выбрать часовой пояс (UTC+3 Москва, UTC+5 Екатеринбург, UTC+7 Новосибирск, UTC+10 Владивосток и др.)");
        Console.WriteLine("  4. ManualOffset — Вручную задать смещение в часах/минутах (или текущее время для расчёта смещения)");
        Console.WriteLine();
        Console.WriteLine("  ─── Брендинг карточки верификации (Branding:FooterText) ───");
        Console.WriteLine("  5. Изменить подпись в подвале сайта (до 100 символов)");
        Console.WriteLine("  6. Сбросить подпись к стандартной (\"Система контроля версий проектной документации\")");
        Console.WriteLine("  0. Назад в главное меню");
        Console.WriteLine();
        Console.Write("Выберите действие [0-6]: ");

        var choice = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(choice) || choice == "0") return;

        switch (choice)
        {
            case "1":
                UpdateConfig(path, doc => EnsureSection(doc, "Time")["Mode"] = "Utc");
                PrintSuccess("Режим отображения времени установлен на: Utc (всегда UTC).");
                Pause();
                break;

            case "2":
                UpdateConfig(path, doc => EnsureSection(doc, "Time")["Mode"] = "System");
                PrintSuccess($"Режим отображения времени установлен на: System ({TimeZoneInfo.Local.DisplayName}).");
                Pause();
                break;

            case "3":
                Console.WriteLine("\nВыберите часовой пояс:");
                Console.WriteLine("  1. UTC+2  Калининград  (Europe/Kaliningrad / Kaliningrad Standard Time)");
                Console.WriteLine("  2. UTC+3  Москва       (Europe/Moscow / Russian Standard Time)");
                Console.WriteLine("  3. UTC+4  Самара       (Europe/Samara / Russia Time Zone 3)");
                Console.WriteLine("  4. UTC+5  Екатеринбург (Asia/Yekaterinburg / Ekaterinburg Standard Time)");
                Console.WriteLine("  5. UTC+7  Новосибирск  (Asia/Novosibirsk / N. Central Asia Standard Time)");
                Console.WriteLine("  6. UTC+8  Иркутск      (Asia/Irkutsk / North Asia East Standard Time)");
                Console.WriteLine("  7. UTC+10 Владивосток  (Asia/Vladivostok / Vladivostok Standard Time)");
                Console.WriteLine("  8. Ввести произвольный системный ID часового пояса (IANA или Windows)");
                Console.Write("Ваш выбор [1-8]: ");
                var tzChoice = Console.ReadLine()?.Trim();
                string? candidateTz = tzChoice switch
                {
                    "1" => ResolveSupportedTimeZoneId("Europe/Kaliningrad", "Kaliningrad Standard Time"),
                    "2" => ResolveSupportedTimeZoneId("Europe/Moscow", "Russian Standard Time"),
                    "3" => ResolveSupportedTimeZoneId("Europe/Samara", "Russia Time Zone 3"),
                    "4" => ResolveSupportedTimeZoneId("Asia/Yekaterinburg", "Ekaterinburg Standard Time"),
                    "5" => ResolveSupportedTimeZoneId("Asia/Novosibirsk", "N. Central Asia Standard Time"),
                    "6" => ResolveSupportedTimeZoneId("Asia/Irkutsk", "North Asia East Standard Time"),
                    "7" => ResolveSupportedTimeZoneId("Asia/Vladivostok", "Vladivostok Standard Time"),
                    "8" => PromptCustomTimeZoneId(),
                    _ => null
                };

                if (!string.IsNullOrWhiteSpace(candidateTz))
                {
                    try
                    {
                        var tzInfo = TimeZoneInfo.FindSystemTimeZoneById(candidateTz);
                        UpdateConfig(path, doc =>
                        {
                            var timeSec = EnsureSection(doc, "Time");
                            timeSec["Mode"] = "TimeZone";
                            timeSec["TimeZoneId"] = tzInfo.Id;
                        });
                        PrintSuccess($"Установлен часовой пояс: {tzInfo.Id} ({tzInfo.DisplayName}).");
                    }
                    catch
                    {
                        PrintError($"Часовой пояс '{candidateTz}' не найден в операционной системе.");
                    }
                }
                Pause();
                break;

            case "4":
                Console.WriteLine("\nЗадайте ручное смещение относительно UTC:");
                Console.WriteLine("  • Введите смещение в часах (например: +3, 5, -4, 3:30)");
                Console.WriteLine("  • Или введите текущее местное время в формате ЧЧ:ММ для автоматического расчёта смещения");
                Console.Write("Введите смещение или текущее время: ");
                var offsetInput = Console.ReadLine()?.Trim();
                if (TryParseManualOffsetMinutes(offsetInput, out int parsedMinutes))
                {
                    UpdateConfig(path, doc =>
                    {
                        var timeSec = EnsureSection(doc, "Time");
                        timeSec["Mode"] = "ManualOffset";
                        timeSec["ManualOffsetMinutes"] = parsedMinutes;
                    });
                    PrintSuccess($"Установлено ручное смещение: {parsedMinutes} мин. (UTC{(parsedMinutes >= 0 ? "+" : "")}{parsedMinutes / 60.0:0.##}).");
                }
                else
                {
                    PrintError("Не удалось распознать смещение. Укажите часы (от -14 до +14, например +3) или время ЧЧ:ММ.");
                }
                Pause();
                break;

            case "5":
                Console.WriteLine("\nВведите новую подпись в подвале сайта (от 1 до 100 символов, max 100 символов):");
                Console.Write("> ");
                var newFooter = Console.ReadLine()?.Trim();
                if (string.IsNullOrWhiteSpace(newFooter))
                {
                    PrintError("Подпись не может быть пустой (допустимая длина: от 1 до 100 символов).");
                }
                else if (newFooter.Length > 100)
                {
                    PrintError($"Превышена максимальная длина подписи: введено {newFooter.Length} симв. (max 100 символов). Изменения отклонены.");
                }
                else
                {
                    UpdateConfig(path, doc => EnsureSection(doc, "Branding")["FooterText"] = newFooter);
                    PrintSuccess($"Подпись сайта обновлена ({newFooter.Length}/100 симв.): \"{newFooter}\"");
                }
                Pause();
                break;

            case "6":
                UpdateConfig(path, doc => EnsureSection(doc, "Branding")["FooterText"] = DefaultFooter);
                PrintSuccess($"Подпись сайта сброшена к значению по умолчанию: \"{DefaultFooter}\"");
                Pause();
                break;

            default:
                break;
        }
    }
}

static string ResolveSupportedTimeZoneId(string ianaId, string windowsId)
{
    try
    {
        return TimeZoneInfo.FindSystemTimeZoneById(ianaId).Id;
    }
    catch
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(windowsId).Id;
        }
        catch
        {
            return OperatingSystem.IsWindows() ? windowsId : ianaId;
        }
    }
}

static string? PromptCustomTimeZoneId()
{
    Console.Write("Введите ID часового пояса (например, Europe/Moscow или Russian Standard Time): ");
    return Console.ReadLine()?.Trim();
}

static bool TryParseManualOffsetMinutes(string? input, out int offsetMinutes)
{
    offsetMinutes = 0;
    if (string.IsNullOrWhiteSpace(input))
        return false;

    string trimmed = input.Trim();
    if (trimmed.StartsWith("UTC", StringComparison.OrdinalIgnoreCase))
        trimmed = trimmed[3..].Trim();

    // Вариант 1: целое число часов (например, "+3", "5", "-4") или число минут (> 14 / < -14)
    if (int.TryParse(trimmed, out int val))
    {
        if (val >= -14 && val <= 14)
        {
            offsetMinutes = val * 60;
            return true;
        }
        if (val >= -14 * 60 && val <= 14 * 60)
        {
            offsetMinutes = val;
            return true;
        }
        return false;
    }

    // Вариант 2: формат со знаком "+03:30" или "-04:00"
    if ((trimmed.StartsWith('+') || trimmed.StartsWith('-')) && trimmed.Contains(':'))
    {
        int sign = trimmed.StartsWith('-') ? -1 : 1;
        var parts = trimmed[1..].Split(':');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], out int h) && h >= 0 && h <= 14 &&
            int.TryParse(parts[1], out int m) && m >= 0 && m < 60)
        {
            offsetMinutes = sign * (h * 60 + m);
            return offsetMinutes >= -14 * 60 && offsetMinutes <= 14 * 60;
        }
    }

    // Вариант 3: текущее местное время ЧЧ:ММ для автоматического расчёта смещения от текущего UTC
    if (trimmed.Contains(':'))
    {
        var parts = trimmed.Split(':');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], out int localHour) && localHour >= 0 && localHour < 24 &&
            int.TryParse(parts[1], out int localMin) && localMin >= 0 && localMin < 60)
        {
            DateTime utcNow = DateTime.UtcNow;
            int utcTotalMin = utcNow.Hour * 60 + utcNow.Minute;
            int localTotalMin = localHour * 60 + localMin;
            int diff = localTotalMin - utcTotalMin;
            if (diff > 12 * 60) diff -= 24 * 60;
            if (diff < -12 * 60) diff += 24 * 60;
            // Округляем до ближайших 15 минут
            offsetMinutes = (int)Math.Round(diff / 15.0) * 15;
            return true;
        }
    }

    return false;
}

static bool TryValidateEd25519PublicKey(string? input, out string errorMessage)
{
    errorMessage = string.Empty;
    if (string.IsNullOrWhiteSpace(input))
    {
        errorMessage = "Публичный ключ Ed25519 не может быть пустым.";
        return false;
    }

    string trimmed = input.Trim();
    byte[] decoded;

    bool isHex64 = trimmed.Length == 64 && trimmed.All(Uri.IsHexDigit);
    bool isBase64 = trimmed.Length == 44 && trimmed.EndsWith('=');

    if (isHex64)
    {
        try
        {
            decoded = Convert.FromHexString(trimmed);
        }
        catch
        {
            errorMessage = "Ошибка декодирования Hex-строки публичного ключа Ed25519.";
            return false;
        }
    }
    else if (isBase64)
    {
        try
        {
            decoded = Convert.FromBase64String(trimmed);
        }
        catch
        {
            errorMessage = "Ошибка декодирования Base64-строки публичного ключа Ed25519.";
            return false;
        }
    }
    else
    {
        errorMessage = $"Неверный формат ключа Ed25519 (длина: {trimmed.Length}). Ожидается ровно 32 байта: 64 Hex-символа [0-9a-fA-F] или 44 символа Base64 (с '=' на конце).";
        return false;
    }

    if (decoded.Length != 32)
    {
        errorMessage = $"Декодированный ключ имеет длину {decoded.Length} байт вместо требуемых 32 байт (256 бит).";
        return false;
    }

    if (decoded.All(b => b == 0))
    {
        errorMessage = "Криптографическая ошибка: ключ состоит из одних нулей (вырожденная/слабая точка на кривой Curve25519).";
        return false;
    }

    return true;
}

static void LoadDotEnvFiles(string rootDir)
{
    List<string> candidateFiles =
    [
        Path.Combine(rootDir, ".env"),
        Path.Combine(rootDir, "src", "DocumentControl.Verifier", ".env"),
        Path.Combine(Directory.GetCurrentDirectory(), ".env"),
        Path.Combine(AppContext.BaseDirectory, ".env")
    ];

    if (OperatingSystem.IsLinux())
        candidateFiles.Insert(0, "/etc/dcs-verifier/dcs-verifier.env");

    var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (string file in candidateFiles)
    {
        try
        {
            string fullPath = Path.GetFullPath(file);
            if (!visited.Add(fullPath) || !File.Exists(fullPath))
                continue;

            foreach (string rawLine in File.ReadAllLines(fullPath))
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                    continue;

                if (line.StartsWith("export ", StringComparison.OrdinalIgnoreCase))
                    line = line[7..].Trim();

                int eqIndex = line.IndexOf('=');
                if (eqIndex <= 0)
                    continue;

                string key = line[..eqIndex].Trim();
                string value = line[(eqIndex + 1)..].Trim();
                if (value.Length >= 2 &&
                    ((value.StartsWith('"') && value.EndsWith('"')) ||
                     (value.StartsWith('\'') && value.EndsWith('\''))))
                {
                    value = value[1..^1];
                }

                if (!string.IsNullOrEmpty(key) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
                {
                    Environment.SetEnvironmentVariable(key, value);
                }
            }
        }
        catch { }
    }
}

static void SaveSecretsToDotEnv(string envFilePath, string syncToken, string healthToken, string dcsPublicKey)
{
    var sb = new StringBuilder();
    sb.AppendLine("# DocumentControl.Verifier — защищённый файл секретов (.env)");
    sb.AppendLine($"# Обновлено: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
    sb.AppendLine($"DCS_SYNC_ROUTE_TOKEN={syncToken}");
    sb.AppendLine($"DCS_HEALTH_ROUTE_TOKEN={healthToken}");
    sb.AppendLine($"DCS_PUBLIC_KEY={dcsPublicKey}");

    File.WriteAllText(envFilePath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    SetSecureFilePermissions(envFilePath);

    Environment.SetEnvironmentVariable("DCS_SYNC_ROUTE_TOKEN", syncToken);
    Environment.SetEnvironmentVariable("DCS_HEALTH_ROUTE_TOKEN", healthToken);
    Environment.SetEnvironmentVariable("DCS_PUBLIC_KEY", dcsPublicKey);
}

// ══════════════════════════════════════════════════════════════════════
// ВСПОМОГАТЕЛЬНЫЕ МЕТОДЫ
// ══════════════════════════════════════════════════════════════════════
static JsonObject EnsureSection(JsonObject? root, string sectionName)
{
    root ??= new JsonObject();
    if (root[sectionName] is not JsonObject obj)
    {
        obj = new JsonObject();
        root[sectionName] = obj;
    }
    return obj;
}

static void UpdateConfig(string path, Action<JsonObject> mutator)
{
    try
    {
        JsonObject root;
        if (File.Exists(path))
        {
            var text = File.ReadAllText(path);
            root = JsonNode.Parse(text) as JsonObject ?? new JsonObject();
        }
        else
        {
            root = new JsonObject();
        }

        mutator(root);

        var options = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(path, root.ToJsonString(options), Encoding.UTF8);
    }
    catch (Exception ex)
    {
        PrintError($"Ошибка сохранения конфигурации: {ex.Message}");
    }
}

static string? FindRepoRoot(string startDir)
{
    var curr = new DirectoryInfo(startDir);
    while (curr != null)
    {
        if (File.Exists(Path.Combine(curr.FullName, "DocumentControlVerifier.slnx")) ||
            Directory.Exists(Path.Combine(curr.FullName, "src", "DocumentControl.Verifier")))
        {
            return curr.FullName;
        }
        curr = curr.Parent;
    }
    return null;
}

static bool TryResolveNodeDeployPaths(string candidateRoot, out string deployRoot, out string settingsFile)
{
    deployRoot = "";
    settingsFile = "";
    if (string.IsNullOrWhiteSpace(candidateRoot) || !Directory.Exists(candidateRoot))
        return false;

    string full = Path.GetFullPath(candidateRoot);
    bool isVerifierAppDir =
        File.Exists(Path.Combine(full, "DocumentControl.Verifier.dll")) ||
        File.Exists(Path.Combine(full, "DocumentControl.Verifier.exe")) ||
        File.Exists(Path.Combine(full, "DocumentControl.Verifier"));

    if (!isVerifierAppDir)
        return false;

    deployRoot = full;
    settingsFile = Path.Combine(full, "appsettings.json");
    return true;
}

static (string RootDir, string SettingsPath) ResolveVerifierConfiguratorLayout(string startBaseDir)
{
    // 1. Explicit deployed directory override from rev-dcs CLI
    string? envDeploy = Environment.GetEnvironmentVariable("DCS_NODE_DEPLOY_DIR");
    if (!string.IsNullOrWhiteSpace(envDeploy) &&
        TryResolveNodeDeployPaths(envDeploy, out string dRoot, out string dSettings))
    {
        return (dRoot, dSettings);
    }

    // 2. Running directly from published Configurator folder (<DeployRoot>/configurator or <DeployRoot>/Configurator)
    string trimmedBase = startBaseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    string? baseParent = Path.GetDirectoryName(trimmedBase);
    if (TryResolveNodeDeployPaths(trimmedBase, out dRoot, out dSettings))
        return (dRoot, dSettings);
    if (!string.IsNullOrEmpty(baseParent) &&
        TryResolveNodeDeployPaths(baseParent, out dRoot, out dSettings))
    {
        return (dRoot, dSettings);
    }

    // 3. Explicit repo root override or source repository layout
    string? envRepo = Environment.GetEnvironmentVariable("DCS_NODE_ROOT");
    string? foundRepo = (!string.IsNullOrWhiteSpace(envRepo) ? FindRepoRoot(envRepo) : null)
        ?? FindRepoRoot(startBaseDir)
        ?? FindRepoRoot(Directory.GetCurrentDirectory());

    if (!string.IsNullOrEmpty(foundRepo))
    {
        return (foundRepo, Path.Combine(foundRepo, "src", "DocumentControl.Verifier", "appsettings.json"));
    }

    // 4. Current directory or standard OS deployment paths (/opt/dcs-verifier, C:\DocControl\Verifier)
    string[] fallbackDeployDirs = OperatingSystem.IsWindows()
        ? [Directory.GetCurrentDirectory(), @"C:\DocControl\Verifier", @"C:\Program Files\DocControl\Verifier"]
        : [Directory.GetCurrentDirectory(), "/opt/dcs-verifier"];

    foreach (var candidate in fallbackDeployDirs)
    {
        if (TryResolveNodeDeployPaths(candidate, out dRoot, out dSettings))
            return (dRoot, dSettings);
    }

    string cwd = Directory.GetCurrentDirectory();
    string fallbackSettings = File.Exists(Path.Combine(cwd, "appsettings.json"))
        ? Path.Combine(cwd, "appsettings.json")
        : Path.Combine(cwd, "src", "DocumentControl.Verifier", "appsettings.json");
    return (cwd, fallbackSettings);
}

static string ResolveVerifierDbPath(string? configuredPath, string rootDir)
{
    string? envDb = Environment.GetEnvironmentVariable("Database__Path");
    if (!string.IsNullOrWhiteSpace(envDb))
        return Path.GetFullPath(envDb);

    string raw = string.IsNullOrWhiteSpace(configuredPath) ? "data/public_registry.db" : configuredPath.Trim();

    if (OperatingSystem.IsLinux() &&
        string.IsNullOrEmpty(FindRepoRoot(rootDir)) &&
        Directory.Exists("/var/lib/dcs-verifier") &&
        (raw == "data/public_registry.db" || raw.Contains('\\') || raw.StartsWith("C:", StringComparison.OrdinalIgnoreCase)))
    {
        return "/var/lib/dcs-verifier/public_registry.db";
    }

    string normalized = raw.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
    return Path.IsPathRooted(normalized)
        ? Path.GetFullPath(normalized)
        : Path.GetFullPath(Path.Combine(rootDir, normalized));
}

static string? FindNginxExecutable()
{
    string exeName = OperatingSystem.IsWindows() ? "nginx.exe" : "nginx";

    // 1. Check system PATH
    var pathEnv = Environment.GetEnvironmentVariable("PATH");
    if (!string.IsNullOrEmpty(pathEnv))
    {
        var dirs = pathEnv.Split(Path.PathSeparator);
        foreach (var dir in dirs)
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
    }

    // 2. Common Windows paths
    if (OperatingSystem.IsWindows())
    {
        var nginxEnv = Environment.GetEnvironmentVariable("NGINX")?.Trim('"', '\'');
        if (!string.IsNullOrEmpty(nginxEnv) && File.Exists(nginxEnv))
            return nginxEnv;

        string[] candidates = {
            @"C:\nginx\nginx.exe",
            @"C:\tools\nginx\nginx.exe",
            @"C:\Program Files\nginx\nginx.exe"
        };
        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        try
        {
            string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (Directory.Exists(downloads))
            {
                var found = Directory.EnumerateFiles(downloads, "nginx.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrEmpty(found)) return found;
            }
        }
        catch { }
    }
    else
    {
        string[] candidates = {
            "/usr/sbin/nginx",
            "/usr/bin/nginx",
            "/usr/local/bin/nginx"
        };
        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }
    }

    return null;
}

static void PrintSuccess(string message)
{
    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"\n[OK] {message}");
    Console.ResetColor();
}

static void PrintError(string message)
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.WriteLine($"\n[-] {message}");
    Console.ResetColor();
}

static void Pause()
{
    Console.ForegroundColor = ConsoleColor.DarkGray;
    Console.WriteLine("\nНажмите Enter для продолжения...");
    Console.ResetColor();
    Console.ReadLine();
}
