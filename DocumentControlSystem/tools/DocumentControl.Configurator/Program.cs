using DocumentControl.Application.Common;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.Persistence;
using DocumentControl.Infrastructure.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Org.BouncyCastle.Crypto.Parameters;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }
try { Console.Title = "DocumentControl System — Консольный конфигуратор"; } catch { }

string baseDir = AppDomain.CurrentDomain.BaseDirectory;
var (repoRoot, webSettingsPath, workerSettingsPath) = ResolveMasterConfiguratorLayout(baseDir);

while (true)
{
    try { Console.Clear(); } catch { }
    PrintHeader();
    Console.WriteLine($"[Корень проекта]: {repoRoot}");
    Console.WriteLine($"[Web конфиг]    : {(File.Exists(webSettingsPath) ? "найден" : "ОТСУТСТВУЕТ")}");
    Console.WriteLine($"[Worker конфиг] : {(File.Exists(workerSettingsPath) ? "найден" : "ОТСУТСТВУЕТ")}");
    Console.WriteLine();
    Console.ForegroundColor = ConsoleColor.White;
    Console.WriteLine("  1. 📊 Просмотр текущей конфигурации");
    Console.WriteLine("  2. 🌐 Сеть и веб-панель (Urls, AllowedHosts)");
    Console.WriteLine("  3. 📂 Хранилище, папки и безопасность (WatchPath, OutputRoot, AllowedRoots, тест)");
    Console.WriteLine("  4. 🖨️ Обработка документов, печать и лимиты (Лимиты размера, QR-штамп)");
    Console.WriteLine("  5. 🗄️ База данных и обслуживание (SQLite, WAL, проверка, TTL)");
    Console.WriteLine("  6. 📝 Системные настройки (Логи, время / часовой пояс, аудит, сброс)");
    Console.WriteLine("  7. 🖥️ Управление узлами верификатора (nodes.json)");
    Console.WriteLine("  8. 💾 Резервное копирование и восстановление (БД, конфиги, мастер-ключ)");
    Console.WriteLine("  9. 👥 Управление пользователями ЦУ и аварийный сброс пароля Администратора");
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
            ShowConfig(webSettingsPath, workerSettingsPath);
            break;
        case "2":
            MenuNetwork(webSettingsPath, repoRoot);
            break;
        case "3":
            MenuStorageAndSecurity(webSettingsPath, workerSettingsPath);
            break;
        case "4":
            MenuProcessingAndStamp(webSettingsPath, workerSettingsPath);
            break;
        case "5":
            MenuDatabase(webSettingsPath, workerSettingsPath, repoRoot);
            break;
        case "6":
            MenuSystem(webSettingsPath, workerSettingsPath);
            break;
        case "7":
            MenuVerifierNodes(repoRoot, webSettingsPath, workerSettingsPath);
            break;
        case "8":
            MenuBackupAndRestore(repoRoot, webSettingsPath, workerSettingsPath);
            break;
        case "9":
            MenuUsersAndRbac(repoRoot, webSettingsPath, workerSettingsPath);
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
    Console.WriteLine("       DOCUMENT CONTROL SYSTEM — КОНСОЛЬНЫЙ КОНФИГУРАТОР       ");
    Console.WriteLine("              Диагностика, безопасность и настройка            ");
    Console.WriteLine("===============================================================");
    Console.ResetColor();
}

// ══════════════════════════════════════════════════════════════════════
// 1. ПРОСМОТР ТЕКУЩЕЙ КОНФИГУРАЦИИ
// ══════════════════════════════════════════════════════════════════════
static void ShowConfig(string webPath, string workerPath)
{
    try { Console.Clear(); } catch { }
    PrintHeader();

    string path = File.Exists(webPath) ? webPath : workerPath;
    if (!File.Exists(path))
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"Файл конфигурации не найден: {webPath}");
        Console.ResetColor();
        Pause();
        return;
    }

    try
    {
        var doc = JsonNode.Parse(File.ReadAllText(path));
        if (doc == null) return;

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("─── Белый список путей (AllowedRoots) ───");
        Console.ResetColor();
        var roots = doc["Security"]?["AllowedRoots"]?.AsArray();
        if (roots != null && roots.Count > 0)
        {
            foreach (var r in roots)
                Console.WriteLine($"  • {r}");
        }
        else
        {
            Console.WriteLine("  (Белый список пуст)");
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n─── Хранилище документации (Storage & Monitor) ───");
        Console.ResetColor();
        string srcRoot = doc["Storage"]?["SourceRoot"]?.ToString() ?? doc["FileMonitor"]?["WatchPath"]?.ToString() ?? "(не задан)";
        string outRoot = doc["Storage"]?["OutputRoot"]?.ToString() ?? "";
        Console.WriteLine($"  Папка Источник (SourceRoot): {srcRoot}");
        Console.WriteLine($"  Папка Выход    (OutputRoot): {(string.IsNullOrWhiteSpace(outRoot) ? "(не задан, локально в _output каждого комплекта)" : outRoot)}");
        Console.WriteLine($"  WatchPath : {doc["FileMonitor"]?["WatchPath"] ?? "(не задан)"}");
        Console.WriteLine($"  BufferSize: {doc["FileMonitor"]?["BufferSize"] ?? "100"}");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n─── Обработка документов и лимиты (Worker) ───");
        Console.ResetColor();
        string maxPkg = doc["Worker"]?["MaxPackageSizeMb"]?.ToString() ?? "100";
        string maxVer = doc["Worker"]?["MaxVersionSizeMb"]?.ToString() ?? "100";
        string errorTtl = doc["Worker"]?["ErrorTtlHours"]?.ToString() ?? "24";
        Console.WriteLine($"  Макс. размер комплекта : {(maxPkg == "0" ? "без ограничений" : $"{maxPkg} МБ")}");
        Console.WriteLine($"  Макс. размер версии   : {(maxVer == "0" ? "без ограничений" : $"{maxVer} МБ")}");
        Console.WriteLine($"  Время жизни ошибок TTL: {errorTtl} ч.");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n─── Веб-панель (Kestrel / Сеть и TLS) ───");
        Console.ResetColor();
        string currentUrls = doc["Urls"]?.ToString() ?? "http://localhost:5000 (по умолчанию)";
        string allowedHosts = doc["AllowedHosts"]?.ToString() ?? "*";
        bool tlsEnabled = doc["Tls"]?["Enabled"]?.GetValue<bool>() == true
            || currentUrls.Contains("https://", StringComparison.OrdinalIgnoreCase);
        string tlsAlg = doc["Tls"]?["KeyAlgorithm"]?.ToString() ?? "RSA / ECDSA";
        Console.WriteLine($"  Слушаемые адреса (Urls) : {currentUrls}");
        Console.WriteLine($"  Разрешенные хосты (AllowedHosts): {allowedHosts}");
        Console.WriteLine($"  Шифрование TLS / HTTPS  : {(tlsEnabled ? $"ВКЛЮЧЕНО ({tlsAlg})" : "ВЫКЛЮЧЕНО (HTTP)")}");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n─── Параметры печати QR-кода (StampOptions) ───");
        Console.ResetColor();
        var stamp = doc["StampOptions"];
        if (stamp != null)
        {
            var maxSz = stamp["MaxQrSizeMm"]?.ToString() ?? stamp["QrSizeMm"]?.ToString() ?? "20";
            var minSz = stamp["MinQrSizeMm"]?.ToString() ?? "14";
            var tPages = stamp["TargetPages"]?.ToString() ?? "All";
            var pRange = stamp["PageRange"]?.ToString() ?? "1-All";
            var bType = stamp["BadgeType"]?.ToString() ?? "None";

            Console.WriteLine($"  Режим позиционирования : {stamp["PositioningMode"] ?? "SmartDetect"}");
            Console.WriteLine($"  Центр. плашка (бейдж)  : {bType} (Текст: '{stamp["BadgeText"] ?? "DCS"}')");
            Console.WriteLine($"  Размер QR-кода         : {maxSz} мм (адаптивный мин: {minSz} мм)");
            Console.WriteLine($"  ECC уровень            : {stamp["EccLevel"] ?? "H"}");
            Console.WriteLine($"  Страницы нанесения     : {tPages}{(tPages == "Range" ? $" ({pRange})" : "")}");
            Console.WriteLine($"  URL верификации        : {(string.IsNullOrWhiteSpace(stamp["VerificationBaseUrl"]?.ToString()) ? "не задан (только номер версии)" : stamp["VerificationBaseUrl"])}");
            Console.WriteLine($"  Смещение (X, Y)        : {stamp["OffsetXMm"] ?? 0} мм, {stamp["OffsetYMm"] ?? 0} мм");
            Console.WriteLine($"  Ручные A4 (X, Y)       : {stamp["ManualA4X"] ?? 518.5} pt, {stamp["ManualA4Y"] ?? 133.0} pt");
        }
        else
        {
            Console.WriteLine("  (Секция StampOptions не найдена в конфиге, используются ГОСТ по умолчанию)");
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n─── База данных ───");
        Console.ResetColor();
        string? rawDbPath = doc["Database"]?["Path"]?.ToString();
        string resolvedDbPath = AppPathResolver.ResolveDatabasePath(rawDbPath);
        Console.WriteLine($"  Path: {rawDbPath ?? "data/document_control.db"} ({resolvedDbPath})");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n─── Уровень логирования и время (Logging & Time) ───");
        Console.ResetColor();
        string currentLogLevel = doc["Logging"]?["LogLevel"]?["Default"]?.ToString() ?? "Information";
        string timeMode = doc["Time"]?["Mode"]?.ToString() ?? "System";
        string timeZoneId = doc["Time"]?["TimeZoneId"]?.ToString() ?? "";
        int manualOff = int.TryParse(doc["Time"]?["ManualOffsetMinutes"]?.ToString(), out var mo) ? mo : 0;
        var previewOpts = new DocumentControl.Application.Options.TimeDisplayOptions
        {
            Mode = timeMode,
            TimeZoneId = timeZoneId,
            ManualOffsetMinutes = manualOff
        };
        var (nowDisp, nowOff) = DisplayTimeHelper.ConvertFromUtc(DateTime.UtcNow, previewOpts);
        Console.WriteLine($"  LogLevel:Default: {currentLogLevel}");
        Console.WriteLine($"  Режим времени   : {timeMode}{(timeMode.Equals("TimeZone", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(timeZoneId) ? $" ({timeZoneId})" : "")} — сейчас: {nowDisp:dd.MM.yyyy HH:mm:ss} ({DisplayTimeHelper.FormatUtcOffset(nowOff)})");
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
// 2. СЕТЬ И ВЕБ-ПАНЕЛЬ
// ══════════════════════════════════════════════════════════════════════
static void MenuNetwork(string webPath, string repoRoot)
{
    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("          СЕТЬ, ИНТЕРФЕЙСЫ И TLS/HTTPS ВЕБ-ПАНЕЛИ              ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        string currentUrls = "http://localhost:5000";
        string currentAllowedHosts = "*";
        bool isTlsEnabled = false;
        string tlsCertPath = "(не настроен)";
        string tlsKeyAlg = "не задан";

        if (File.Exists(webPath))
        {
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(webPath));
                currentUrls = doc?["Urls"]?.ToString() ?? currentUrls;
                currentAllowedHosts = doc?["AllowedHosts"]?.ToString() ?? currentAllowedHosts;
                isTlsEnabled = doc?["Tls"]?["Enabled"]?.GetValue<bool>() == true
                    || doc?["Kestrel"]?["Certificates"]?["Default"] != null
                    || currentUrls.Contains("https://", StringComparison.OrdinalIgnoreCase);
                tlsCertPath = doc?["Tls"]?["CertPath"]?.ToString()
                    ?? doc?["Kestrel"]?["Certificates"]?["Default"]?["Path"]?.ToString()
                    ?? tlsCertPath;
                tlsKeyAlg = doc?["Tls"]?["KeyAlgorithm"]?.ToString() ?? "X.509 TLS";
            }
            catch { }
        }

        string activeScheme = isTlsEnabled ? "https" : "http";
        int defaultSchemePort = isTlsEnabled ? 5001 : 5000;

        var activeIps = GetActiveIpAddresses();
        bool isCurrentIpInvalid = false;
        if (currentUrls.Contains("://") && !currentUrls.Contains("localhost") && !currentUrls.Contains("*") && !currentUrls.Contains("0.0.0.0"))
        {
            foreach (var part in currentUrls.Split(';', ','))
            {
                if (Uri.TryCreate(part.Trim().Replace("://*:", "://0.0.0.0:"), UriKind.Absolute, out var u) &&
                    System.Net.IPAddress.TryParse(u.Host, out var parsedIp) &&
                    !System.Net.IPAddress.IsLoopback(parsedIp))
                {
                    if (!activeIps.Any(a => a.Ip.Equals(parsedIp.ToString())))
                    {
                        isCurrentIpInvalid = true;
                        break;
                    }
                }
            }
        }

        Console.WriteLine($"  Слушаемые адреса (Urls)         : {currentUrls}");
        Console.WriteLine($"  Разрешенные хосты (AllowedHosts): {currentAllowedHosts}");
        Console.ForegroundColor = isTlsEnabled ? ConsoleColor.Green : ConsoleColor.DarkGray;
        Console.WriteLine($"  Статус TLS / HTTPS              : {(isTlsEnabled ? $"ВКЛЮЧЕН ({tlsKeyAlg}, сертификат: {tlsCertPath})" : "ВЫКЛЮЧЕН (обычный HTTP)")}");
        Console.ResetColor();

        if (isCurrentIpInvalid)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("  ⚠️  ВНИМАНИЕ: Настроенный IP-адрес сейчас не закреплен ни за одним сетевым адаптером этого ПК!");
            Console.ResetColor();
        }
        CheckMasterPortConflictInMenu(currentUrls);
        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine("  [Обнаруженные активные IPv4-интерфейсы этого компьютера]:");
        if (activeIps.Count == 0)
        {
            Console.WriteLine("    (внешние активные интерфейсы не найдены)");
        }
        else
        {
            foreach (var (name, ip) in activeIps)
            {
                Console.WriteLine($"    • {ip,-16} ({name})");
            }
        }
        Console.ResetColor();
        Console.WriteLine();
        Console.WriteLine($"  1. Локально (только этот ПК)         : {activeScheme}://localhost:{defaultSchemePort} (внешний доступ закрыт)");
        Console.WriteLine($"  2. Все сетевые интерфейсы            : {activeScheme}://*:{defaultSchemePort} (все IP + localhost)");
        Console.WriteLine($"  3. Выбрать конкретный интерфейс ПК   : ТОЛЬКО выбранный IP адаптера (localhost слушать НЕ будет)");
        Console.WriteLine($"  4. Доменный адрес                    : привязка домена к выбранному интерфейсу (без лишнего localhost)");
        Console.WriteLine($"  5. Произвольный адрес прослушивания  : ручной ввод Urls с автонастройкой AllowedHosts");
        Console.WriteLine($"  6. Настроить доверенные хосты        : ручной ввод AllowedHosts");
        Console.WriteLine($"  7. 🔐 Настроить TLS / HTTPS          : генерация сертификата (256-бит ECDSA / RSA-4096 + 256-бит ключ PFX)");
        Console.WriteLine($"  8. 🔓 Отключить TLS / HTTPS          : переключить панель на HTTP");
        Console.WriteLine("  0. Назад в главное меню");
        Console.WriteLine();
        Console.Write("Выберите действие [0-8]: ");

        var choice = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(choice) || choice == "0") return;

        switch (choice)
        {
            case "1":
                Console.Write($"Укажите порт [по умолчанию {defaultSchemePort}]: ");
                var locPortIn = Console.ReadLine()?.Trim();
                int locPort = int.TryParse(locPortIn, out var lp) && lp > 0 && lp <= 65535 ? lp : defaultSchemePort;
                ApplyWebAddress(webPath, $"{activeScheme}://localhost:{locPort}", "localhost;127.0.0.1");
                break;

            case "2":
                Console.Write($"Укажите порт [по умолчанию {defaultSchemePort}]: ");
                var portInput = Console.ReadLine()?.Trim();
                int port = int.TryParse(portInput, out var p) && p > 0 && p <= 65535 ? p : defaultSchemePort;
                ApplyWebAddress(webPath, $"{activeScheme}://*:{port}", "*");
                break;

            case "3":
                if (activeIps.Count == 0)
                {
                    Console.WriteLine("Активные сетевые адаптеры с IPv4 не обнаружены.");
                    Pause();
                    break;
                }
                Console.WriteLine("\nВыберите сетевой интерфейс (сокет Kestrel будет привязан ТОЛЬКО к нему, localhost слушать не будет):");
                for (int i = 0; i < activeIps.Count; i++)
                {
                    Console.WriteLine($"  {i + 1}. {activeIps[i].Ip,-16} ({activeIps[i].AdapterName})");
                }
                Console.Write($"Введите номер [1-{activeIps.Count}]: ");
                var ipChoiceStr = Console.ReadLine()?.Trim();
                if (int.TryParse(ipChoiceStr, out int ipIdx) && ipIdx >= 1 && ipIdx <= activeIps.Count)
                {
                    var selectedIp = activeIps[ipIdx - 1].Ip;
                    Console.Write($"Укажите порт [по умолчанию {defaultSchemePort}]: ");
                    var pIn = Console.ReadLine()?.Trim();
                    int selPort = int.TryParse(pIn, out var sp) && sp > 0 && sp <= 65535 ? sp : defaultSchemePort;

                    Console.Write("Разрешить также обращение по доменному имени на этот IP? (оставьте пустым, если только по IP): ");
                    var optDomain = Console.ReadLine()?.Trim();
                    string allowed = string.IsNullOrWhiteSpace(optDomain)
                        ? selectedIp
                        : $"{selectedIp};{optDomain.Replace("http://", "").Replace("https://", "").TrimEnd('/')}";

                    ApplyWebAddress(webPath, $"{activeScheme}://{selectedIp}:{selPort}", allowed);
                }
                break;

            case "4":
                Console.Write("Введите доменное имя (например, verify.company.local): ");
                var domain = Console.ReadLine()?.Trim();
                if (string.IsNullOrWhiteSpace(domain)) break;

                domain = domain.Replace("http://", "", StringComparison.OrdinalIgnoreCase)
                               .Replace("https://", "", StringComparison.OrdinalIgnoreCase)
                               .TrimEnd('/');

                int stdPort = isTlsEnabled ? 443 : 80;
                Console.Write($"Укажите порт [по умолчанию {defaultSchemePort}, либо {stdPort} для стандартного {activeScheme.ToUpperInvariant()}]: ");
                var domPortInput = Console.ReadLine()?.Trim();
                int domPort = int.TryParse(domPortInput, out var dp) && dp > 0 && dp <= 65535 ? dp : defaultSchemePort;

                Console.WriteLine("\nК какому сетевому интерфейсу привязать сокет для этого домена?");
                Console.WriteLine("  0. Все интерфейсы (0.0.0.0) — фильтрация по заголовку Host (localhost будет отклоняться через AllowedHosts)");
                for (int i = 0; i < activeIps.Count; i++)
                {
                    Console.WriteLine($"  {i + 1}. Только {activeIps[i].Ip,-16} ({activeIps[i].AdapterName}) — порт на localhost (127.0.0.1) даже не открывается!");
                }
                Console.Write($"Ваш выбор [0-{activeIps.Count}, по умолчанию {(activeIps.Count > 0 ? "1" : "0")}]: ");
                var bindChoice = Console.ReadLine()?.Trim();
                int bindIdx = string.IsNullOrWhiteSpace(bindChoice)
                    ? (activeIps.Count > 0 ? 1 : 0)
                    : (int.TryParse(bindChoice, out var bi) && bi >= 0 && bi <= activeIps.Count ? bi : 0);

                string urls;
                string hosts;
                if (bindIdx >= 1 && bindIdx <= activeIps.Count)
                {
                    string bindIp = activeIps[bindIdx - 1].Ip;
                    urls = $"{activeScheme}://{bindIp}:{domPort}";
                    hosts = $"{domain};{bindIp}";
                }
                else
                {
                    urls = $"{activeScheme}://*:{domPort}";
                    hosts = domain;
                }

                ApplyWebAddress(webPath, urls, hosts);
                break;

            case "5":
                Console.WriteLine($"\nВведите URL или список через ';' (например: {activeScheme}://192.168.1.10:{defaultSchemePort}):");
                Console.Write("Urls: ");
                var custom = Console.ReadLine()?.Trim();
                if (!string.IsNullOrWhiteSpace(custom))
                {
                    string derivedHosts = DeriveAllowedHostsFromUrls(custom);
                    Console.Write($"Разрешенные хосты (AllowedHosts) [по умолчанию: {derivedHosts}]: ");
                    var customHosts = Console.ReadLine()?.Trim();
                    ApplyWebAddress(webPath, custom, string.IsNullOrWhiteSpace(customHosts) ? derivedHosts : customHosts);
                }
                break;

            case "6":
                ConfigureAllowedHosts(webPath);
                break;

            case "7":
                GenerateSelfSignedKestrelCert(webPath, repoRoot);
                break;

            case "8":
                DisableKestrelHttps(webPath);
                break;

            default:
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("Неизвестный пункт меню.");
                Console.ResetColor();
                Thread.Sleep(800);
                break;
        }
    }
}

static string DeriveAllowedHostsFromUrls(string rawUrls)
{
    var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var part in rawUrls.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        if (part.Contains("://*") || part.Contains("://+") || part.Contains("://0.0.0.0") || part.Contains("://[::]"))
            return "*";
        if (Uri.TryCreate(part, UriKind.Absolute, out var u) && !string.IsNullOrWhiteSpace(u.Host))
        {
            hosts.Add(u.Host);
            if (u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                hosts.Add("127.0.0.1");
        }
    }
    return hosts.Count > 0 ? string.Join(";", hosts) : "*";
}

static void ApplyWebAddress(string webPath, string urls, string allowedHosts)
{
    UpdateConfig(webPath, node =>
    {
        node["Urls"] = urls;
        node["AllowedHosts"] = allowedHosts;
    });

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"\n[OK] Сетевой адрес веб-панели сохранен в appsettings.json:");
    Console.WriteLine($"     Urls        : {urls}");
    Console.WriteLine($"     AllowedHosts: {allowedHosts}");
    Console.ResetColor();

    CheckMasterPortConflictInMenu(urls);

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine("\n[!] Для применения изменений перезапустите веб-панель.");
    Console.ResetColor();
    Pause();
}

static void GenerateSelfSignedKestrelCert(string webPath, string repoRoot)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── Генерация криптостойкого TLS/SSL-сертификата для веб-панели (Kestrel) ───");
    Console.ResetColor();

    var activeIps = GetActiveIpAddresses();
    string currentHost = activeIps.Count > 0 ? activeIps[0].Ip : "localhost";
    int currentPort = 5001;
    string currentAllowed = "*";

    try
    {
        if (File.Exists(webPath))
        {
            var doc = JsonNode.Parse(File.ReadAllText(webPath));
            currentAllowed = doc?["AllowedHosts"]?.ToString() ?? "*";
            string uStr = doc?["Urls"]?.ToString() ?? "";
            var firstUrl = uStr.Split(';', ',').FirstOrDefault();
            if (Uri.TryCreate(firstUrl?.Replace("://*:", "://0.0.0.0:"), UriKind.Absolute, out var uri))
            {
                if (uri.Host != "*" && uri.Host != "0.0.0.0")
                    currentHost = uri.Host;
                if (uri.Port > 0)
                    currentPort = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? uri.Port : (uri.Port == 80 ? 443 : uri.Port);
            }
        }
    }
    catch { }

    Console.WriteLine("Выберите криптографический алгоритм ключа сертификата:");
    Console.WriteLine("  1. ECDSA P-256 (256 бит, NIST secp256r1 + SHA-256, TLS 1.3 AES-256-GCM) [По умолчанию — современный стандарт 256 бит]");
    Console.WriteLine("  2. ECDSA P-384 (384 бит, NIST secp384r1 + SHA-384, повышенная стойкость 384 бит)");
    Console.WriteLine("  3. RSA-4096    (4096 бит + SHA-384, классическая криптостойкость >128 бит, макс. совместимость)");
    Console.Write("Ваш выбор [1-3, по умолчанию 1]: ");
    var algChoice = Console.ReadLine()?.Trim();

    Console.Write($"\nВведите основной домен или IP веб-панели (CN сертификата) [по умолчанию: {currentHost}]: ");
    var hostInput = Console.ReadLine()?.Trim();
    string primaryHost = string.IsNullOrWhiteSpace(hostInput) ? currentHost : hostInput
        .Replace("http://", "", StringComparison.OrdinalIgnoreCase)
        .Replace("https://", "", StringComparison.OrdinalIgnoreCase)
        .TrimEnd('/');

    Console.WriteLine("\nВыберите режим сетевой привязки HTTPS:");
    Console.WriteLine($"  1. Только выбранный адрес/интерфейс ({primaryHost}) — БЕЗ прослушивания лишнего localhost");
    Console.WriteLine("  2. Все сетевые интерфейсы (0.0.0.0 / *)");
    Console.WriteLine("  3. Только локальный компьютер (localhost / 127.0.0.1)");
    Console.Write("Ваш выбор [1-3, по умолчанию 1]: ");
    var bindMode = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(bindMode)) bindMode = "1";

    Console.Write($"Введите порт HTTPS для веб-панели (1-65535) [по умолчанию: {currentPort}]: ");
    var portInput = Console.ReadLine()?.Trim();
    int httpsPort = int.TryParse(portInput, out var p) && p > 0 && p <= 65535 ? p : currentPort;

    Console.Write("Срок действия сертификата в годах [по умолчанию: 5]: ");
    var yearsInput = Console.ReadLine()?.Trim();
    int years = int.TryParse(yearsInput, out var y) && y > 0 && y <= 30 ? y : 5;

    try
    {
        // На Linux-сервере сертификат кладём в каталог данных службы (/var/lib/doccontrol/data/certs),
        // доступный пользователю doccontrol внутри песочницы systemd (ProtectHome=true, ProtectSystem=strict).
        bool linuxServiceLayout = OperatingSystem.IsLinux() && Directory.Exists("/var/lib/doccontrol");
        var certsDir = linuxServiceLayout
            ? "/var/lib/doccontrol/data/certs"
            : Path.Combine(repoRoot, "data", "certs");
        Directory.CreateDirectory(certsDir);

        string pfxPath = Path.Combine(certsDir, "dcs_panel.pfx");
        string crtPath = Path.Combine(certsDir, "dcs_panel.crt");

        var sanBuilder = new SubjectAlternativeNameBuilder();
        var dnsList = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost", Environment.MachineName };
        if (System.Net.IPAddress.TryParse(primaryHost, out var primaryIp))
        {
            sanBuilder.AddIpAddress(primaryIp);
        }
        else
        {
            dnsList.Add(primaryHost);
        }

        foreach (var dns in dnsList)
        {
            if (!System.Net.IPAddress.TryParse(dns, out _))
                sanBuilder.AddDnsName(dns);
        }

        sanBuilder.AddIpAddress(System.Net.IPAddress.Loopback);
        sanBuilder.AddIpAddress(System.Net.IPAddress.IPv6Loopback);

        foreach (var (_, ipStr) in activeIps)
        {
            if (System.Net.IPAddress.TryParse(ipStr, out var ip) && !ip.Equals(primaryIp))
                sanBuilder.AddIpAddress(ip);
        }

        var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        var notAfter = notBefore.AddYears(years);
        string algDescription;
        X509Certificate2 cert;

        if (algChoice == "3")
        {
            algDescription = "RSA-4096 / SHA-384 (ключ 4096 бит, TLS AES-256-GCM)";
            using var rsa = RSA.Create(4096);
            var req = new CertificateRequest($"CN={primaryHost}", rsa, HashAlgorithmName.SHA384, RSASignaturePadding.Pkcs1);
            AddStandardTlsExtensions(req, sanBuilder, isEcdsa: false);
            cert = req.CreateSelfSigned(notBefore, notAfter);
        }
        else if (algChoice == "2")
        {
            algDescription = "ECDSA P-384 / SHA-384 (ключ 384 бит, TLS AES-256-GCM)";
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            var req = new CertificateRequest($"CN={primaryHost}", ecdsa, HashAlgorithmName.SHA384);
            AddStandardTlsExtensions(req, sanBuilder, isEcdsa: true);
            cert = req.CreateSelfSigned(notBefore, notAfter);
        }
        else
        {
            algDescription = "ECDSA P-256 / SHA-256 (ключ 256 бит, TLS AES-256-GCM)";
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest($"CN={primaryHost}", ecdsa, HashAlgorithmName.SHA256);
            AddStandardTlsExtensions(req, sanBuilder, isEcdsa: true);
            cert = req.CreateSelfSigned(notBefore, notAfter);
        }

        using (cert)
        {
            // 256-битный криптографический ключ защиты контейнера PKCS#12 (32 байта = 256 бит энтропии)
            string pfxPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            byte[] pfxBytes = cert.Export(X509ContentType.Pfx, pfxPassword);
            File.WriteAllBytes(pfxPath, pfxBytes);

            string crtPem = cert.ExportCertificatePem();
            File.WriteAllText(crtPath, crtPem, new UTF8Encoding(false));

            KeyPermissionValidator.SetSecureFilePermissions(pfxPath);
            if (linuxServiceLayout)
            {
                // Конфигуратор запускается от root — отдаём файлы сервисному пользователю, иначе служба не прочитает PFX (chmod 600)
                TryChownToServiceUser(certsDir);
                TryChownToServiceUser(pfxPath);
                TryChownToServiceUser(crtPath);
            }
            string newUrls;
            string newAllowedHosts;

            if (bindMode == "2")
            {
                newUrls = $"https://*:{httpsPort}";
                newAllowedHosts = "*";
            }
            else if (bindMode == "3" || primaryHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) || primaryHost == "127.0.0.1")
            {
                newUrls = $"https://localhost:{httpsPort}";
                newAllowedHosts = "localhost;127.0.0.1";
            }
            else
            {
                // Если задан конкретный IP или домен — привязываем ТОЛЬКО к нему (без дублирования localhost!)
                if (System.Net.IPAddress.TryParse(primaryHost, out _))
                {
                    newUrls = $"https://{primaryHost}:{httpsPort}";
                    newAllowedHosts = primaryHost;
                }
                else
                {
                    // Если задано доменное имя и есть активный IP адаптера — предлагаем привязать к IP адаптера
                    string bindTarget = activeIps.Count == 1 ? activeIps[0].Ip : primaryHost;
                    if (activeIps.Count > 1)
                    {
                        Console.WriteLine($"\nВыберите IP-интерфейс, на котором будет слушать домен '{primaryHost}':");
                        Console.WriteLine("  0. Все интерфейсы (0.0.0.0)");
                        for (int i = 0; i < activeIps.Count; i++)
                            Console.WriteLine($"  {i + 1}. {activeIps[i].Ip,-16} ({activeIps[i].AdapterName})");
                        Console.Write($"Ваш выбор [0-{activeIps.Count}, по умолчанию 1]: ");
                        var ipPick = Console.ReadLine()?.Trim();
                        int idx = string.IsNullOrWhiteSpace(ipPick) ? 1 : (int.TryParse(ipPick, out var parsedIdx) ? parsedIdx : 0);
                        bindTarget = (idx >= 1 && idx <= activeIps.Count) ? activeIps[idx - 1].Ip : "*";
                    }

                    newUrls = $"https://{bindTarget}:{httpsPort}";
                    newAllowedHosts = bindTarget == "*" ? primaryHost : $"{primaryHost};{bindTarget}";
                }
            }

            string relPfxPath = linuxServiceLayout ? pfxPath : "data/certs/dcs_panel.pfx";

            UpdateConfig(webPath, doc =>
            {
                doc["Urls"] = newUrls;
                doc["AllowedHosts"] = newAllowedHosts;

                // Удаляем устаревшую секцию Kestrel:Certificates, которая вызывала падение при несовпадении рабочей папки
                if (doc is JsonObject rootObj && rootObj["Kestrel"] is JsonObject kestrel)
                {
                    kestrel.Remove("Certificates");
                    if (kestrel.Count == 0)
                        rootObj.Remove("Kestrel");
                }

                doc["Tls"] = new JsonObject
                {
                    ["Enabled"] = true,
                    ["CertPath"] = relPfxPath,
                    ["CertPassword"] = pfxPassword,
                    ["KeyAlgorithm"] = algDescription
                };
            });

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("\n[OK] Криптостойкий TLS/SSL-сертификат успешно сгенерирован и подключен!");
            Console.ResetColor();
            Console.WriteLine($"  Алгоритм ключа : {algDescription}");
            Console.WriteLine($"  Ключ PFX (256b): {pfxPassword[..16]}...{pfxPassword[^16..]} (256 бит / 32 байта, сохранен в appsettings.json)");
            Console.WriteLine($"  PFX контейнер  : {pfxPath}");
            Console.WriteLine($"  Публичный CRT  : {crtPath}");
            Console.WriteLine($"  URL веб-панели : {newUrls}");
            Console.WriteLine($"  AllowedHosts   : {newAllowedHosts}");

            Console.Write("\nУстановить сертификат в системное хранилище доверенных корневых ЦС на этом компьютере (чтобы браузер не выдавал предупреждение)? (y/n) [y]: ");
            var trustAns = Console.ReadLine()?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(trustAns) || trustAns == "y" || trustAns == "д" || trustAns == "yes")
            {
                TryInstallCertToCurrentUserRoot(crtPath);
            }

            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("\n─── Как добавить сертификат в доверенные на других клиентских ПК (Windows / Linux) ───");
            Console.ResetColor();
            Console.WriteLine($"  • Windows (CMD/PowerShell от Администратора): certutil -addstore -f \"ROOT\" \"{crtPath}\"");
            Console.WriteLine($"  • Linux (Ubuntu/Debian/Astra)               : sudo cp \"{crtPath.Replace('\\', '/')}\" /usr/local/share/ca-certificates/dcs_panel.crt && sudo update-ca-certificates");
            Console.WriteLine($"  • Linux (RHEL/Alma/ALT/RED OS)              : sudo cp \"{crtPath.Replace('\\', '/')}\" /etc/pki/ca-trust/source/anchors/dcs_panel.crt && sudo update-ca-trust");
            Console.WriteLine("\n[!] Перезапустите веб-панель для применения изменений.");
            Pause();
        }
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[ОШИБКА] Не удалось сгенерировать сертификат: {ex.Message}");
        Console.ResetColor();
        Pause();
    }
}

static void AddStandardTlsExtensions(CertificateRequest req, SubjectAlternativeNameBuilder sanBuilder, bool isEcdsa)
{
    req.CertificateExtensions.Add(sanBuilder.Build());
    req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
    req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
        new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false)); // Server Authentication

    var keyUsage = isEcdsa
        ? X509KeyUsageFlags.DigitalSignature
        : (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment);
    req.CertificateExtensions.Add(new X509KeyUsageExtension(keyUsage, true));
    req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
}

static void TryInstallCertToCurrentUserRoot(string crtPath)
{
    try
    {
        using var publicCert = new X509Certificate2(crtPath);
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(publicCert);
        store.Close();

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("  [OK] Сертификат успешно добавлен в Доверенные корневые центры сертификации (CurrentUser\\Root)!");
        Console.ResetColor();
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"  [!] Не удалось автоматически импортировать в хранилище ОС: {ex.Message}");
        Console.WriteLine("      Вы можете импортировать файл dcs_panel.crt вручную двойным кликом или через certutil / update-ca-certificates.");
        Console.ResetColor();
    }
}

static void DisableKestrelHttps(string webPath)
{
    Console.Write("\nОтключить HTTPS и перевести текущие адреса на обычный HTTP? (y/n) [n]: ");
    var ans = Console.ReadLine()?.Trim().ToLowerInvariant();
    if (ans != "y" && ans != "д" && ans != "yes") return;

    string newUrls = "http://localhost:5000";
    UpdateConfig(webPath, node =>
    {
        if (node is JsonObject obj)
        {
            string existingUrls = obj["Urls"]?.ToString() ?? "http://localhost:5000";
            newUrls = existingUrls
                .Replace("https://", "http://", StringComparison.OrdinalIgnoreCase)
                .Replace(":5001", ":5000", StringComparison.OrdinalIgnoreCase)
                .Replace(":443", ":80", StringComparison.OrdinalIgnoreCase);
            obj["Urls"] = newUrls;

            obj.Remove("Tls");
            if (obj["Kestrel"] is JsonObject kestrel)
            {
                kestrel.Remove("Certificates");
                if (kestrel.Count == 0)
                    obj.Remove("Kestrel");
            }
        }
    });

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"[OK] HTTPS отключен. Панель переведена на: {newUrls}");
    Console.WriteLine("[!] Перезапустите веб-панель для применения изменений.");
    Console.ResetColor();
    Pause();
}

static void CheckMasterPortConflictInMenu(string rawUrls)
{
    try
    {
        var activeListeners = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
        var checkedPorts = new HashSet<int>();
        foreach (var part in rawUrls.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string norm = part.Split(' ')[0].Replace("://*:", "://0.0.0.0:").Replace("://+:", "://0.0.0.0:");
            if (!Uri.TryCreate(norm, UriKind.Absolute, out var u)) continue;
            int port = u.Port > 0 ? u.Port : (u.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80);
            if (!checkedPorts.Add(port)) continue;

            var endpoints = activeListeners.Where(ep => ep.Port == port).Select(ep => $"{ep.Address}:{ep.Port}").Distinct().ToList();
            if (endpoints.Count > 0)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"  ⚠️  ПРЕДУПРЕЖДЕНИЕ: На порту {port} уже слушает сервис ({string.Join(", ", endpoints)})!");
                Console.WriteLine($"      Если на этом же ПК запущен Nginx на порту {port}, ЦУ (127.0.0.1:{port}) перехватит локальный трафик");
                Console.WriteLine($"      у Nginx (0.0.0.0:{port}). Для одновременной работы на одном ПК используйте разные порты (напр. 5237 и 80).");
                Console.ResetColor();
            }
        }
    }
    catch { }
}

static void ConfigureAllowedHosts(string webPath)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── Настройка доверенных хостов (AllowedHosts) ───");
    Console.ResetColor();

    string current = "*";
    if (File.Exists(webPath))
    {
        try
        {
            var doc = JsonNode.Parse(File.ReadAllText(webPath));
            current = doc?["AllowedHosts"]?.ToString() ?? "*";
        }
        catch { }
    }

    Console.WriteLine($"  Текущее значение: {current}");
    Console.WriteLine("  Примеры:");
    Console.WriteLine("    *                                         — разрешить любые хосты (по умолчанию)");
    Console.WriteLine("    localhost;127.0.0.1                       — только локальные подключения");
    Console.WriteLine("    doccontrol.corp.local;localhost;127.0.0.1 — домен + локально");
    Console.WriteLine();
    Console.Write("Введите новое значение AllowedHosts (или Enter для отмены): ");
    var input = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(input)) return;

    UpdateConfig(webPath, node =>
    {
        node["AllowedHosts"] = input;
    });

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"\n[OK] AllowedHosts успешно обновлен: {input}");
    Console.WriteLine("     Для применения изменений перезапустите веб-панель.");
    Console.ResetColor();
    Pause();
}

// ══════════════════════════════════════════════════════════════════════
// 3. ХРАНИЛИЩЕ, ПАПКИ И БЕЗОПАСНОСТЬ
// ══════════════════════════════════════════════════════════════════════
static void MenuStorageAndSecurity(string webPath, string workerPath)
{
    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("         ХРАНИЛИЩЕ, ПАПКИ И БЕЗОПАСНОСТЬ ПУТЕЙ                 ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        string watchPath = "(не задан)";
        string outRoot = "(не задан, локально в _output)";
        int allowedRootsCount = 0;

        string p = File.Exists(webPath) ? webPath : workerPath;
        if (File.Exists(p))
        {
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(p));
                watchPath = doc?["FileMonitor"]?["WatchPath"]?.ToString() ?? doc?["Storage"]?["SourceRoot"]?.ToString() ?? watchPath;
                string o = doc?["Storage"]?["OutputRoot"]?.ToString() ?? "";
                if (!string.IsNullOrWhiteSpace(o)) outRoot = o;
                allowedRootsCount = doc?["Security"]?["AllowedRoots"]?.AsArray()?.Count ?? 0;
            }
            catch { }
        }

        Console.WriteLine($"  Папка Источник (WatchPath / SourceRoot): {watchPath}");
        Console.WriteLine($"  Папка Выход    (Storage:OutputRoot)    : {outRoot}");
        Console.WriteLine($"  Белый список безопасности (AllowedRoots): {allowedRootsCount} путей");
        Console.WriteLine();
        if (OperatingSystem.IsLinux())
        {
            Console.WriteLine("  1. Добавить / настроить WatchPath (Источник: локально или SMB-шара)");
            Console.WriteLine("  2. Добавить / настроить OutputDir (Выход: локально или SMB-шара)");
        }
        else
        {
            Console.WriteLine("  1. Добавить / настроить WatchPath (Источник)");
            Console.WriteLine("  2. Добавить / настроить OutputDir (Выход)");
        }
        Console.WriteLine("  3. Добавить путь в белый список безопасности (Security:AllowedRoots)");
        Console.WriteLine("  4. Удалить путь из белого списка безопасности");
        Console.WriteLine("  5. Проверить доступность директории (SMB / тест прав на запись)");
        if (OperatingSystem.IsLinux())
            Console.WriteLine("  6. Удалить / отмонтировать SMB-шару (ОС, /etc/fstab, .cred и конфиг)");
        Console.WriteLine("  0. Назад в главное меню");
        Console.WriteLine();
        Console.Write(OperatingSystem.IsLinux() ? "Выберите действие [0-6]: " : "Выберите действие [0-5]: ");

        var choice = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(choice) || choice == "0") return;

        switch (choice)
        {
            case "1":
                SetWatchPath(webPath, workerPath);
                Pause();
                break;
            case "2":
                SetOutputRoot(webPath, workerPath);
                Pause();
                break;
            case "3":
                AddAllowedRoot(webPath, workerPath);
                Pause();
                break;
            case "4":
                RemoveAllowedRoot(webPath, workerPath);
                Pause();
                break;
            case "5":
                TestPathPermissions();
                Pause();
                break;
            case "6" when OperatingSystem.IsLinux():
                ManageMountedLinuxShares(webPath, workerPath);
                break;
            default:
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("Неизвестный пункт меню.");
                Console.ResetColor();
                Thread.Sleep(800);
                break;
        }
    }
}

static void AddAllowedRoot(string webPath, string workerPath)
{
    string example = OperatingSystem.IsWindows()
        ? @"Y:\ или \\SERVER\share"
        : "/srv/doccontrol/output";
    Console.Write($"\nВведите абсолютный путь для добавления в белый список (например, {example}; 0 или Enter — отмена): ");
    var input = Console.ReadLine()?.Trim().Trim('"', '\'');
    if (string.IsNullOrWhiteSpace(input) || input == "0")
    {
        Console.WriteLine("Отменено.");
        return;
    }

    if (!Path.IsPathRooted(input))
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Некорректный путь '{input}'. Укажите абсолютный путь (например, {example}).");
        Console.ResetColor();
        return;
    }

    if (OperatingSystem.IsLinux() &&
        (input.StartsWith("/root", StringComparison.Ordinal) || input.StartsWith("/home", StringComparison.Ordinal)))
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("[!] ВНИМАНИЕ: Службы systemd работают с ProtectHome=true — каталоги /root и /home для них полностью скрыты.");
        Console.WriteLine("    Рекомендуется монтировать сетевые папки внутрь /srv/doccontrol/ (например, /srv/doccontrol/output).");
        Console.ResetColor();
    }

    if (!Directory.Exists(input))
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.Write($"[!] Каталог '{input}' сейчас не существует на диске. Всё равно добавить в белый список? (y/n) [n]: ");
        Console.ResetColor();
        var confirm = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (confirm != "y" && confirm != "д" && confirm != "yes")
        {
            Console.WriteLine("Отменено.");
            return;
        }
    }

    void AddTo(string path) => UpdateConfig(path, doc =>
    {
        if (doc["Security"] == null)
            doc["Security"] = new JsonObject();

        if (doc["Security"]!["AllowedRoots"] is not JsonArray roots)
        {
            roots = new JsonArray();
            doc["Security"]!["AllowedRoots"] = roots;
        }

        if (!roots.Any(r => string.Equals(r?.ToString(), input, StringComparison.OrdinalIgnoreCase)))
        {
            roots.Add(JsonValue.Create(input));
        }
    });

    AddTo(webPath);
    AddTo(workerPath);

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"[OK] Путь '{input}' добавлен в белый список.");
    Console.ResetColor();
}

static void RemoveAllowedRoot(string webPath, string workerPath)
{
    var existing = new List<string>();
    try
    {
        string cfg = File.Exists(webPath) ? webPath : workerPath;
        if (File.Exists(cfg))
        {
            var doc = JsonNode.Parse(File.ReadAllText(cfg));
            var arr = doc?["Security"]?["AllowedRoots"]?.AsArray();
            if (arr != null)
            {
                foreach (var item in arr)
                {
                    var s = item?.ToString();
                    if (!string.IsNullOrWhiteSpace(s)) existing.Add(s);
                }
            }
        }
    }
    catch { }

    if (existing.Count == 0)
    {
        Console.WriteLine("\nБелый список пуст.");
        return;
    }

    Console.WriteLine("\nТекущий белый список путей:");
    for (int i = 0; i < existing.Count; i++)
        Console.WriteLine($"  {i + 1}. {existing[i]}");

    Console.Write("\nВведите номер (1-" + existing.Count + ") или точный путь для удаления [0 или Enter — отмена]: ");
    var input = Console.ReadLine()?.Trim().Trim('"', '\'');
    if (string.IsNullOrWhiteSpace(input) || input == "0")
    {
        Console.WriteLine("Отменено.");
        return;
    }

    string targetToRemove = input;
    if (int.TryParse(input, out int idx) && idx >= 1 && idx <= existing.Count)
    {
        targetToRemove = existing[idx - 1];
    }

    void RemoveFrom(string path) => UpdateConfig(path, doc =>
    {
        var roots = doc["Security"]?["AllowedRoots"]?.AsArray();
        if (roots != null)
        {
            for (int i = roots.Count - 1; i >= 0; i--)
            {
                if (string.Equals(roots[i]?.ToString(), targetToRemove, StringComparison.OrdinalIgnoreCase))
                {
                    roots.RemoveAt(i);
                }
            }
        }
    });

    RemoveFrom(webPath);
    RemoveFrom(workerPath);

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"[OK] Путь '{targetToRemove}' удален из белого списка.");
    Console.ResetColor();
}

static void SetWatchPath(string webPath, string workerPath)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── Добавление / настройка WatchPath (Папка Источника) ───");
    Console.ResetColor();

    string? selectedPath = null;

    if (OperatingSystem.IsLinux())
    {
        Console.WriteLine("  1. Локальная папка на сервере (по умолчанию /srv/doccontrol/source)");
        Console.WriteLine("  2. Сетевая SMB/Windows-шара (автомонтирование в /srv/doccontrol/source + /etc/fstab)");
        Console.WriteLine("  0. Отмена");
        Console.Write("\nВыберите вариант [0-2]: ");
        var mode = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(mode) || mode == "0")
        {
            Console.WriteLine("Отменено.");
            return;
        }

        if (mode == "2")
        {
            selectedPath = MountLinuxSmbShareWizard("source", requireWriteTest: false);
            if (string.IsNullOrWhiteSpace(selectedPath))
                return;
        }
        else if (mode == "1")
        {
            Console.Write("\nВведите абсолютный путь папки источника [/srv/doccontrol/source; 0 — отмена]: ");
            var raw = Console.ReadLine()?.Trim().Trim('"', '\'');
            if (raw == "0") { Console.WriteLine("Отменено."); return; }
            selectedPath = string.IsNullOrWhiteSpace(raw) ? "/srv/doccontrol/source" : raw;
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("Неизвестный выбор.");
            Console.ResetColor();
            return;
        }
    }
    else
    {
        Console.Write("\nВведите локальный или сетевой UNC-путь источника (например, Y:\\Source или \\\\SERVER\\Source; 0 или Enter — отмена): ");
        var raw = Console.ReadLine()?.Trim().Trim('"', '\'');
        if (string.IsNullOrWhiteSpace(raw) || raw == "0")
        {
            Console.WriteLine("Отменено.");
            return;
        }
        selectedPath = raw;
    }

    if (!Path.IsPathRooted(selectedPath))
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Некорректный путь '{selectedPath}'. Укажите абсолютный путь.");
        Console.ResetColor();
        return;
    }

    if (OperatingSystem.IsLinux())
    {
        WarnIfLinuxSandboxBlocked(selectedPath);
        EnsureLocalLinuxFolderReady(selectedPath);
        TestDirectoryAccessAsServiceUser(selectedPath, testWrite: false);
    }
    else if (!Directory.Exists(selectedPath))
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"[!] Директория '{selectedPath}' сейчас недоступна (путь всё равно будет сохранён).");
        Console.ResetColor();
    }

    Console.Write("\nДобавить путь в белый список безопасности (Security:AllowedRoots)? (y/n) [y]: ");
    var allowAns = Console.ReadLine()?.Trim().ToLowerInvariant();
    if (string.IsNullOrEmpty(allowAns) || allowAns == "y" || allowAns == "д" || allowAns == "yes")
    {
        AddAllowedRootDirect(webPath, selectedPath);
        AddAllowedRootDirect(workerPath, selectedPath);
    }

    void SetIn(string path) => UpdateConfig(path, doc =>
    {
        if (doc["FileMonitor"] == null)
            doc["FileMonitor"] = new JsonObject();

        doc["FileMonitor"]!["WatchPath"] = selectedPath;

        if (doc["Storage"] == null)
            doc["Storage"] = new JsonObject();
        doc["Storage"]!["SourceRoot"] = selectedPath;
    });

    SetIn(webPath);
    SetIn(workerPath);

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"\n[OK] WatchPath / SourceRoot сохранён в Web и Worker: {selectedPath}");
    Console.ResetColor();

    PromptLinuxServiceRestartIfApplicable();
}

static void SetOutputRoot(string webPath, string workerPath)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── Добавление / настройка OutputDir (Целевая папка Выхода) ───");
    Console.ResetColor();
    Console.WriteLine("Папка выхода предназначена для готовых комплектов и версий со штампами.");
    Console.WriteLine("Иерархия каталогов из Источника автоматически проецируется в Выход.");
    Console.WriteLine();

    string? input = null;

    if (OperatingSystem.IsLinux())
    {
        Console.WriteLine("  1. Локальная папка на сервере (по умолчанию /srv/doccontrol/output)");
        Console.WriteLine("  2. Сетевая SMB/Windows-шара (автомонтирование в /srv/doccontrol/output + /etc/fstab)");
        Console.WriteLine("  3. Сбросить в локальный режим (папка '_output' внутри каждого комплекта)");
        Console.WriteLine("  0. Отмена");
        Console.Write("\nВыберите вариант [0-3]: ");
        var mode = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(mode) || mode == "0")
        {
            Console.WriteLine("Отменено.");
            return;
        }

        if (mode == "3")
        {
            Console.WriteLine("\nСброс к локальному режиму (_output)...");
            UpdateOutputRoot(webPath, "");
            UpdateOutputRoot(workerPath, "");
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("[OK] Папка выхода сброшена. Режим по умолчанию: сохранение в '_output' комплекта.");
            Console.ResetColor();
            PromptLinuxServiceRestartIfApplicable();
            return;
        }

        if (mode == "2")
        {
            input = MountLinuxSmbShareWizard("output", requireWriteTest: true);
            if (string.IsNullOrWhiteSpace(input))
                return;
        }
        else if (mode == "1")
        {
            Console.Write("\nВведите абсолютный путь папки выхода [/srv/doccontrol/output; 0 — отмена]: ");
            var raw = Console.ReadLine()?.Trim().Trim('"', '\'');
            if (raw == "0") { Console.WriteLine("Отменено."); return; }
            input = string.IsNullOrWhiteSpace(raw) ? "/srv/doccontrol/output" : raw;
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("Неизвестный выбор.");
            Console.ResetColor();
            return;
        }
    }
    else
    {
        Console.WriteLine("Оставьте ввод ПУСТЫМ, чтобы сбросить в локальный режим (папка '_output' внутри каждого комплекта).");
        Console.Write("Введите локальный или сетевой UNC-путь OutputDir (0 — отмена): ");
        var raw = Console.ReadLine()?.Trim().Trim('"', '\'');
        if (raw == "0")
        {
            Console.WriteLine("Отменено.");
            return;
        }
        if (string.IsNullOrWhiteSpace(raw))
        {
            Console.WriteLine("\nСброс к локальному режиму (_output)...");
            UpdateOutputRoot(webPath, "");
            UpdateOutputRoot(workerPath, "");
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("[OK] Папка выхода сброшена. Режим по умолчанию: сохранение в '_output' комплекта.");
            Console.ResetColor();
            return;
        }
        input = raw;
    }

    if (!Path.IsPathRooted(input))
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Некорректный путь '{input}'. Укажите абсолютный путь.");
        Console.ResetColor();
        return;
    }

    if (OperatingSystem.IsLinux())
    {
        WarnIfLinuxSandboxBlocked(input);
        EnsureLocalLinuxFolderReady(input);
        TestDirectoryAccessAsServiceUser(input, testWrite: true);
    }
    else
    {
        Console.WriteLine($"\n[1/3] Проверка существования директории '{input}'...");
        bool exists = false;
        try { exists = Directory.Exists(input); }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[!] Предупреждение: сетевой путь сейчас недоступен ({ex.Message}).");
            Console.ResetColor();
        }

        if (exists)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("[+] Директория существует и доступна на чтение.");
            Console.ResetColor();

            Console.Write("[2/3] Выполнить тест прав на запись в целевую папку? (y/n) [y]: ");
            var ans = Console.ReadLine()?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(ans) || ans == "y" || ans == "д")
            {
                string testFile = Path.Combine(input, $".test_output_write_{Guid.NewGuid():N}.tmp");
                try
                {
                    File.WriteAllText(testFile, "dcs_test");
                    File.Delete(testFile);
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine("[+] Тест записи и удаления тестового файла пройден успешно. Права подтверждены!");
                    Console.ResetColor();
                }
                catch (Exception ex)
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine($"[-] Ошибка проверки прав на запись: {ex.Message}");
                    Console.WriteLine("    Внимание: Воркер не сможет сохранять готовые файлы без прав на запись.");
                    Console.ResetColor();
                }
            }
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[!] Директория не найдена или сетевой узел временно недоступен.");
            Console.WriteLine("    Путь всё равно может быть сохранён в конфигурацию (система перейдёт в режим автоповтора подключения).");
            Console.ResetColor();
        }
    }

    Console.Write("\nДобавить путь в белый список безопасности (Security:AllowedRoots), если его там нет? (y/n) [y]: ");
    var allowAns = Console.ReadLine()?.Trim().ToLowerInvariant();
    if (string.IsNullOrEmpty(allowAns) || allowAns == "y" || allowAns == "д" || allowAns == "yes")
    {
        AddAllowedRootDirect(webPath, input);
        AddAllowedRootDirect(workerPath, input);
    }

    UpdateOutputRoot(webPath, input);
    UpdateOutputRoot(workerPath, input);

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"\n[OK] Папка выхода (OutputDir) успешно сохранена в Web и Worker: {input}");
    Console.ResetColor();

    PromptLinuxServiceRestartIfApplicable();
}

static void TestPathPermissions()
{
    Console.Write("\nВведите проверяемый локальный или сетевой путь [0 или Enter — отмена]: ");
    var path = Console.ReadLine()?.Trim().Trim('"', '\'');
    if (string.IsNullOrWhiteSpace(path) || path == "0") return;

    if (OperatingSystem.IsLinux())
    {
        WarnIfLinuxSandboxBlocked(path);
        TestDirectoryAccessAsServiceUser(path, testWrite: true);
        return;
    }

    Console.WriteLine($"\n[1/3] Проверка существования директории...");
    if (!Directory.Exists(path))
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Директория '{path}' недоступна или не существует.");
        Console.ResetColor();
        return;
    }
    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"[+] Директория доступна на чтение.");
    Console.ResetColor();

    Console.WriteLine($"[2/3] Тестирование прав на запись тестового файла...");
    string testFile = Path.Combine(path, $".test_write_{Guid.NewGuid():N}.tmp");
    try
    {
        File.WriteAllText(testFile, "probe");
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[+] Успешная запись тестового файла.");
        Console.ResetColor();

        Console.WriteLine($"[3/3] Очистка тестового файла...");
        File.Delete(testFile);
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[+] Тестовый файл удален. Права полного доступа подтверждены!");
        Console.ResetColor();
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Ошибка доступа на запись: {ex.Message}");
        Console.ResetColor();
    }
}

static void WarnIfLinuxSandboxBlocked(string path)
{
    if (!OperatingSystem.IsLinux()) return;

    if (path.StartsWith("/root", StringComparison.Ordinal) || path.StartsWith("/home", StringComparison.Ordinal))
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("\n[!] КРИТИЧНО ДЛЯ LINUX SYSTEMD:");
        Console.WriteLine("    Службы dcs-web и dcs-worker работают с ProtectHome=true — каталоги /root и /home для них ПОЛНОСТЬЮ СКРЫТЫ.");
        Console.WriteLine("    Используйте каталог внутри /srv/doccontrol/ (например, /srv/doccontrol/source или /srv/doccontrol/output).");
        Console.ResetColor();
    }
    else if (!path.StartsWith("/srv/doccontrol", StringComparison.Ordinal) &&
             !path.StartsWith("/var/lib/doccontrol", StringComparison.Ordinal))
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("\n[!] ВНИМАНИЕ: Службы systemd работают с ProtectSystem=strict.");
        Console.WriteLine("    Запись по умолчанию разрешена в /srv/doccontrol. Если каталог вне /srv/doccontrol,");
        Console.WriteLine("    добавьте его в ReadWritePaths в unit-файлах dcs-web.service и dcs-worker.service.");
        Console.ResetColor();
    }
}

static void EnsureLocalLinuxFolderReady(string path)
{
    if (!OperatingSystem.IsLinux()) return;
    if (Directory.Exists(path)) return;

    Console.Write($"\nКаталог '{path}' не существует. Создать его и выдать права пользователю doccontrol? (y/n) [y]: ");
    var ans = Console.ReadLine()?.Trim().ToLowerInvariant();
    if (string.IsNullOrEmpty(ans) || ans == "y" || ans == "д" || ans == "yes")
    {
        try
        {
            Directory.CreateDirectory(path);
            TryChownToServiceUser(path);
            RunProcessCapture("chmod", ["0770", path]);
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"[+] Каталог '{path}' создан (владелец doccontrol:doccontrol, права 0770).");
            Console.ResetColor();
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Не удалось создать каталог '{path}': {ex.Message}");
            Console.ResetColor();
        }
    }
}

static void TestDirectoryAccessAsServiceUser(string path, bool testWrite)
{
    bool hasServiceUser = OperatingSystem.IsLinux() &&
                          RunProcessCapture("id", ["-u", "doccontrol"]).ExitCode == 0 &&
                          RunProcessCapture("id", ["-u"]).StdOut.Trim() == "0";

    string who = hasServiceUser ? "пользователя службы doccontrol" : "текущего пользователя";
    Console.WriteLine($"\nПроверка доступа к '{path}' от имени {who}...");

    if (hasServiceUser)
    {
        var readRes = RunProcessCapture("runuser", ["-u", "doccontrol", "--", "test", "-r", path]);
        var execRes = RunProcessCapture("runuser", ["-u", "doccontrol", "--", "test", "-x", path]);
        if (readRes.ExitCode != 0 || execRes.ExitCode != 0)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Пользователь doccontrol НЕ может читать '{path}'. Проверьте владельца (chown) или опции монтирования (uid=doccontrol,gid=doccontrol).");
            Console.ResetColor();
            return;
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[+] Чтение '{path}' от имени doccontrol: OK.");
        Console.ResetColor();

        if (testWrite)
        {
            string probe = Path.Combine(path, $".dcs_probe_{Guid.NewGuid():N}.tmp");
            var touchRes = RunProcessCapture("runuser", ["-u", "doccontrol", "--", "touch", probe]);
            if (touchRes.ExitCode == 0)
            {
                RunProcessCapture("runuser", ["-u", "doccontrol", "--", "rm", "-f", probe]);
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"[+] Запись и удаление в '{path}' от имени doccontrol: OK.");
                Console.ResetColor();
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[-] Нет прав на запись в '{path}' от имени doccontrol: {touchRes.StdErr.Trim()}");
                Console.ResetColor();
            }
        }
        return;
    }

    if (!Directory.Exists(path))
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Каталог '{path}' недоступен или не существует.");
        Console.ResetColor();
        return;
    }

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"[+] Каталог '{path}' доступен на чтение.");
    Console.ResetColor();

    if (testWrite)
    {
        string probe = Path.Combine(path, $".dcs_probe_{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"[+] Запись и удаление тестового файла: OK.");
            Console.ResetColor();
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Ошибка записи: {ex.Message}");
            Console.ResetColor();
        }
    }
}

static string? MountLinuxSmbShareWizard(string role, bool requireWriteTest)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine($"\n─── Мастер подключения SMB/Windows-шары ({(role == "source" ? "Источник / WatchPath" : "Выход / OutputDir")}) ───");
    Console.ResetColor();

    var uidRes = RunProcessCapture("id", ["-u"]);
    if (uidRes.ExitCode != 0 || uidRes.StdOut.Trim() != "0")
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[-] Для монтирования SMB-шары и записи в /etc/fstab требуются права root.");
        Console.WriteLine("    Перезапустите конфигуратор командой: sudo rev-dcs master conf");
        Console.ResetColor();
        return null;
    }

    bool hasCifs = File.Exists("/sbin/mount.cifs") || File.Exists("/usr/sbin/mount.cifs");
    if (!hasCifs)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.Write("[!] Пакет cifs-utils (mount.cifs) не установлен. Установить автоматически сейчас? (y/n) [y]: ");
        Console.ResetColor();
        var inst = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(inst) || inst == "y" || inst == "д" || inst == "yes")
        {
            Console.WriteLine("Установка cifs-utils...");
            int rc = -1;
            if (File.Exists("/usr/bin/apt-get"))
            {
                RunProcessCapture("apt-get", ["update", "-qq"]);
                rc = RunProcessCapture("apt-get", ["install", "-y", "-qq", "cifs-utils"]).ExitCode;
            }
            else if (File.Exists("/usr/bin/dnf"))
            {
                rc = RunProcessCapture("dnf", ["install", "-y", "cifs-utils"]).ExitCode;
            }
            else if (File.Exists("/usr/bin/yum"))
            {
                rc = RunProcessCapture("yum", ["install", "-y", "cifs-utils"]).ExitCode;
            }

            if (rc != 0 || (!File.Exists("/sbin/mount.cifs") && !File.Exists("/usr/sbin/mount.cifs")))
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("[-] Не удалось установить cifs-utils автоматически. Установите вручную: sudo apt-get install -y cifs-utils");
                Console.ResetColor();
                return null;
            }
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("[+] cifs-utils успешно установлен.");
            Console.ResetColor();
        }
        else
        {
            return null;
        }
    }

    Console.Write("\nАдрес SMB-шары (например, //192.168.20.10/outputdcs или \\\\SERVER\\share; 0 — отмена): ");
    var rawShare = Console.ReadLine()?.Trim().Trim('"', '\'');
    if (string.IsNullOrWhiteSpace(rawShare) || rawShare == "0")
    {
        Console.WriteLine("Отменено.");
        return null;
    }

    string normalizedShare = rawShare.Replace('\\', '/').TrimEnd('/');
    if (!normalizedShare.StartsWith("//", StringComparison.Ordinal))
        normalizedShare = "//" + normalizedShare.TrimStart('/');

    if (normalizedShare.Split('/', StringSplitOptions.RemoveEmptyEntries).Length < 2)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Некорректный адрес шары '{rawShare}'. Формат: //IP_ИЛИ_ИМЯ_СЕРВЕРА/ИМЯ_ШАРЫ");
        Console.ResetColor();
        return null;
    }

    string defaultMount = $"/srv/doccontrol/{role}";
    Console.Write($"Локальная точка монтирования [{defaultMount}; 0 — отмена]: ");
    var rawMount = Console.ReadLine()?.Trim().Trim('"', '\'');
    if (rawMount == "0") { Console.WriteLine("Отменено."); return null; }
    string mountPoint = string.IsNullOrWhiteSpace(rawMount) ? defaultMount : rawMount.TrimEnd('/');
    if (!Path.IsPathRooted(mountPoint))
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Точка монтирования должна быть абсолютным путём (например, {defaultMount}).");
        Console.ResetColor();
        return null;
    }

    WarnIfLinuxSandboxBlocked(mountPoint);

    Console.Write("Логин SMB (оставьте пустым для гостевого доступа): ");
    var smbUser = Console.ReadLine()?.Trim() ?? "";
    string smbPass = "";
    string smbDomain = "";
    if (!string.IsNullOrEmpty(smbUser))
    {
        Console.Write("Пароль SMB: ");
        smbPass = ReadSecretLine();
        Console.Write("Домен / рабочая группа (необязательно, Enter — пропустить): ");
        smbDomain = Console.ReadLine()?.Trim() ?? "";
    }

    try
    {
        Directory.CreateDirectory(mountPoint);
        TryChownToServiceUser(mountPoint);

        var optList = new List<string>();
        if (!string.IsNullOrEmpty(smbUser))
        {
            Directory.CreateDirectory("/etc/doccontrol");
            string credFile = $"/etc/doccontrol/smb-{role}.cred";
            var credSb = new StringBuilder();
            credSb.Append("username=").Append(smbUser).Append('\n');
            credSb.Append("password=").Append(smbPass).Append('\n');
            if (!string.IsNullOrWhiteSpace(smbDomain))
                credSb.Append("domain=").Append(smbDomain).Append('\n');

            File.WriteAllText(credFile, credSb.ToString(), new UTF8Encoding(false));
            RunProcessCapture("chown", ["root:root", credFile]);
            RunProcessCapture("chmod", ["0600", credFile]);
            optList.Add($"credentials={credFile}");
        }
        else
        {
            optList.Add("guest");
        }

        var dcsUid = RunProcessCapture("id", ["-u", "doccontrol"]);
        var dcsGid = RunProcessCapture("id", ["-g", "doccontrol"]);
        if (dcsUid.ExitCode == 0 && dcsGid.ExitCode == 0)
        {
            optList.Add($"uid={dcsUid.StdOut.Trim()}");
            optList.Add($"gid={dcsGid.StdOut.Trim()}");
        }

        optList.Add("dir_mode=0770");
        optList.Add("file_mode=0660");
        optList.Add("iocharset=utf8");
        optList.Add("_netdev");
        optList.Add("nofail");
        optList.Add("x-systemd.automount");

        string escapedShare = normalizedShare.Replace(" ", "\\040");
        string escapedMount = mountPoint.Replace(" ", "\\040");
        string fstabLine = $"{escapedShare} {escapedMount} cifs {string.Join(",", optList)} 0 0";

        string fstabPath = "/etc/fstab";
        var fstabLines = File.Exists(fstabPath)
            ? File.ReadAllLines(fstabPath).ToList()
            : new List<string>();

        fstabLines.RemoveAll(line =>
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                return false;
            var cols = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return cols.Length >= 2 && string.Equals(cols[1], escapedMount, StringComparison.Ordinal);
        });
        fstabLines.Add(fstabLine);
        File.WriteAllText(fstabPath, string.Join("\n", fstabLines) + "\n", new UTF8Encoding(false));

        StopAndUnmountLinuxMount(mountPoint);
        RunProcessCapture("systemctl", ["daemon-reload"]);

        Console.WriteLine($"\nМонтирование {normalizedShare} -> {mountPoint}...");
        var mountRes = RunProcessCapture("mount", [mountPoint]);
        if (mountRes.ExitCode != 0)
        {
            var directOpts = string.Join(",", optList.Where(o => o != "x-systemd.automount" && o != "_netdev" && o != "nofail"));
            mountRes = RunProcessCapture("mount", ["-t", "cifs", normalizedShare, mountPoint, "-o", directOpts]);
        }

        if (mountRes.ExitCode != 0)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Ошибка монтирования SMB-шары: {mountRes.StdErr.Trim()}");
            Console.WriteLine("    Проверьте доступность сервера, имя шары, логин/пароль и наличие SMB-протокола (SMB2/SMB3).");
            Console.ResetColor();
            return null;
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[OK] Шара {normalizedShare} смонтирована в {mountPoint} и прописана в /etc/fstab!");
        Console.ResetColor();

        TestDirectoryAccessAsServiceUser(mountPoint, testWrite: requireWriteTest);
        return mountPoint;
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Ошибка настройки SMB-шары: {ex.Message}");
        Console.ResetColor();
        return null;
    }
}

static void StopAndUnmountLinuxMount(string mountPoint)
{
    if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(mountPoint))
        return;

    string norm = mountPoint.TrimEnd('/');
    if (string.IsNullOrEmpty(norm))
        return;

    // 1. Останавливаем сгенерированные systemd юниты (.automount и .mount),
    // иначе при первом же обращении к папке systemd-automount заново примонтирует старую шару.
    var esc = RunProcessCapture("systemd-escape", ["--path", norm]);
    if (esc.ExitCode == 0 && !string.IsNullOrWhiteSpace(esc.StdOut))
    {
        string unitBase = esc.StdOut.Trim();
        RunProcessCapture("systemctl", ["stop", $"{unitBase}.automount", $"{unitBase}.mount"]);
    }

    // 2. Штатное размонтирование (с fallback на lazy umount -l, если файловый дескриптор ещё занят)
    var um = RunProcessCapture("umount", [norm]);
    if (um.ExitCode != 0)
    {
        RunProcessCapture("umount", ["-l", norm]);
    }
}

static void ManageMountedLinuxShares(string webPath, string workerPath)
{
    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("      УПРАВЛЕНИЕ И УДАЛЕНИЕ ПРИМОНТИРОВАННЫХ SMB-ШАР (LINUX)   ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        var uidRes = RunProcessCapture("id", ["-u"]);
        if (uidRes.ExitCode != 0 || uidRes.StdOut.Trim() != "0")
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("[-] Для отмонтирования и удаления шар из /etc/fstab требуются права root.");
            Console.WriteLine("    Запустите конфигуратор командой: sudo rev-dcs master conf");
            Console.ResetColor();
            Pause();
            return;
        }

        // Читаем текущие пути из конфига, чтобы подсветить роль шары
        string cfgWatch = "";
        string cfgOut = "";
        try
        {
            string cfgFile = File.Exists(webPath) ? webPath : workerPath;
            if (File.Exists(cfgFile))
            {
                var doc = JsonNode.Parse(File.ReadAllText(cfgFile));
                cfgWatch = (doc?["FileMonitor"]?["WatchPath"]?.ToString() ?? doc?["Storage"]?["SourceRoot"]?.ToString() ?? "").TrimEnd('/');
                cfgOut = (doc?["Storage"]?["OutputRoot"]?.ToString() ?? "").TrimEnd('/');
            }
        }
        catch { }

        // Собираем все CIFS/SMB/NFS записи из /etc/fstab и /proc/mounts
        var entries = new Dictionary<string, (string Share, string MountPoint, string FsType, string? CredFile, bool InFstab, bool IsMounted)>(StringComparer.Ordinal);

        if (File.Exists("/etc/fstab"))
        {
            foreach (var rawLine in File.ReadAllLines("/etc/fstab"))
            {
                var trimmed = rawLine.Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;
                var cols = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (cols.Length < 4) continue;
                string fs = cols[2];
                if (!fs.Equals("cifs", StringComparison.OrdinalIgnoreCase) &&
                    !fs.Equals("smb3", StringComparison.OrdinalIgnoreCase) &&
                    !fs.StartsWith("nfs", StringComparison.OrdinalIgnoreCase))
                    continue;

                string share = cols[0].Replace("\\040", " ");
                string mnt = cols[1].Replace("\\040", " ").TrimEnd('/');
                string? cred = null;
                foreach (var opt in cols[3].Split(','))
                {
                    if (opt.StartsWith("credentials=", StringComparison.Ordinal))
                    {
                        cred = opt["credentials=".Length..].Trim();
                        break;
                    }
                }
                entries[mnt] = (share, mnt, fs, cred, true, false);
            }
        }

        if (File.Exists("/proc/mounts"))
        {
            foreach (var rawLine in File.ReadAllLines("/proc/mounts"))
            {
                var cols = rawLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (cols.Length < 3) continue;
                string fs = cols[2];
                if (!fs.Equals("cifs", StringComparison.OrdinalIgnoreCase) &&
                    !fs.Equals("smb3", StringComparison.OrdinalIgnoreCase) &&
                    !fs.StartsWith("nfs", StringComparison.OrdinalIgnoreCase))
                    continue;

                string share = cols[0].Replace("\\040", " ");
                string mnt = cols[1].Replace("\\040", " ").TrimEnd('/');
                if (entries.TryGetValue(mnt, out var ex))
                    entries[mnt] = (ex.Share, mnt, ex.FsType, ex.CredFile, ex.InFstab, true);
                else
                    entries[mnt] = (share, mnt, fs, null, false, true);
            }
        }

        var list = entries.Values.OrderBy(e => e.MountPoint, StringComparer.Ordinal).ToList();
        if (list.Count == 0)
        {
            Console.WriteLine("  Примонтированных SMB/CIFS/NFS шар не обнаружено (ни в /etc/fstab, ни в /proc/mounts).");
            Console.WriteLine();
            Pause();
            return;
        }

        Console.WriteLine("Обнаруженные сетевые диски / шары:\n");
        for (int i = 0; i < list.Count; i++)
        {
            var e = list[i];
            var tags = new List<string>();
            if (e.IsMounted) tags.Add("СМОНТИРОВАНА");
            if (e.InFstab) tags.Add("fstab");
            if (!string.IsNullOrEmpty(cfgWatch) && string.Equals(cfgWatch, e.MountPoint, StringComparison.Ordinal)) tags.Add("WatchPath");
            if (!string.IsNullOrEmpty(cfgOut) && string.Equals(cfgOut, e.MountPoint, StringComparison.Ordinal)) tags.Add("OutputDir");

            Console.WriteLine($"  {i + 1}. {e.MountPoint}");
            Console.WriteLine($"     Шара: {e.Share} ({e.FsType}) [{string.Join(", ", tags)}]");
            if (!string.IsNullOrEmpty(e.CredFile))
                Console.WriteLine($"     Учётка: {e.CredFile}");
        }

        Console.WriteLine("\n  0. Назад");
        Console.Write($"\nВведите номер шары для отмонтирования и удаления [0-{list.Count}]: ");
        var pickRaw = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(pickRaw) || pickRaw == "0") return;

        if (!int.TryParse(pickRaw, out int pickIdx) || pickIdx < 1 || pickIdx > list.Count)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("Неверный номер.");
            Console.ResetColor();
            Thread.Sleep(700);
            continue;
        }

        var target = list[pickIdx - 1];
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.Write($"\nОтмонтировать '{target.MountPoint}' ({target.Share}) и удалить из ОС (/etc/fstab)? (y/n) [n]: ");
        Console.ResetColor();
        var confirm = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (confirm != "y" && confirm != "д" && confirm != "yes")
        {
            Console.WriteLine("Отменено.");
            Pause();
            continue;
        }

        try
        {
            // 1. Останавливаем systemd automount/mount и отмонтируем из ОС
            Console.WriteLine("\n[1/4] Остановка automount и отмонтирование из ОС...");
            StopAndUnmountLinuxMount(target.MountPoint);

            // 2. Удаляем запись из /etc/fstab
            Console.WriteLine("[2/4] Очистка /etc/fstab и обновление systemd...");
            string escapedMount = target.MountPoint.Replace(" ", "\\040");
            if (File.Exists("/etc/fstab"))
            {
                var lines = File.ReadAllLines("/etc/fstab").ToList();
                int removed = lines.RemoveAll(line =>
                {
                    var trimmed = line.Trim();
                    if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) return false;
                    var cols = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    return cols.Length >= 2 && string.Equals(cols[1].TrimEnd('/'), escapedMount, StringComparison.Ordinal);
                });
                if (removed > 0)
                {
                    File.WriteAllText("/etc/fstab", string.Join("\n", lines) + "\n", new UTF8Encoding(false));
                }
            }
            RunProcessCapture("systemctl", ["daemon-reload"]);

            // 3. Удаляем файл учётных данных /etc/doccontrol/smb-*.cred (только внутри /etc/doccontrol/)
            if (!string.IsNullOrEmpty(target.CredFile) &&
                target.CredFile.StartsWith("/etc/doccontrol/", StringComparison.Ordinal) &&
                File.Exists(target.CredFile))
            {
                try
                {
                    File.Delete(target.CredFile);
                    Console.WriteLine($"[3/4] Удалён файл учётных данных: {target.CredFile}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[!] Не удалось удалить {target.CredFile}: {ex.Message}");
                }
            }
            else
            {
                Console.WriteLine("[3/4] Файл учётных данных /etc/doccontrol/smb-*.cred не требуется удалять.");
            }

            // 4. Очистка ссылок на путь в конфиге ЦУ (WatchPath / SourceRoot / OutputRoot / AllowedRoots)
            Console.Write("[4/4] Также убрать путь из настроек ЦУ (WatchPath / OutputDir / AllowedRoots)? (y/n) [y]: ");
            var cleanCfg = Console.ReadLine()?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(cleanCfg) || cleanCfg == "y" || cleanCfg == "д" || cleanCfg == "yes")
            {
                foreach (string cfgPath in new[] { webPath, workerPath })
                {
                    UpdateConfig(cfgPath, doc =>
                    {
                        string? wp = doc["FileMonitor"]?["WatchPath"]?.ToString()?.TrimEnd('/');
                        if (string.Equals(wp, target.MountPoint, StringComparison.Ordinal))
                            doc["FileMonitor"]!["WatchPath"] = "";

                        string? sr = doc["Storage"]?["SourceRoot"]?.ToString()?.TrimEnd('/');
                        if (string.Equals(sr, target.MountPoint, StringComparison.Ordinal))
                            doc["Storage"]!["SourceRoot"] = "";

                        string? oroot = doc["Storage"]?["OutputRoot"]?.ToString()?.TrimEnd('/');
                        if (string.Equals(oroot, target.MountPoint, StringComparison.Ordinal))
                            doc["Storage"]!["OutputRoot"] = "";

                        var roots = doc["Security"]?["AllowedRoots"]?.AsArray();
                        if (roots != null)
                        {
                            for (int i = roots.Count - 1; i >= 0; i--)
                            {
                                if (string.Equals(roots[i]?.ToString()?.TrimEnd('/'), target.MountPoint, StringComparison.Ordinal))
                                    roots.RemoveAt(i);
                            }
                        }
                    });
                }
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("[OK] Путь очищен из Web и Worker конфигов.");
                Console.ResetColor();
            }

            // Безопасная проверка: удаляем саму папку точки монтирования только если она отмонтирована и пуста
            var mpCheck = RunProcessCapture("mountpoint", ["-q", target.MountPoint]);
            if (mpCheck.ExitCode != 0 && Directory.Exists(target.MountPoint) && !Directory.EnumerateFileSystemEntries(target.MountPoint).Any())
            {
                Console.Write($"Удалить пустую папку точки монтирования '{target.MountPoint}'? (y/n) [n]: ");
                var rmDir = Console.ReadLine()?.Trim().ToLowerInvariant();
                if (rmDir == "y" || rmDir == "д" || rmDir == "yes")
                {
                    Directory.Delete(target.MountPoint, recursive: false);
                    Console.WriteLine($"[OK] Пустая папка '{target.MountPoint}' удалена.");
                }
            }

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"\n[OK] Шара '{target.MountPoint}' полностью отмонтирована и удалена. Теперь можно подключить новую.");
            Console.ResetColor();

            PromptLinuxServiceRestartIfApplicable();
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Ошибка при удалении шары: {ex.Message}");
            Console.ResetColor();
        }

        Pause();
    }
}

static void PromptLinuxServiceRestartIfApplicable()
{
    if (!OperatingSystem.IsLinux() || !Directory.Exists("/var/lib/doccontrol"))
        return;

    var uidRes = RunProcessCapture("id", ["-u"]);
    if (uidRes.ExitCode != 0 || uidRes.StdOut.Trim() != "0")
        return;

    Console.Write("\nПерезапустить службы dcs-web и dcs-worker сейчас, чтобы сразу применить изменения? (y/n) [y]: ");
    var ans = Console.ReadLine()?.Trim().ToLowerInvariant();
    if (string.IsNullOrEmpty(ans) || ans == "y" || ans == "д" || ans == "yes")
    {
        var r1 = RunProcessCapture("systemctl", ["restart", "dcs-web.service", "dcs-worker.service"]);
        if (r1.ExitCode == 0)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("[OK] Службы dcs-web.service и dcs-worker.service перезапущены.");
            Console.ResetColor();
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[!] Не удалось перезапустить службы автоматически: {r1.StdErr.Trim()}");
            Console.ResetColor();
        }
    }
}

static string ReadSecretLine()
{
    if (Console.IsInputRedirected)
        return Console.ReadLine() ?? "";

    var sb = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
        {
            Console.WriteLine();
            return sb.ToString();
        }
        if (key.Key == ConsoleKey.Backspace)
        {
            if (sb.Length > 0)
            {
                sb.Length--;
                Console.Write("\b \b");
            }
        }
        else if (!char.IsControl(key.KeyChar))
        {
            sb.Append(key.KeyChar);
            Console.Write('*');
        }
    }
}

static (int ExitCode, string StdOut, string StdErr) RunProcessCapture(string fileName, IEnumerable<string> args, int timeoutMs = 60_000)
{
    try
    {
        var psi = new System.Diagnostics.ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = System.Diagnostics.Process.Start(psi);
        if (proc == null)
            return (-1, "", "Process failed to start");

        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(timeoutMs);
        return (proc.HasExited ? proc.ExitCode : -1, stdout, stderr);
    }
    catch (Exception ex)
    {
        return (-1, "", ex.Message);
    }
}

// ══════════════════════════════════════════════════════════════════════
// 4. ОБРАБОТКА ДОКУМЕНТОВ, ПЕЧАТЬ И ЛИМИТЫ РАЗМЕРА
// ══════════════════════════════════════════════════════════════════════
static void MenuProcessingAndStamp(string webPath, string workerPath)
{
    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("       ОБРАБОТКА ДОКУМЕНТОВ, ПЕЧАТЬ И ЛИМИТЫ РАЗМЕРА           ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        string maxPkg = "100";
        string maxVer = "100";
        string p = File.Exists(workerPath) ? workerPath : webPath;
        if (File.Exists(p))
        {
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(p));
                maxPkg = doc?["Worker"]?["MaxPackageSizeMb"]?.ToString() ?? "100";
                maxVer = doc?["Worker"]?["MaxVersionSizeMb"]?.ToString() ?? "100";
            }
            catch { }
        }

        var stamp = GetStampConfig(webPath) ?? GetStampConfig(workerPath);
        string posMode = stamp?["PositioningMode"]?.ToString() ?? "SmartDetect";
        string badgeType = stamp?["BadgeType"]?.ToString() ?? "None";
        string qrSize = stamp?["MaxQrSizeMm"]?.ToString() ?? stamp?["QrSizeMm"]?.ToString() ?? "20";

        Console.WriteLine($"  Макс. размер комплекта : {(maxPkg == "0" ? "без ограничений" : $"{maxPkg} МБ")}");
        Console.WriteLine($"  Макс. размер версии   : {(maxVer == "0" ? "без ограничений" : $"{maxVer} МБ")}");
        Console.WriteLine($"  Параметры QR-штампа   : {posMode}, бейдж: {badgeType}, размер: {qrSize} мм");
        Console.WriteLine();
        Console.WriteLine("  1. Настроить макс. размер комплекта (Worker:MaxPackageSizeMb)");
        Console.WriteLine("  2. Настроить макс. размер версии   (Worker:MaxVersionSizeMb)");
        Console.WriteLine("  3. Настроить параметры печати и QR-кода (меню StampOptions)");
        Console.WriteLine("  0. Назад в главное меню");
        Console.WriteLine();
        Console.Write("Выберите действие [0-3]: ");

        var choice = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(choice) || choice == "0") return;

        switch (choice)
        {
            case "1":
                ConfigureMaxPackageSize(webPath, workerPath);
                break;
            case "2":
                ConfigureMaxVersionSize(webPath, workerPath);
                break;
            case "3":
                ConfigureStampSettings(webPath, workerPath);
                break;
            default:
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("Неизвестный пункт меню.");
                Console.ResetColor();
                Thread.Sleep(800);
                break;
        }
    }
}

static void ConfigureMaxPackageSize(string webPath, string workerPath)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── Настройка макс. размера комплекта (MaxPackageSizeMb) ───");
    Console.ResetColor();

    string current = "100";
    try
    {
        var doc = JsonNode.Parse(File.ReadAllText(File.Exists(workerPath) ? workerPath : webPath));
        current = doc?["Worker"]?["MaxPackageSizeMb"]?.ToString() ?? "100";
    }
    catch { }

    Console.WriteLine($"  Текущий лимит: {(current == "0" ? "без ограничений" : $"{current} МБ")}");
    Console.WriteLine("  Если общий размер всех файлов в папке комплекта превысит лимит, воркер отклонит задачу.");
    Console.WriteLine("  Укажите 0, чтобы отключить ограничение.");
    Console.Write("\nВведите максимальный размер комплекта в МБ [по умолчанию 100]: ");
    var input = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(input)) return;

    if (!int.TryParse(input, out int limitMb) || limitMb < 0)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[-] Некорректное число. Лимит должен быть целым числом >= 0.");
        Console.ResetColor();
        Pause();
        return;
    }

    void UpdateWorker(string path) => UpdateConfig(path, doc =>
    {
        if (doc["Worker"] is not JsonObject wObj)
        {
            wObj = new JsonObject();
            doc["Worker"] = wObj;
        }
        wObj["MaxPackageSizeMb"] = limitMb;
    });

    UpdateWorker(webPath);
    UpdateWorker(workerPath);

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"\n[OK] Максимальный размер комплекта установлен: {(limitMb == 0 ? "без ограничений" : $"{limitMb} МБ")}.");
    Console.WriteLine("     Для применения изменений перезапустите Web и Worker.");
    Console.ResetColor();
    Pause();
}

static void ConfigureMaxVersionSize(string webPath, string workerPath)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── Настройка макс. размера версии (MaxVersionSizeMb) ───");
    Console.ResetColor();

    string current = "100";
    try
    {
        var doc = JsonNode.Parse(File.ReadAllText(File.Exists(workerPath) ? workerPath : webPath));
        current = doc?["Worker"]?["MaxVersionSizeMb"]?.ToString() ?? "100";
    }
    catch { }

    Console.WriteLine($"  Текущий лимит: {(current == "0" ? "без ограничений" : $"{current} МБ")}");
    Console.WriteLine("  Если размер файла или папки версии превысит лимит, воркер отклонит задачу с ошибкой.");
    Console.WriteLine("  Укажите 0, чтобы отключить ограничение.");
    Console.Write("\nВведите максимальный размер версии в МБ [по умолчанию 100]: ");
    var input = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(input)) return;

    if (!int.TryParse(input, out int limitMb) || limitMb < 0)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[-] Некорректное число. Лимит должен быть целым числом >= 0.");
        Console.ResetColor();
        Pause();
        return;
    }

    void UpdateWorker(string path) => UpdateConfig(path, doc =>
    {
        if (doc["Worker"] is not JsonObject wObj)
        {
            wObj = new JsonObject();
            doc["Worker"] = wObj;
        }
        wObj["MaxVersionSizeMb"] = limitMb;
    });

    UpdateWorker(webPath);
    UpdateWorker(workerPath);

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"\n[OK] Максимальный размер версии установлен: {(limitMb == 0 ? "без ограничений" : $"{limitMb} МБ")}.");
    Console.WriteLine("     Для применения изменений перезапустите Web и Worker.");
    Console.ResetColor();
    Pause();
}

static void ConfigureStampSettings(string webPath, string workerPath)
{
    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("       НАСТРОЙКИ ПЕЧАТИ И НАЛОЖЕНИЯ QR-КОДА НА ЧЕРТЕЖИ         ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        var stamp = GetStampConfig(webPath) ?? GetStampConfig(workerPath);

        string posMode = stamp?["PositioningMode"]?.ToString() ?? "SmartDetect";
        string badgeType = stamp?["BadgeType"]?.ToString() ?? "None";
        string badgeText = stamp?["BadgeText"]?.ToString() ?? "DCS";
        string maxQrSize = stamp?["MaxQrSizeMm"]?.ToString() ?? stamp?["QrSizeMm"]?.ToString() ?? "20";
        string minQrSize = stamp?["MinQrSizeMm"]?.ToString() ?? "14";
        string ecc = stamp?["EccLevel"]?.ToString() ?? "H";
        string pages = stamp?["TargetPages"]?.ToString() ?? "All";
        string pageRange = stamp?["PageRange"]?.ToString() ?? "1-All";
        string url = stamp?["VerificationBaseUrl"]?.ToString() ?? "";
        string offsetX = stamp?["OffsetXMm"]?.ToString() ?? "0";
        string offsetY = stamp?["OffsetYMm"]?.ToString() ?? "0";
        string manualX = stamp?["ManualA4X"]?.ToString() ?? "518.5";
        string manualY = stamp?["ManualA4Y"]?.ToString() ?? "133.0";

        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("Текущие параметры печати:");
        Console.ResetColor();
        Console.WriteLine($"  1. Режим позиционирования : {posMode} {(posMode == "SmartDetect" ? "(Поиск штампа по ГОСТ ключевым словам)" : posMode == "GostDefault" ? "(Геометрия ГОСТ от края)" : "(Ручные координаты)")}");
        Console.WriteLine($"  2. Оформление бейджа      : {badgeType} {(badgeType == "None" ? "(Чистый QR)" : badgeType == "IdOnly" ? "(#ID в центре)" : badgeType == "TextOnly" ? "(Текст в центре)" : "(Текст + ID в центре)")}");
        Console.WriteLine($"  3. Текст бейджа           : {badgeText}");
        Console.WriteLine($"  4. Размер QR-кода         : {maxQrSize} мм (адаптивный мин: {minQrSize} мм)");
        Console.WriteLine($"  5. Коррекция ошибок (ECC) : {ecc}");
        string pageDesc = pages switch
        {
            "All" => "(Все страницы)",
            "FirstOnly" => "(Только первая страница)",
            "WithoutFirst" => "(Все страницы, кроме первой)",
            "Range" => $"(Диапазон: {pageRange})",
            _ => pages
        };
        Console.WriteLine($"  6. Целевые страницы       : {pages} {pageDesc}");
        Console.WriteLine($"  7. URL верификации        : {(string.IsNullOrWhiteSpace(url) ? "[Не задан — кодируется только номер версии]" : url)}");
        Console.WriteLine($"  8. Смещение X / Y         : {offsetX} мм / {offsetY} мм");
        Console.WriteLine($"  9. Ручные координаты А4   : X={manualX} pt, Y={manualY} pt");
        Console.WriteLine($" 10. Сбросить к ГОСТ по умолчанию");
        Console.WriteLine($"  0. Назад");

        if (badgeType != "None" && float.TryParse(minQrSize, out float curMin) && curMin <= 14f)
        {
            Console.WriteLine();
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("  [!] ВНИМАНИЕ: При размере QR <= 14 мм наличие центрального бейджа может затруднить считывание!");
            Console.ResetColor();
        }

        Console.WriteLine();
        Console.Write("Выберите параметр для изменения [0-10]: ");

        var input = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(input) || input == "0") return;

        switch (input)
        {
            case "1":
                Console.WriteLine("\nВыберите режим позиционирования:");
                Console.WriteLine("  1. SmartDetect — сканировать чертёж и определять штамп ГОСТ (Рекомендуется)");
                Console.WriteLine("  2. GostDefault — стандартный геометрический отступ ГОСТ (185x55 мм)");
                Console.WriteLine("  3. Manual      — фиксированные координаты вручную");
                Console.Write("Выбор [1-3]: ");
                var modeChoice = Console.ReadLine()?.Trim();
                string newMode = modeChoice switch
                {
                    "1" => "SmartDetect",
                    "2" => "GostDefault",
                    "3" => "Manual",
                    _ => posMode
                };
                UpdateStampConfig(webPath, workerPath, s => s["PositioningMode"] = newMode);
                break;

            case "2":
                Console.WriteLine("\nВыберите тип центральной плашки (бейджа):");
                Console.WriteLine("  1. None      — классический чистый QR-код (максимальная считываемость)");
                Console.WriteLine("  2. IdOnly    — с номером версии в центре (#000008)");
                Console.WriteLine("  3. TextOnly  — с текстом организации в центре (DCS)");
                Console.WriteLine("  4. TextAndId — с текстом и номером версии (DCS / 000008)");
                Console.Write("Выбор [1-4]: ");
                var badgeChoice = Console.ReadLine()?.Trim();
                string newBadge = badgeChoice switch
                {
                    "1" => "None",
                    "2" => "IdOnly",
                    "3" => "TextOnly",
                    "4" => "TextAndId",
                    _ => badgeType
                };
                UpdateStampConfig(webPath, workerPath, s => s["BadgeType"] = newBadge);
                if (newBadge != "None" && float.TryParse(minQrSize, out float cMin) && cMin <= 14f)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("\n[!] Предупреждение: при текущем размере QR (<= 14 мм) бейдж может сделать QR-код нечитаемым!");
                    Console.WriteLine("    Рекомендуется увеличить минимальный размер до 18-20 мм или выбрать 'None'.");
                    Console.ResetColor();
                    Thread.Sleep(1500);
                }
                break;

            case "3":
                Console.Write($"\nВведите текст организации для бейджа [текущий: '{badgeText}']: ");
                var newText = Console.ReadLine()?.Trim();
                if (!string.IsNullOrWhiteSpace(newText))
                {
                    UpdateStampConfig(webPath, workerPath, s => s["BadgeText"] = newText);
                }
                break;

            case "4":
                Console.Write($"\nВведите максимальный (базовый) размер QR в мм (14 - 50) [текущий: {maxQrSize}]: ");
                var maxInput = Console.ReadLine()?.Trim().Replace(',', '.');
                float newMax = float.TryParse(maxInput, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float pMax) && pMax >= 10 && pMax <= 100
                    ? pMax
                    : (float.TryParse(maxQrSize, out float curM) ? curM : 20.0f);

                Console.Write($"Введите минимальный размер QR при адаптивном сжатии в мм (10 - 25) [текущий: {minQrSize}]: ");
                var minInput = Console.ReadLine()?.Trim().Replace(',', '.');
                float newMin = float.TryParse(minInput, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float pMin) && pMin >= 8 && pMin <= newMax
                    ? pMin
                    : (float.TryParse(minQrSize, out float curMn) ? curMn : 14.0f);

                UpdateStampConfig(webPath, workerPath, s =>
                {
                    s["MaxQrSizeMm"] = newMax;
                    s["MinQrSizeMm"] = newMin;
                    s["QrSizeMm"] = newMax;
                });

                if (badgeType != "None" && newMin <= 14.0f)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("\n[!] Предупреждение: при размере QR <= 14 мм наличие бейджа/логотипа может сильно ухудшить считываемость сканером!");
                    Console.WriteLine("    Рекомендуется отключить бейдж (None) или увеличить размер.");
                    Console.ResetColor();
                    Thread.Sleep(1500);
                }
                break;

            case "5":
                Console.WriteLine("\nВыберите уровень коррекции ошибок QR (ECC):");
                Console.WriteLine("  1. L (7% восстановления)");
                Console.WriteLine("  2. M (15% восстановления)");
                Console.WriteLine("  3. Q (25% восстановления)");
                Console.WriteLine("  4. H (30% восстановления, рекомендовано при наличии бейджа)");
                Console.Write("Выбор [1-4]: ");
                var eccChoice = Console.ReadLine()?.Trim();
                string newEcc = eccChoice switch
                {
                    "1" => "L",
                    "2" => "M",
                    "3" => "Q",
                    "4" => "H",
                    _ => ecc
                };
                UpdateStampConfig(webPath, workerPath, s => s["EccLevel"] = newEcc);
                break;

            case "6":
                Console.WriteLine("\nНа какие страницы наносить QR-код:");
                Console.WriteLine("  1. All          — на все страницы документа");
                Console.WriteLine("  2. FirstOnly    — только на первую страницу (титульный лист)");
                Console.WriteLine("  3. WithoutFirst — на все страницы, кроме первой (без титульного)");
                Console.WriteLine("  4. Range        — указать диапазон страниц (например: 1-All, 2-10, 1, 3-5)");
                Console.Write("Выбор [1-4]: ");
                var pChoice = Console.ReadLine()?.Trim();
                string newPages = pChoice switch
                {
                    "1" => "All",
                    "2" => "FirstOnly",
                    "3" => "WithoutFirst",
                    "4" => "Range",
                    _ => pages
                };
                string newPageRange = pageRange;
                if (newPages == "Range")
                {
                    Console.Write($"\nВведите диапазон страниц [текущий: '{pageRange}']: ");
                    var rangeInput = Console.ReadLine()?.Trim();
                    if (!string.IsNullOrWhiteSpace(rangeInput))
                    {
                        newPageRange = rangeInput;
                    }
                }
                UpdateStampConfig(webPath, workerPath, s =>
                {
                    s["TargetPages"] = newPages;
                    s["PageRange"] = newPageRange;
                });
                break;

            case "7":
                Console.WriteLine($"\nТекущий базовый URL: {(string.IsNullOrEmpty(url) ? "(не задан)" : url)}");
                Console.WriteLine("Примеры: https://verify.company.local/v/ или http://192.168.1.50:5000/v/");
                Console.WriteLine("Оставьте пустым для кодирования только номера версии (например, '000008').");
                Console.Write("Введите URL: ");
                var newUrl = Console.ReadLine()?.Trim();
                UpdateStampConfig(webPath, workerPath, s => s["VerificationBaseUrl"] = newUrl ?? "");
                break;

            case "8":
                Console.Write($"\nВведите смещение по горизонтали OffsetX в мм [текущее: {offsetX}]: ");
                var oxStr = Console.ReadLine()?.Trim().Replace(',', '.');
                Console.Write($"Введите смещение по вертикали OffsetY в мм [текущее: {offsetY}]: ");
                var oyStr = Console.ReadLine()?.Trim().Replace(',', '.');
                if (float.TryParse(oxStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float ox) &&
                    float.TryParse(oyStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float oy))
                {
                    UpdateStampConfig(webPath, workerPath, s =>
                    {
                        s["OffsetXMm"] = ox;
                        s["OffsetYMm"] = oy;
                    });
                }
                break;

            case "9":
                Console.Write($"\nВведите ручную координату X для А4 (в пунктах, pt) [текущая: {manualX}]: ");
                var mxStr = Console.ReadLine()?.Trim().Replace(',', '.');
                Console.Write($"Введите ручную координату Y для А4 (в пунктах, pt) [текущая: {manualY}]: ");
                var myStr = Console.ReadLine()?.Trim().Replace(',', '.');
                if (float.TryParse(mxStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float mx) &&
                    float.TryParse(myStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float my))
                {
                    UpdateStampConfig(webPath, workerPath, s =>
                    {
                        s["ManualA4X"] = mx;
                        s["ManualA4Y"] = my;
                    });
                }
                break;

            case "10":
                UpdateStampConfig(webPath, workerPath, s =>
                {
                    s["PositioningMode"] = "SmartDetect";
                    s["BadgeType"] = "None";
                    s["BadgeText"] = "DCS";
                    s["MaxQrSizeMm"] = 20.0;
                    s["MinQrSizeMm"] = 14.0;
                    s["QrSizeMm"] = 20.0;
                    s["EccLevel"] = "H";
                    s["TargetPages"] = "All";
                    s["PageRange"] = "1-All";
                    s["VerificationBaseUrl"] = "";
                    s["OffsetXMm"] = 0.0;
                    s["OffsetYMm"] = 0.0;
                    s["ManualA4X"] = 518.5;
                    s["ManualA4Y"] = 133.0;
                });
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("\n[OK] Параметры печати успешно сброшены к ГОСТ по умолчанию.");
                Console.ResetColor();
                Thread.Sleep(1200);
                break;
        }
    }
}

// ══════════════════════════════════════════════════════════════════════
// 5. БАЗА ДАННЫХ И ОБСЛУЖИВАНИЕ
// ══════════════════════════════════════════════════════════════════════
static void MenuDatabase(string webPath, string workerPath, string repoRoot)
{
    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("               БАЗА ДАННЫХ И ОБСЛУЖИВАНИЕ                      ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        string? configuredDbPath = null;
        string errorTtl = "24";
        string p = File.Exists(workerPath) ? workerPath : webPath;
        if (File.Exists(p))
        {
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(p));
                configuredDbPath = doc?["Database"]?["Path"]?.ToString();
                errorTtl = doc?["Worker"]?["ErrorTtlHours"]?.ToString() ?? "24";
            }
            catch { }
        }
        string dbPath = AppPathResolver.ResolveDatabasePath(configuredDbPath);

        Console.WriteLine($"  Путь к SQLite файлу     : {dbPath}");
        Console.WriteLine($"  Время жизни ошибок (TTL): {errorTtl} ч.");
        Console.WriteLine();
        Console.WriteLine("  1. Инициализировать / проверить структуру и целостность БД SQLite");
        Console.WriteLine("  2. Настроить время хранения ошибок в БД (Worker:ErrorTtlHours)");
        Console.WriteLine("  3. Изменить путь к файлу базы данных (Database:Path)");
        Console.WriteLine("  0. Назад в главное меню");
        Console.WriteLine();
        Console.Write("Выберите действие [0-3]: ");

        var choice = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(choice) || choice == "0") return;

        switch (choice)
        {
            case "1":
                InitializeDatabase(webPath, repoRoot);
                Pause();
                break;
            case "2":
                ConfigureErrorTtlHours(webPath, workerPath);
                break;
            case "3":
                ConfigureDatabasePath(webPath, workerPath);
                break;
            default:
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("Неизвестный пункт меню.");
                Console.ResetColor();
                Thread.Sleep(800);
                break;
        }
    }
}

static void ConfigureDatabasePath(string webPath, string workerPath)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── Настройка пути к базе данных SQLite (Database:Path) ───");
    Console.ResetColor();

    string current = "data/document_control.db";
    try
    {
        string p = File.Exists(workerPath) ? workerPath : webPath;
        if (File.Exists(p))
        {
            var doc = JsonNode.Parse(File.ReadAllText(p));
            current = doc?["Database"]?["Path"]?.ToString() ?? current;
        }
    }
    catch { }

    Console.WriteLine($"  Текущий путь: {current}");
    string absExample = OperatingSystem.IsWindows() ? "C:\\Data\\custom.db" : "/var/lib/doccontrol/data/custom.db";
    Console.WriteLine($"  Можно указать абсолютный путь (напр. {absExample}) или относительный (напр. data/document_control.db).");
    Console.WriteLine("  Для сброса на путь по умолчанию введите: default");
    Console.Write("\nВведите новый путь к базе данных (или Enter, чтобы отменить): ");

    var input = Console.ReadLine()?.Trim().Trim('"');
    if (string.IsNullOrWhiteSpace(input)) return;

    if (input.Equals("default", StringComparison.OrdinalIgnoreCase))
        input = "data/document_control.db";

    void UpdateDbPath(string path) => UpdateConfig(path, doc =>
    {
        if (doc["Database"] is not JsonObject dbSec)
            doc["Database"] = dbSec = new JsonObject();
        dbSec["Path"] = input;
    });

    if (File.Exists(webPath)) UpdateDbPath(webPath);
    if (File.Exists(workerPath)) UpdateDbPath(workerPath);

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"[+] Путь к базе данных обновлён для Web и Worker: {input}");
    Console.ResetColor();
    Console.WriteLine("    Перезапустите Web и Worker, чтобы применить новый путь к БД.");
    Pause();
}

static void InitializeDatabase(string webPath, string repoRoot)
{
    Console.WriteLine("\nПодключение к SQLite и проверка структуры...");
    try
    {
        string? dbConfigured = null;
        if (File.Exists(webPath))
        {
            var doc = JsonNode.Parse(File.ReadAllText(webPath));
            dbConfigured = doc?["Database"]?["Path"]?.ToString();
        }

        string fullDbPath = AppPathResolver.ResolveDatabasePath(dbConfigured);

        Directory.CreateDirectory(Path.GetDirectoryName(fullDbPath)!);

        bool fileExisted = File.Exists(fullDbPath);
        long fileSizeBytes = fileExisted ? new FileInfo(fullDbPath).Length : 0;

        var optionsBuilder = new DbContextOptionsBuilder<AppDbContext>();
        optionsBuilder.UseSqlite($"Data Source={fullDbPath}");

        using var db = new AppDbContext(optionsBuilder.Options);

        // 1. Создание файла БД и таблиц, если они еще не существовали
        db.Database.EnsureCreated();

        // 2. Применение PRAGMA-оптимизаций для многопроцессной работы (Web + Worker)
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode = WAL;");
        db.Database.ExecuteSqlRaw("PRAGMA synchronous = NORMAL;");
        db.Database.ExecuteSqlRaw("PRAGMA busy_timeout = 5000;");

        // 3. Создание уникального индекса для предотвращения дубликатов комплектов
        try
        {
            db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_Packages_FolderPath ON Packages(FolderPath);");
        }
        catch { }

        // 4. Проверка и добавление недостающих колонок схемы (безопасное обновление)
        EnsureConfiguratorColumns(db, "Packages", new() { ["Note"] = "TEXT", ["CreatedBy"] = "TEXT" });
        EnsureConfiguratorColumns(db, "Versions", new()
        {
            ["Note"] = "TEXT",
            ["FileHashSha256"] = "TEXT",
            ["FileSizeBytes"] = "INTEGER",
            ["CreatedBy"] = "TEXT",
            ["ObsoletedAt"] = "TEXT"
        });
        EnsureUsersTableAndSeedInConfigurator(fullDbPath);

        // 5. Проверка целостности файла SQLite (PRAGMA integrity_check)
        string integrity = "OK";
        try
        {
            using var cmd = db.Database.GetDbConnection().CreateCommand();
            db.Database.OpenConnection();
            cmd.CommandText = "PRAGMA integrity_check;";
            var res = cmd.ExecuteScalar()?.ToString();
            integrity = string.IsNullOrWhiteSpace(res) ? "OK" : res;
        }
        catch (Exception ex)
        {
            integrity = $"Ошибка: {ex.Message}";
        }

        int totalPackages = db.Packages.Count();
        int activePackages = db.Packages.Count(p => p.Status == DocumentControl.Domain.Enums.PackageStatus.Active);
        int errorPackages = db.Packages.Count(p => p.Status == DocumentControl.Domain.Enums.PackageStatus.Error);
        int totalVersions = db.Versions.Count();

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\n[+] База данных SQLite успешно синхронизирована!");
        Console.WriteLine($"    Файл БД          : {fullDbPath}");
        Console.WriteLine($"    Статус файла     : {(fileExisted ? $"Существующий (размер: {fileSizeBytes / 1024.0:F1} КБ)" : "Создан новый")}");
        Console.WriteLine($"    Целостность      : {integrity}");
        Console.WriteLine($"    Комплектов всего : {totalPackages} (активных: {activePackages}, с ошибками: {errorPackages})");
        Console.WriteLine($"    Версий документов: {totalVersions}");
        Console.WriteLine($"    Режим WAL / кэш  : PRAGMA WAL активен, таймаут 5000мс");
        Console.WriteLine($"    Уникальный индекс: IX_Packages_FolderPath проверен");
        Console.ResetColor();
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Ошибка БД: {ex.Message}");
        Console.ResetColor();
    }
}

static void EnsureConfiguratorColumns(AppDbContext db, string table, Dictionary<string, string> columns)
{
    try
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = db.Database.GetDbConnection().CreateCommand();
        db.Database.OpenConnection();
        cmd.CommandText = $"PRAGMA table_info({table});";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) existing.Add(reader.GetString(1));
        reader.Close();

        foreach (var (col, type) in columns)
        {
            if (!existing.Contains(col))
            {
                using var alter = db.Database.GetDbConnection().CreateCommand();
                alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {col} {type};";
                alter.ExecuteNonQuery();
            }
        }
    }
    catch { }
}

static void ConfigureErrorTtlHours(string webPath, string workerPath)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── Настройка времени жизни ошибок в БД (ErrorTtlHours) ───");
    Console.ResetColor();

    string current = "24";
    try
    {
        var doc = JsonNode.Parse(File.ReadAllText(File.Exists(workerPath) ? workerPath : webPath));
        current = doc?["Worker"]?["ErrorTtlHours"]?.ToString() ?? "24";
    }
    catch { }

    Console.WriteLine($"  Текущее время жизни: {current} ч.");
    Console.WriteLine("  Ошибочные версии и комплекты старше этого времени автоматически удаляются фоновой службой очистки.");
    Console.Write("\nВведите время жизни ошибок в часах [по умолчанию 24]: ");
    var input = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(input)) return;

    if (!int.TryParse(input, out int ttl) || ttl < 1)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[-] Некорректное число. Значение должно быть целым числом >= 1.");
        Console.ResetColor();
        Pause();
        return;
    }

    void UpdateWorker(string path) => UpdateConfig(path, doc =>
    {
        if (doc["Worker"] is not JsonObject wObj)
        {
            wObj = new JsonObject();
            doc["Worker"] = wObj;
        }
        wObj["ErrorTtlHours"] = ttl;
    });

    UpdateWorker(webPath);
    UpdateWorker(workerPath);

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"\n[OK] Время жизни ошибок установлено: {ttl} ч.");
    Console.WriteLine("     Для применения изменений перезапустите Web и Worker.");
    Console.ResetColor();
    Pause();
}

// ══════════════════════════════════════════════════════════════════════
// 6. СИСТЕМНЫЕ НАСТРОЙКИ
// ══════════════════════════════════════════════════════════════════════
static void MenuSystem(string webPath, string workerPath)
{
    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("                     СИСТЕМНЫЕ НАСТРОЙКИ                       ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        string currentLevel = "Information";
        string currentTimeSummary = "System";
        string p = File.Exists(webPath) ? webPath : workerPath;
        if (File.Exists(p))
        {
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(p));
                currentLevel = doc?["Logging"]?["LogLevel"]?["Default"]?.ToString() ?? "Information";
                string tMode = doc?["Time"]?["Mode"]?.ToString() ?? "System";
                string tTz = doc?["Time"]?["TimeZoneId"]?.ToString() ?? "";
                int tOff = int.TryParse(doc?["Time"]?["ManualOffsetMinutes"]?.ToString(), out var parsedOff) ? parsedOff : 0;
                var opts = new DocumentControl.Application.Options.TimeDisplayOptions { Mode = tMode, TimeZoneId = tTz, ManualOffsetMinutes = tOff };
                var (nowDisp, offSpan) = DisplayTimeHelper.ConvertFromUtc(DateTime.UtcNow, opts);
                currentTimeSummary = $"{tMode}{(tMode.Equals("TimeZone", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(tTz) ? $" ({tTz})" : "")} [{nowDisp:HH:mm:ss} {DisplayTimeHelper.FormatUtcOffset(offSpan)}]";
            }
            catch { }
        }

        Console.WriteLine($"  Уровень логирования (Logging:Default): {currentLevel}");
        Console.WriteLine($"  Время и часовой пояс (Time)          : {currentTimeSummary}");
        Console.WriteLine();
        Console.WriteLine("  1. Настроить уровень логирования (Logging / LogLevel)");
        Console.WriteLine("  2. Сбросить / восстановить appsettings.json к эталону по умолчанию");
        Console.WriteLine("  3. 🛡️ Журнал действий пользователей (user_actions.log, ротация)");
        Console.WriteLine("  4. 🕒 Время и часовой пояс (Time:Mode / TimeZone / ManualOffset)");
        Console.WriteLine("  0. Назад в главное меню");
        Console.WriteLine();
        Console.Write("Выберите действие [0-4]: ");

        var choice = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(choice) || choice == "0") return;

        switch (choice)
        {
            case "1":
                ConfigureLogLevel(webPath, workerPath);
                Pause();
                break;
            case "2":
                RepairDefaultSettings(webPath, workerPath);
                Pause();
                break;
            case "3":
                ConfigureUserActionsLog(webPath, workerPath);
                break;
            case "4":
                MenuTimeSettings(webPath, workerPath);
                break;
            default:
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("Неизвестный пункт меню.");
                Console.ResetColor();
                Thread.Sleep(800);
                break;
        }
    }
}

static void MenuTimeSettings(string webPath, string workerPath)
{
    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("          ВРЕМЯ И ЧАСОВОЙ ПОЯС ЦЕНТРА УПРАВЛЕНИЯ (TIME)        ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        string timeMode = "System";
        string timeZoneId = "";
        int manualOffsetMinutes = 0;

        string p = File.Exists(webPath) ? webPath : workerPath;
        if (File.Exists(p))
        {
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(p));
                timeMode = doc?["Time"]?["Mode"]?.ToString() ?? "System";
                timeZoneId = doc?["Time"]?["TimeZoneId"]?.ToString() ?? "";
                if (int.TryParse(doc?["Time"]?["ManualOffsetMinutes"]?.ToString(), out int off))
                    manualOffsetMinutes = off;
            }
            catch { }
        }

        var currentOpts = new DocumentControl.Application.Options.TimeDisplayOptions
        {
            Mode = timeMode,
            TimeZoneId = timeZoneId,
            ManualOffsetMinutes = manualOffsetMinutes
        };
        var (nowDisp, nowOff) = DisplayTimeHelper.ConvertFromUtc(DateTime.UtcNow, currentOpts);

        Console.WriteLine($"  Текущий режим времени (Time:Mode)       : {timeMode}");
        if (timeMode.Equals("TimeZone", StringComparison.OrdinalIgnoreCase))
            Console.WriteLine($"  Часовой пояс (Time:TimeZoneId)          : {timeZoneId}");
        else if (timeMode.Equals("ManualOffset", StringComparison.OrdinalIgnoreCase))
            Console.WriteLine($"  Ручное смещение (ManualOffsetMinutes)   : {manualOffsetMinutes} мин. ({DisplayTimeHelper.FormatUtcOffset(TimeSpan.FromMinutes(manualOffsetMinutes))})");
        Console.WriteLine($"  Текущее отображаемое время              : {nowDisp:dd.MM.yyyy HH:mm:ss} ({DisplayTimeHelper.FormatUtcOffset(nowOff)})");
        Console.WriteLine($"  Часовой пояс ОС сервера                 : {TimeZoneInfo.Local.Id} ({DisplayTimeHelper.FormatUtcOffset(TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow))})");
        Console.WriteLine();
        Console.WriteLine("  1. Utc          — Всегда всемирное координированное время (UTC)");
        Console.WriteLine("  2. System       — Системное время и часовой пояс этого сервера");
        Console.WriteLine("  3. TimeZone     — Выбрать часовой пояс (UTC+3 Москва, UTC+5 Екатеринбург, UTC+7 Новосибирск, UTC+10 Владивосток и др.)");
        Console.WriteLine("  4. ManualOffset — Вручную задать смещение в часах/минутах (или текущее время ЧЧ:ММ для авторасчёта)");
        Console.WriteLine("  0. Назад");
        Console.WriteLine();
        Console.Write("Выберите действие [0-4]: ");

        var choice = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(choice) || choice == "0") return;

        void SaveTimeConfig(Action<JsonObject> updater)
        {
            foreach (string cfgPath in new[] { webPath, workerPath })
            {
                UpdateConfig(cfgPath, doc =>
                {
                    if (doc["Time"] is not JsonObject timeObj)
                    {
                        timeObj = new JsonObject();
                        doc["Time"] = timeObj;
                    }
                    updater(timeObj);
                });
            }
        }

        switch (choice)
        {
            case "1":
                SaveTimeConfig(t => t["Mode"] = "Utc");
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("\n[OK] Режим времени установлен на: Utc (применяется в панели и user_actions.log на лету).");
                Console.ResetColor();
                Pause();
                break;

            case "2":
                SaveTimeConfig(t => t["Mode"] = "System");
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"\n[OK] Режим времени установлен на: System ({TimeZoneInfo.Local.Id}).");
                Console.ResetColor();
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
                Console.Write("Ваш выбор [1-8; 0 — отмена]: ");
                var tzChoice = Console.ReadLine()?.Trim();
                if (string.IsNullOrEmpty(tzChoice) || tzChoice == "0") break;

                string? candidateTz = tzChoice switch
                {
                    "1" => ResolveMasterTimeZoneId("Europe/Kaliningrad", "Kaliningrad Standard Time"),
                    "2" => ResolveMasterTimeZoneId("Europe/Moscow", "Russian Standard Time"),
                    "3" => ResolveMasterTimeZoneId("Europe/Samara", "Russia Time Zone 3"),
                    "4" => ResolveMasterTimeZoneId("Asia/Yekaterinburg", "Ekaterinburg Standard Time"),
                    "5" => ResolveMasterTimeZoneId("Asia/Novosibirsk", "N. Central Asia Standard Time"),
                    "6" => ResolveMasterTimeZoneId("Asia/Irkutsk", "North Asia East Standard Time"),
                    "7" => ResolveMasterTimeZoneId("Asia/Vladivostok", "Vladivostok Standard Time"),
                    "8" => PromptMasterCustomTimeZoneId(),
                    _ => null
                };

                if (!string.IsNullOrWhiteSpace(candidateTz))
                {
                    try
                    {
                        var tzInfo = TimeZoneInfo.FindSystemTimeZoneById(candidateTz);
                        SaveTimeConfig(t =>
                        {
                            t["Mode"] = "TimeZone";
                            t["TimeZoneId"] = tzInfo.Id;
                        });
                        Console.ForegroundColor = ConsoleColor.Green;
                        Console.WriteLine($"\n[OK] Установлен часовой пояс: {tzInfo.Id} ({DisplayTimeHelper.FormatUtcOffset(tzInfo.GetUtcOffset(DateTime.UtcNow))}).");
                        Console.ResetColor();

                        // На Linux (если запущено от root) предлагаем синхронизировать часовой пояс ОС,
                        // чтобы системные логи Serilog (web-*.log, worker-*.log) и journalctl тоже шли в этом времени.
                        if (OperatingSystem.IsLinux() && RunProcessCapture("id", ["-u"]).StdOut.Trim() == "0")
                        {
                            Console.Write($"Применить '{tzInfo.Id}' также на уровне ОС (timedatectl), чтобы логи Serilog и systemd тоже шли в этом времени? (y/n) [y]: ");
                            var osAns = Console.ReadLine()?.Trim().ToLowerInvariant();
                            if (string.IsNullOrEmpty(osAns) || osAns == "y" || osAns == "д" || osAns == "yes")
                            {
                                var tdRes = RunProcessCapture("timedatectl", ["set-timezone", tzInfo.Id]);
                                if (tdRes.ExitCode == 0)
                                {
                                    Console.ForegroundColor = ConsoleColor.Green;
                                    Console.WriteLine($"[OK] Часовой пояс ОС обновлён через timedatectl ({tzInfo.Id}).");
                                    Console.ResetColor();
                                    PromptLinuxServiceRestartIfApplicable();
                                }
                                else
                                {
                                    Console.ForegroundColor = ConsoleColor.Yellow;
                                    Console.WriteLine($"[!] Не удалось применить timedatectl: {tdRes.StdErr.Trim()}");
                                    Console.ResetColor();
                                }
                            }
                        }
                    }
                    catch
                    {
                        Console.ForegroundColor = ConsoleColor.Red;
                        Console.WriteLine($"\n[-] Часовой пояс '{candidateTz}' не найден в операционной системе.");
                        Console.ResetColor();
                    }
                }
                Pause();
                break;

            case "4":
                Console.WriteLine("\nЗадайте ручное смещение относительно UTC:");
                Console.WriteLine("  • Введите смещение в часах (например: +3, 5, -4, +3:30)");
                Console.WriteLine("  • Или введите текущее местное время в формате ЧЧ:ММ для автоматического расчёта смещения");
                Console.Write("Введите смещение или текущее время [0 — отмена]: ");
                var offsetInput = Console.ReadLine()?.Trim();
                if (string.IsNullOrWhiteSpace(offsetInput)) break;
                if (TryParseMasterManualOffsetMinutes(offsetInput, out int parsedMinutes))
                {
                    SaveTimeConfig(t =>
                    {
                        t["Mode"] = "ManualOffset";
                        t["ManualOffsetMinutes"] = parsedMinutes;
                    });
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"\n[OK] Установлено ручное смещение: {parsedMinutes} мин. ({DisplayTimeHelper.FormatUtcOffset(TimeSpan.FromMinutes(parsedMinutes))}).");
                    Console.ResetColor();
                }
                else
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine("\n[-] Не удалось распознать смещение. Укажите часы (от -14 до +14, например +3) или время ЧЧ:ММ.");
                    Console.ResetColor();
                }
                Pause();
                break;
        }
    }
}

static string ResolveMasterTimeZoneId(string ianaId, string windowsId)
{
    try { return TimeZoneInfo.FindSystemTimeZoneById(ianaId).Id; }
    catch
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(windowsId).Id; }
        catch { return OperatingSystem.IsWindows() ? windowsId : ianaId; }
    }
}

static string? PromptMasterCustomTimeZoneId()
{
    Console.Write("Введите ID часового пояса (например, Europe/Moscow или Russian Standard Time): ");
    return Console.ReadLine()?.Trim();
}

static bool TryParseMasterManualOffsetMinutes(string? input, out int offsetMinutes)
{
    offsetMinutes = 0;
    if (string.IsNullOrWhiteSpace(input)) return false;

    string trimmed = input.Trim();
    if (trimmed.StartsWith("UTC", StringComparison.OrdinalIgnoreCase))
        trimmed = trimmed[3..].Trim();

    if (int.TryParse(trimmed, out int val))
    {
        if (val >= -14 && val <= 14) { offsetMinutes = val * 60; return true; }
        if (val >= -840 && val <= 840) { offsetMinutes = val; return true; }
        return false;
    }

    if ((trimmed.StartsWith('+') || trimmed.StartsWith('-')) && trimmed.Contains(':'))
    {
        int sign = trimmed.StartsWith('-') ? -1 : 1;
        var parts = trimmed[1..].Split(':');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], out int h) && h >= 0 && h <= 14 &&
            int.TryParse(parts[1], out int m) && m >= 0 && m < 60)
        {
            offsetMinutes = sign * (h * 60 + m);
            return offsetMinutes >= -840 && offsetMinutes <= 840;
        }
    }

    if (trimmed.Contains(':'))
    {
        var parts = trimmed.Split(':');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], out int localHour) && localHour >= 0 && localHour < 24 &&
            int.TryParse(parts[1], out int localMin) && localMin >= 0 && localMin < 60)
        {
            DateTime utcNow = DateTime.UtcNow;
            int diff = (localHour * 60 + localMin) - (utcNow.Hour * 60 + utcNow.Minute);
            while (diff > 14 * 60) diff -= 24 * 60;
            while (diff < -12 * 60) diff += 24 * 60;
            offsetMinutes = (int)Math.Round(diff / 15.0) * 15;
            return offsetMinutes >= -840 && offsetMinutes <= 840;
        }
    }

    return false;
}

static void ConfigureLogLevel(string webPath, string workerPath)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── Настройка уровня логирования (Logging / LogLevel) ───");
    Console.ResetColor();

    string currentLevel = "Information";
    if (File.Exists(webPath))
    {
        try
        {
            var doc = JsonNode.Parse(File.ReadAllText(webPath));
            currentLevel = doc?["Logging"]?["LogLevel"]?["Default"]?.ToString() ?? "Information";
        }
        catch { }
    }

    Console.WriteLine($"  Текущий уровень: {currentLevel}");
    Console.WriteLine();
    Console.WriteLine("  1. Debug       — подробный вывод для отладки (логи сброса памяти, парсинга, проверок)");
    Console.WriteLine("  2. Information — стандартный рабочий уровень (рекомендуется)");
    Console.WriteLine("  3. Warning     — только предупреждения и ошибки");
    Console.WriteLine("  4. Error       — только критические сбои");
    Console.WriteLine("  0. Отмена / назад");
    Console.WriteLine();
    Console.Write("Выберите уровень [0-4]: ");

    var choice = Console.ReadLine()?.Trim();
    string? newLevel = choice switch
    {
        "1" => "Debug",
        "2" => "Information",
        "3" => "Warning",
        "4" => "Error",
        _ => null
    };

    if (string.IsNullOrWhiteSpace(newLevel))
    {
        Console.WriteLine("Действие отменено.");
        return;
    }

    void SetLevel(string path) => UpdateConfig(path, doc =>
    {
        if (doc["Logging"] is not JsonObject logObj)
        {
            logObj = new JsonObject();
            doc["Logging"] = logObj;
        }
        if (logObj["LogLevel"] is not JsonObject lvlObj)
        {
            lvlObj = new JsonObject();
            logObj["LogLevel"] = lvlObj;
        }
        lvlObj["Default"] = newLevel;
    });

    SetLevel(webPath);
    SetLevel(workerPath);

    // Также обновляем appsettings.Development.json (если есть), чтобы в режиме разработки уровень не переопределялся
    string? webDir = Path.GetDirectoryName(webPath);
    string? workerDir = Path.GetDirectoryName(workerPath);
    if (!string.IsNullOrEmpty(webDir))
    {
        string webDev = Path.Combine(webDir, "appsettings.Development.json");
        if (File.Exists(webDev)) SetLevel(webDev);
    }
    if (!string.IsNullOrEmpty(workerDir))
    {
        string workerDev = Path.Combine(workerDir, "appsettings.Development.json");
        if (File.Exists(workerDev)) SetLevel(workerDev);
    }

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"\n[OK] Уровень логирования установлен на '{newLevel}' для Web и Worker.");
    Console.WriteLine("     Для применения изменений перезапустите Web и Worker.");
    Console.ResetColor();
}

static void RepairDefaultSettings(string webPath, string workerPath)
{
    Console.ForegroundColor = ConsoleColor.Yellow;
    Console.Write("\nВНИМАНИЕ: Все настройки appsettings.json будут сброшены к эталонным значениям по умолчанию. Продолжить? (y/n) [n]: ");
    Console.ResetColor();
    var confirm = Console.ReadLine()?.Trim().ToLowerInvariant();
    if (confirm != "y" && confirm != "д")
    {
        Console.WriteLine("Сброс отменён.");
        return;
    }

    var defaultJson = new
    {
        Logging = new { LogLevel = new { Default = "Information", Microsoft_AspNetCore = "Warning" } },
        AllowedHosts = "*",
        Urls = "http://localhost:5237",
        Security = new
        {
            AllowedRoots = OperatingSystem.IsWindows()
                ? new[] { "C:\\DocControl\\Data", "C:\\TestFolder" }
                : new[] { "/var/lib/doccontrol/data", "/srv/doccontrol" },
            MaxPathLength = OperatingSystem.IsWindows() ? 260 : 4096
        },
        Storage = new
        {
            SourceRoot = "",
            OutputRoot = ""
        },
        FileMonitor = new
        {
            WatchPath = "",
            BufferSize = 100
        },
        Worker = new
        {
            PollingIntervalMs = 1000,
            ErrorTtlHours = 24,
            MaxPackageSizeMb = 100,
            MaxVersionSizeMb = 100
        },
        Database = new
        {
            Path = "data/document_control.db"
        },
        StampOptions = new
        {
            PositioningMode = "SmartDetect",
            BadgeType = "None",
            BadgeText = "DCS",
            MaxQrSizeMm = 20.0,
            MinQrSizeMm = 14.0,
            QrSizeMm = 20.0,
            EccLevel = "H",
            TargetPages = "All",
            PageRange = "1-All",
            VerificationBaseUrl = "",
            OffsetXMm = 0.0,
            OffsetYMm = 0.0,
            ManualA4X = 518.5,
            ManualA4Y = 133.0
        }
    };

    string serialized = JsonSerializer.Serialize(defaultJson, new JsonSerializerOptions { WriteIndented = true });
    Directory.CreateDirectory(Path.GetDirectoryName(webPath)!);
    File.WriteAllText(webPath, serialized);

    if (!string.IsNullOrWhiteSpace(workerPath))
    {
        Directory.CreateDirectory(Path.GetDirectoryName(workerPath)!);
        File.WriteAllText(workerPath, serialized);
    }

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"[OK] Конфигурация успешно сброшена на эталонную: {webPath}");
    Console.ResetColor();
}

static void ConfigureUserActionsLog(string webPath, string workerPath)
{
    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("       ЖУРНАЛ ДЕЙСТВИЙ ПОЛЬЗОВАТЕЛЕЙ (USER_ACTIONS.LOG)        ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        string p = File.Exists(webPath) ? webPath : workerPath;
        bool isEnabled = false;
        bool logAdmin = true;
        string interval = "Day";
        int retained = 30;
        int maxMb = 50;

        if (File.Exists(p))
        {
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(p));
                var auditObj = doc?["UserActionsLog"];
                if (auditObj != null)
                {
                    isEnabled = auditObj["IsEnabled"]?.GetValue<bool>() ?? false;
                    logAdmin = auditObj["LogAdminActions"]?.GetValue<bool>() ?? true;
                    interval = auditObj["RollingInterval"]?.GetValue<string>() ?? "Day";
                    retained = auditObj["RetainedFileCountLimit"]?.GetValue<int>() ?? 30;
                    maxMb = auditObj["FileSizeLimitMb"]?.GetValue<int>() ?? 50;
                }
            }
            catch { }
        }

        Console.WriteLine($"  Ведение журнала (IsEnabled):                   {(isEnabled ? "ВКЛЮЧЕНО" : "ОТКЛЮЧЕНО (по умолчанию)")}");
        Console.WriteLine($"  Логировать действия Администратора (LogAdmin): {(logAdmin ? "ДА (пишутся все)" : "НЕТ (исключать Администратора)")}");
        Console.WriteLine($"  Интервал ротации (RollingInterval):             {interval}");
        Console.WriteLine($"  Хранить файлов ротации (RetainedCount):         {retained}");
        Console.WriteLine($"  Лимит размера файла (FileSizeLimitMb):          {(maxMb > 0 ? $"{maxMb} МБ" : "без ограничений")}");
        Console.WriteLine($"  Файл:                                           user_actions.log (в папке logs/)");
        Console.WriteLine();
        Console.WriteLine("  1. Переключить статус ведения журнала (Вкл / Выкл)");
        Console.WriteLine("  2. Переключить логирование действий Администратора (Вкл / Выкл)");
        Console.WriteLine("  3. Настроить интервал ротации (Day / Hour / Month / None)");
        Console.WriteLine("  4. Настроить количество сохраняемых файлов и лимит размера");
        Console.WriteLine("  0. Назад");
        Console.WriteLine();
        Console.Write("Выберите действие [0-4]: ");

        var choice = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(choice) || choice == "0") return;

        switch (choice)
        {
            case "1":
                isEnabled = !isEnabled;
                SaveUserActionsAuditSettings(webPath, workerPath, isEnabled, logAdmin, interval, retained, maxMb);
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"\nСтатус журнала изменён на: {(isEnabled ? "ВКЛЮЧЕНО" : "ОТКЛЮЧЕНО")}.");
                Console.ResetColor();
                Thread.Sleep(900);
                break;
            case "2":
                logAdmin = !logAdmin;
                SaveUserActionsAuditSettings(webPath, workerPath, isEnabled, logAdmin, interval, retained, maxMb);
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"\nЛогирование действий Администратора: {(logAdmin ? "ВКЛЮЧЕНО" : "ОТКЛЮЧЕНО (действия админов не пишутся)")}.");
                Console.ResetColor();
                Thread.Sleep(900);
                break;
            case "3":
                Console.WriteLine("\nВыберите интервал ротации:");
                Console.WriteLine("  1. Day   — Ежесуточно (рекомендуется)");
                Console.WriteLine("  2. Hour  — Ежечасно");
                Console.WriteLine("  3. Month — Ежемесячно");
                Console.WriteLine("  4. None  — Без ротации по дате");
                Console.Write("Выбор [1-4]: ");
                var intChoice = Console.ReadLine()?.Trim();
                interval = intChoice switch
                {
                    "1" => "Day",
                    "2" => "Hour",
                    "3" => "Month",
                    "4" => "None",
                    _ => interval
                };
                SaveUserActionsAuditSettings(webPath, workerPath, isEnabled, logAdmin, interval, retained, maxMb);
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"\nИнтервал ротации сохранён: {interval}.");
                Console.ResetColor();
                Thread.Sleep(900);
                break;
            case "4":
                Console.Write($"\nСколько файлов архива хранить [1-365] (текущее {retained}): ");
                if (int.TryParse(Console.ReadLine()?.Trim(), out int r) && r >= 1 && r <= 365)
                    retained = r;
                Console.Write($"Макс. размер файла в МБ [0-1000] (0 - без лимита, текущее {maxMb}): ");
                if (int.TryParse(Console.ReadLine()?.Trim(), out int m) && m >= 0 && m <= 1000)
                    maxMb = m;

                SaveUserActionsAuditSettings(webPath, workerPath, isEnabled, logAdmin, interval, retained, maxMb);
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"\nПараметры ротации сохранены (лимит файлов: {retained}, размер: {maxMb} МБ).");
                Console.ResetColor();
                Thread.Sleep(1000);
                break;
        }
    }
}

static void SaveUserActionsAuditSettings(string webPath, string workerPath, bool isEnabled, bool logAdmin, string interval, int retained, int maxMb)
{
    var paths = new List<string> { webPath, workerPath };
    string repoRoot = FindRepoRoot(AppDomain.CurrentDomain.BaseDirectory) ?? Directory.GetCurrentDirectory();
    paths.Add(Path.Combine(repoRoot, "src", "DocumentControl.Web", "bin", "Debug", "net8.0", "appsettings.json"));
    paths.Add(Path.Combine(repoRoot, "src", "DocumentControl.Worker", "bin", "Debug", "net8.0", "appsettings.json"));

    foreach (string path in paths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
    {
        try
        {
            var doc = JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? new JsonObject();
            var auditObj = doc["UserActionsLog"]?.AsObject() ?? new JsonObject();
            auditObj["IsEnabled"] = isEnabled;
            auditObj["LogAdminActions"] = logAdmin;
            auditObj["RollingInterval"] = interval;
            auditObj["RetainedFileCountLimit"] = retained;
            auditObj["FileSizeLimitMb"] = maxMb;
            auditObj["FileName"] = "user_actions.log";
            doc["UserActionsLog"] = auditObj;

            var options = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(path, doc.ToJsonString(options), Encoding.UTF8);
        }
        catch { }
    }
}

// ══════════════════════════════════════════════════════════════════════
// ВСПОМОГАТЕЛЬНЫЕ МЕТОДЫ И УТИЛИТЫ
// ══════════════════════════════════════════════════════════════════════
static void Pause()
{
    Console.WriteLine();
    Console.WriteLine("Нажмите Enter для продолжения...");
    Console.ReadLine();
}

static void UpdateOutputRoot(string path, string outputRoot)
{
    UpdateConfig(path, doc =>
    {
        if (doc["Storage"] == null)
            doc["Storage"] = new JsonObject();

        doc["Storage"]!["OutputRoot"] = outputRoot;
    });
}

static void AddAllowedRootDirect(string path, string newRoot)
{
    UpdateConfig(path, doc =>
    {
        if (doc["Security"] == null)
            doc["Security"] = new JsonObject();

        if (doc["Security"]!["AllowedRoots"] is not JsonArray roots)
        {
            roots = new JsonArray();
            doc["Security"]!["AllowedRoots"] = roots;
        }

        if (!roots.Any(r => string.Equals(r?.ToString(), newRoot, StringComparison.OrdinalIgnoreCase)))
        {
            roots.Add(JsonValue.Create(newRoot));
        }
    });
}

static JsonObject? GetStampConfig(string path)
{
    if (!File.Exists(path)) return null;
    try
    {
        var doc = JsonNode.Parse(File.ReadAllText(path));
        return doc?["StampOptions"]?.AsObject();
    }
    catch { return null; }
}

static void UpdateStampConfig(string webPath, string workerPath, Action<JsonObject> updater)
{
    void UpdateFile(string path) => UpdateConfig(path, doc =>
    {
        if (doc["StampOptions"] is not JsonObject stampObj)
        {
            stampObj = new JsonObject();
            doc["StampOptions"] = stampObj;
        }
        updater(stampObj);
    });

    UpdateFile(webPath);
    UpdateFile(workerPath);
}

static void UpdateConfig(string path, Action<JsonNode> updater)
{
    if (!File.Exists(path)) return;
    try
    {
        string realPath = path;
        try
        {
            var linkTarget = new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true);
            if (linkTarget != null && File.Exists(linkTarget.FullName))
                realPath = linkTarget.FullName;
        }
        catch { }

        var node = JsonNode.Parse(File.ReadAllText(realPath));
        if (node != null)
        {
            updater(node);
            using (var stream = File.Create(realPath))
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                node.WriteTo(writer);
                writer.Flush();
            }

            if (OperatingSystem.IsLinux() && Directory.Exists("/var/lib/doccontrol"))
            {
                TryChownToServiceUser(realPath);
            }
        }
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"Ошибка обновления конфига: {ex.Message}");
        Console.ResetColor();
    }
}

static string? FindRepoRoot(string startDir)
{
    var current = new DirectoryInfo(startDir);
    while (current != null)
    {
        if (File.Exists(Path.Combine(current.FullName, "DocumentControlSystem.slnx")) ||
            File.Exists(Path.Combine(current.FullName, "DocumentControlSystem.sln")) ||
            Directory.Exists(Path.Combine(current.FullName, "src", "DocumentControl.Web")))
            return current.FullName;
        current = current.Parent;
    }
    return null;
}

static bool TryResolveMasterDeployPaths(string candidateRoot, out string deployRoot, out string webConfig, out string workerConfig)
{
    deployRoot = "";
    webConfig = "";
    workerConfig = "";
    if (string.IsNullOrWhiteSpace(candidateRoot) || !Directory.Exists(candidateRoot))
        return false;

    string full = Path.GetFullPath(candidateRoot);
    string? webDir = Directory.Exists(Path.Combine(full, "web"))
        ? Path.Combine(full, "web")
        : Directory.Exists(Path.Combine(full, "Web"))
            ? Path.Combine(full, "Web")
            : null;

    string? workerDir = Directory.Exists(Path.Combine(full, "worker"))
        ? Path.Combine(full, "worker")
        : Directory.Exists(Path.Combine(full, "Worker"))
            ? Path.Combine(full, "Worker")
            : null;

    if (webDir == null && workerDir == null)
        return false;

    bool hasPublishedArtifacts =
        (webDir != null && (File.Exists(Path.Combine(webDir, "DocumentControl.Web.dll")) || File.Exists(Path.Combine(webDir, "appsettings.json")))) ||
        (workerDir != null && (File.Exists(Path.Combine(workerDir, "DocumentControl.Worker.dll")) || File.Exists(Path.Combine(workerDir, "appsettings.json"))));

    if (!hasPublishedArtifacts)
        return false;

    deployRoot = full;
    string defaultWebSub = OperatingSystem.IsWindows() ? "Web" : "web";
    string defaultWorkerSub = OperatingSystem.IsWindows() ? "Worker" : "worker";
    webConfig = Path.Combine(webDir ?? Path.Combine(full, defaultWebSub), "appsettings.json");
    workerConfig = Path.Combine(workerDir ?? Path.Combine(full, defaultWorkerSub), "appsettings.json");
    return true;
}

static void TryChownToServiceUser(string path)
{
    if (OperatingSystem.IsWindows())
        return;
    try
    {
        var psi = new System.Diagnostics.ProcessStartInfo("chown")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("doccontrol:doccontrol");
        psi.ArgumentList.Add(path);
        using var p = System.Diagnostics.Process.Start(psi);
        p?.WaitForExit(5000);
    }
    catch { }
}

static (string RootDir, string WebSettingsPath, string WorkerSettingsPath) ResolveMasterConfiguratorLayout(string startBaseDir)
{
    // 1. Explicit deployed directory override from rev-dcs CLI
    string? envDeploy = Environment.GetEnvironmentVariable("DCS_MASTER_DEPLOY_DIR");
    if (!string.IsNullOrWhiteSpace(envDeploy) &&
        TryResolveMasterDeployPaths(envDeploy, out string dRoot, out string dWeb, out string dWorker))
    {
        return (dRoot, dWeb, dWorker);
    }

    // 2. Running directly from published Configurator folder (<DeployRoot>/configurator or <DeployRoot>/Configurator)
    string trimmedBase = startBaseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    string? baseParent = Path.GetDirectoryName(trimmedBase);
    if (TryResolveMasterDeployPaths(trimmedBase, out dRoot, out dWeb, out dWorker))
        return (dRoot, dWeb, dWorker);
    if (!string.IsNullOrEmpty(baseParent) &&
        TryResolveMasterDeployPaths(baseParent, out dRoot, out dWeb, out dWorker))
    {
        return (dRoot, dWeb, dWorker);
    }

    // 3. Explicit repo root override or source repository layout
    string? envRepo = Environment.GetEnvironmentVariable("DCS_MASTER_ROOT");
    string? foundRepo = (!string.IsNullOrWhiteSpace(envRepo) ? FindRepoRoot(envRepo) : null)
        ?? FindRepoRoot(startBaseDir)
        ?? FindRepoRoot(Directory.GetCurrentDirectory());

    if (!string.IsNullOrEmpty(foundRepo))
    {
        return (
            foundRepo,
            Path.Combine(foundRepo, "src", "DocumentControl.Web", "appsettings.json"),
            Path.Combine(foundRepo, "src", "DocumentControl.Worker", "appsettings.json")
        );
    }

    // 4. Current directory or standard OS deployment paths (/opt/doccontrol, C:\DocControl)
    string[] fallbackDeployDirs = OperatingSystem.IsWindows()
        ? [Directory.GetCurrentDirectory(), @"C:\DocControl", @"C:\Program Files\DocControl"]
        : [Directory.GetCurrentDirectory(), "/opt/doccontrol"];

    foreach (var candidate in fallbackDeployDirs)
    {
        if (TryResolveMasterDeployPaths(candidate, out dRoot, out dWeb, out dWorker))
            return (dRoot, dWeb, dWorker);
    }

    string fallbackRoot = Directory.GetCurrentDirectory();
    return (
        fallbackRoot,
        Path.Combine(fallbackRoot, "src", "DocumentControl.Web", "appsettings.json"),
        Path.Combine(fallbackRoot, "src", "DocumentControl.Worker", "appsettings.json")
    );
}

static List<(string AdapterName, string Ip)> GetActiveIpAddresses()
{
    var list = new List<(string AdapterName, string Ip)>();
    try
    {
        foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                continue;
            if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                continue;

            foreach (var u in ni.GetIPProperties().UnicastAddresses)
            {
                if (u.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    list.Add((ni.Name, u.Address.ToString()));
                }
            }
        }
    }
    catch { }
    return list;
}

// ══════════════════════════════════════════════════════════════════════
// 7. УПРАВЛЕНИЕ УЗЛАМИ ВЕРИФИКАТОРА (nodes.json)
// ══════════════════════════════════════════════════════════════════════
static void MenuVerifierNodes(string repoRoot, string webSettingsPath, string workerSettingsPath)
{
    var targetPaths = ResolveAllConfiguratorNodesPaths(repoRoot, webSettingsPath, workerSettingsPath);
    string primaryPath = targetPaths.FirstOrDefault(File.Exists)
        ?? targetPaths.First();

    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("    УПРАВЛЕНИЕ EDGE-УЗЛАМИ ВЕРИФИКАЦИИ (nodes.json)            ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        var nodes = LoadVerifierNodes(primaryPath);
        Console.WriteLine($"  Файл конфигурации : {primaryPath}");
        Console.WriteLine($"  Сконфигурировано узлов: {nodes.Count}");
        Console.WriteLine();

        if (nodes.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("  (Список узлов пуст. Добавьте первый узел для синхронизации)");
            Console.ResetColor();
        }
        else
        {
            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                string id = n?["Id"]?.ToString() ?? "unknown";
                string name = n?["Name"]?.ToString() ?? "";
                string url = n?["BaseUrl"]?.ToString() ?? "";
                bool enabled = n?["IsEnabled"]?.GetValue<bool>() ?? true;
                string syncTok = n?["RouteToken"]?.ToString() ?? "";
                string hltTok = n?["HealthRouteToken"]?.ToString() ?? "";

                Console.ForegroundColor = enabled ? ConsoleColor.Green : ConsoleColor.DarkGray;
                Console.Write($"  [{i + 1}] ");
                Console.ForegroundColor = ConsoleColor.White;
                Console.Write($"{name} ");
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.Write($"({id})");
                Console.WriteLine();

                Console.ResetColor();
                Console.WriteLine($"      URL            : {url}");
                Console.WriteLine($"      Статус         : {(enabled ? "ВКЛЮЧЕН" : "ВЫКЛЮЧЕН")}");
                Console.WriteLine($"      Sync Маршрут   : /api/v1/sync-{syncTok}");
                Console.WriteLine($"      Health Маршрут : /api/v1/health-{hltTok}");
                Console.WriteLine();
            }
        }

        Console.WriteLine("  1. ➕ Добавить новый узел верификатора");
        Console.WriteLine("  2. ✏️ Редактировать параметры узла");
        Console.WriteLine("  3. 🔌 Включить / Выключить узел (временно отключить синхронизацию)");
        Console.WriteLine("  4. 🗑️ Удалить узел из конфигурации");
        Console.WriteLine("  5. ⚡ Проверить доступность узла (Health Check пинг)");
        Console.WriteLine("  6. 🔄 Принудительно синхронизировать все версии на узел (Full Resync)");
        Console.WriteLine("  7. 🔑 Мастер-ключ Ed25519 (просмотр и экспорт публичного ключа для нод)");
        Console.WriteLine("  0. 🔙 Назад в главное меню");
        Console.WriteLine();
        Console.Write("Выберите действие [0-7]: ");

        var choice = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(choice) || choice == "0") return;

        switch (choice)
        {
            case "1":
                AddNewNode(targetPaths, primaryPath);
                Pause();
                break;

            case "2":
                EditNode(targetPaths, primaryPath);
                Pause();
                break;

            case "3":
                ToggleNodeEnabled(targetPaths, primaryPath);
                Pause();
                break;

            case "4":
                DeleteNode(targetPaths, primaryPath);
                Pause();
                break;

            case "5":
                TestNodeHealth(primaryPath);
                Pause();
                break;

            case "6":
                PerformFullResyncToNode(repoRoot, primaryPath, webSettingsPath, workerSettingsPath);
                Pause();
                break;

            case "7":
                ShowMasterKeyManagement(repoRoot, webSettingsPath, workerSettingsPath);
                break;

            default:
                break;
        }
    }
}

static List<string> ResolveAllConfiguratorNodesPaths(string repoRoot, string webSettingsPath, string workerSettingsPath)
{
    var paths = new List<string>();

    string? webDir = Path.GetDirectoryName(webSettingsPath);
    string? workerDir = Path.GetDirectoryName(workerSettingsPath);
    if (!string.IsNullOrEmpty(webDir))
        paths.Add(Path.Combine(webDir, "nodes.json"));
    if (!string.IsNullOrEmpty(workerDir))
        paths.Add(Path.Combine(workerDir, "nodes.json"));

    if (OperatingSystem.IsLinux() && File.Exists("/etc/doccontrol/nodes.json") && string.IsNullOrEmpty(FindRepoRoot(repoRoot)))
        paths.Insert(0, "/etc/doccontrol/nodes.json");

    string webBinNodes = Path.Combine(repoRoot, "src", "DocumentControl.Web", "bin", "Debug", "net8.0", "nodes.json");
    if (File.Exists(webBinNodes)) paths.Add(webBinNodes);

    string workerBinNodes = Path.Combine(repoRoot, "src", "DocumentControl.Worker", "bin", "Debug", "net8.0", "nodes.json");
    if (File.Exists(workerBinNodes)) paths.Add(workerBinNodes);

    string rootNodes = Path.Combine(repoRoot, "nodes.json");
    if (File.Exists(rootNodes)) paths.Add(rootNodes);

    string baseNodes = Path.Combine(AppContext.BaseDirectory, "nodes.json");
    if (File.Exists(baseNodes)) paths.Add(baseNodes);

    // Deduplicate paths (including symlinks such as /opt/doccontrol/web/nodes.json -> /etc/doccontrol/nodes.json)
    var uniqueTargets = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    var result = new List<string>();
    foreach (var p in paths)
    {
        try
        {
            string resolved = Path.GetFullPath(p);
            if (File.Exists(resolved))
            {
                var fi = new FileInfo(resolved);
                if (fi.LinkTarget != null)
                {
                    var targetInfo = fi.ResolveLinkTarget(returnFinalTarget: true);
                    if (targetInfo != null)
                        resolved = targetInfo.FullName;
                }
            }

            if (uniqueTargets.Add(resolved))
                result.Add(p);
        }
        catch
        {
            if (uniqueTargets.Add(p))
                result.Add(p);
        }
    }

    return result;
}

static JsonArray LoadVerifierNodes(string path)
{
    if (!File.Exists(path)) return new JsonArray();
    try
    {
        var doc = JsonNode.Parse(File.ReadAllText(path));
        var array = doc?["VerifierNodes"]?.AsArray();
        if (array == null) return new JsonArray();
        return JsonNode.Parse(array.ToJsonString())?.AsArray() ?? new JsonArray();
    }
    catch
    {
        return new JsonArray();
    }
}

static void SaveVerifierNodes(List<string> paths, JsonArray nodes)
{
    var clonedNodes = JsonNode.Parse(nodes.ToJsonString())?.AsArray() ?? new JsonArray();
    var root = new JsonObject
    {
        ["VerifierNodes"] = clonedNodes
    };

    var opts = new JsonSerializerOptions { WriteIndented = true };
    string json = root.ToJsonString(opts);

    foreach (var p in paths)
    {
        try
        {
            string? dir = Path.GetDirectoryName(p);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(p, json, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Ошибка записи в {p}: {ex.Message}");
            Console.ResetColor();
        }
    }

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine("[OK] nodes.json обновлен во всех проектах (Web и Worker подхватят изменения на лету без перезапуска).");
    Console.ResetColor();
}

static void AddNewNode(List<string> targetPaths, string primaryPath)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── Добавление нового узла верификатора ───");
    Console.ResetColor();

    Console.Write("Уникальный ID узла (напр. edge-node-1) [edge-default]: ");
    var id = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(id)) id = "edge-default";

    Console.Write("Отображаемое имя узла (напр. Узел площадки №1) [Edge Verifier]: ");
    var name = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(name)) name = "Edge Verifier";

    Console.Write("Базовый URL узла (напр. http://127.0.0.1:5100 или https://verify.company.ru): ");
    var url = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(url))
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[-] Ошибка: URL не может быть пустым.");
        Console.ResetColor();
        return;
    }

    if (!Uri.TryCreate(url, UriKind.Absolute, out var parsedUri) ||
        (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[-] Ошибка: введите корректный абсолютный HTTP или HTTPS URL.");
        Console.ResetColor();
        return;
    }

    Console.Write("Сгенерировать безопасные случайные токены автоматически? (y/n) [y]: ");
    var genChoice = Console.ReadLine()?.Trim().ToLowerInvariant();
    bool autoGen = string.IsNullOrEmpty(genChoice) || genChoice == "y" || genChoice == "д";

    string syncToken;
    string healthToken;

    if (autoGen)
    {
        syncToken = "sec-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        healthToken = "hlt-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        Console.WriteLine($"  Сгенерирован Sync RouteToken   : {syncToken}");
        Console.WriteLine($"  Сгенерирован Health RouteToken : {healthToken}");
    }
    else
    {
        Console.Write("Введите Sync RouteToken узла: ");
        syncToken = Console.ReadLine()?.Trim() ?? "";

        Console.Write("Введите Health RouteToken узла: ");
        healthToken = Console.ReadLine()?.Trim() ?? "";
    }

    var nodes = LoadVerifierNodes(primaryPath);

    // 1. Check if Name already exists on another node (forbid duplicate node names)
    foreach (var existing in nodes)
    {
        string existingName = existing?["Name"]?.ToString() ?? "";
        string existingId = existing?["Id"]?.ToString() ?? "";
        if (string.Equals(existingName, name, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(existingId, id, StringComparison.OrdinalIgnoreCase))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Ошибка: узел с именем '{name}' уже существует (ID: '{existingId}'). Имена узлов должны быть уникальными!");
            Console.ResetColor();
            return;
        }
    }

    // 2. Check if ID already exists
    foreach (var existing in nodes)
    {
        if (string.Equals(existing?["Id"]?.ToString(), id, StringComparison.OrdinalIgnoreCase))
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[!] Предупреждение: узел с ID '{id}' уже существует. Обновляем параметры.");
            Console.ResetColor();
            nodes.Remove(existing);
            break;
        }
    }

    var newNode = new JsonObject
    {
        ["Id"] = id,
        ["Name"] = name,
        ["BaseUrl"] = url.TrimEnd('/'),
        ["RouteToken"] = syncToken,
        ["HealthRouteToken"] = healthToken,
        ["IsEnabled"] = true,
        ["TimeoutSeconds"] = 10
    };

    nodes.Add(newNode);
    SaveVerifierNodes(targetPaths, nodes);

    Console.WriteLine();
    Console.ForegroundColor = ConsoleColor.Yellow;
    Console.WriteLine("[ВАЖНО] Убедитесь, что на целевом узле в appsettings.json заданы ТЕ ЖЕ токены:");
    Console.WriteLine($"  Sync:RouteToken       = {syncToken}");
    Console.WriteLine($"  Sync:HealthRouteToken = {healthToken}");
    Console.ResetColor();
}

static void EditNode(List<string> targetPaths, string primaryPath)
{
    var nodes = LoadVerifierNodes(primaryPath);
    if (nodes.Count == 0) return;

    Console.Write($"\nВведите номер узла для редактирования [1-{nodes.Count}]: ");
    if (!int.TryParse(Console.ReadLine()?.Trim(), out int idx) || idx < 1 || idx > nodes.Count) return;

    var node = nodes[idx - 1] as JsonObject;
    if (node == null) return;

    string currentName = node["Name"]?.ToString() ?? "";
    string currentUrl = node["BaseUrl"]?.ToString() ?? "";
    string currentSync = node["RouteToken"]?.ToString() ?? "";
    string currentHealth = node["HealthRouteToken"]?.ToString() ?? "";
    int currentTimeout = int.TryParse(node["TimeoutSeconds"]?.ToString(), out var to) ? to : 10;

    Console.Write($"Имя узла [{currentName}]: ");
    var name = Console.ReadLine()?.Trim();
    if (!string.IsNullOrWhiteSpace(name))
    {
        // Check uniqueness against other nodes
        bool duplicateName = false;
        string dupId = "";
        for (int i = 0; i < nodes.Count; i++)
        {
            if (i == idx - 1) continue;
            string otherName = nodes[i]?["Name"]?.ToString() ?? "";
            if (string.Equals(otherName, name, StringComparison.OrdinalIgnoreCase))
            {
                duplicateName = true;
                dupId = nodes[i]?["Id"]?.ToString() ?? "";
                break;
            }
        }

        if (duplicateName)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Ошибка: узел с именем '{name}' уже существует (ID: '{dupId}')! Имена узлов должны быть уникальными.");
            Console.ResetColor();
            return;
        }

        node["Name"] = name;
    }

    Console.Write($"BaseUrl [{currentUrl}]: ");
    var url = Console.ReadLine()?.Trim();
    if (!string.IsNullOrWhiteSpace(url)) node["BaseUrl"] = url.TrimEnd('/');

    Console.Write($"Sync RouteToken [{currentSync}]: ");
    var syncTok = Console.ReadLine()?.Trim();
    if (!string.IsNullOrWhiteSpace(syncTok)) node["RouteToken"] = syncTok;

    Console.Write($"Health RouteToken [{currentHealth}]: ");
    var hltTok = Console.ReadLine()?.Trim();
    if (!string.IsNullOrWhiteSpace(hltTok)) node["HealthRouteToken"] = hltTok;

    Console.Write($"Таймаут (сек) [{currentTimeout}]: ");
    if (int.TryParse(Console.ReadLine()?.Trim(), out int newTo) && newTo > 0)
        node["TimeoutSeconds"] = newTo;

    SaveVerifierNodes(targetPaths, nodes);
}

static void ToggleNodeEnabled(List<string> targetPaths, string primaryPath)
{
    var nodes = LoadVerifierNodes(primaryPath);
    if (nodes.Count == 0) return;

    Console.Write($"\nВведите номер узла для переключения статуса [1-{nodes.Count}]: ");
    if (!int.TryParse(Console.ReadLine()?.Trim(), out int idx) || idx < 1 || idx > nodes.Count) return;

    var node = nodes[idx - 1] as JsonObject;
    if (node == null) return;

    bool current = node["IsEnabled"]?.GetValue<bool>() ?? true;
    node["IsEnabled"] = !current;

    SaveVerifierNodes(targetPaths, nodes);
    Console.WriteLine($"[OK] Статус узла '{node["Name"]}' изменен на: {(!current ? "ВКЛЮЧЕН" : "ВЫКЛЮЧЕН")}");
}

static void DeleteNode(List<string> targetPaths, string primaryPath)
{
    var nodes = LoadVerifierNodes(primaryPath);
    if (nodes.Count == 0) return;

    Console.Write($"\nВведите номер узла для удаления [1-{nodes.Count}]: ");
    if (!int.TryParse(Console.ReadLine()?.Trim(), out int idx) || idx < 1 || idx > nodes.Count) return;

    var node = nodes[idx - 1];
    string name = node?["Name"]?.ToString() ?? "узел";

    Console.Write($"Вы уверены, что хотите удалить узел '{name}'? (y/n): ");
    var confirm = Console.ReadLine()?.Trim().ToLowerInvariant();
    if (confirm == "y" || confirm == "д")
    {
        nodes.RemoveAt(idx - 1);
        SaveVerifierNodes(targetPaths, nodes);
        Console.WriteLine($"[OK] Узел '{name}' удален.");
    }
}

static void TestNodeHealth(string primaryPath)
{
    var nodes = LoadVerifierNodes(primaryPath);
    if (nodes.Count == 0) return;

    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── ⚡ Тестирование доступности узлов верификатора (Health Check) ───");
    Console.ResetColor();

    using var client = new HttpClient();
    client.Timeout = TimeSpan.FromSeconds(5);

    for (int i = 0; i < nodes.Count; i++)
    {
        var n = nodes[i];
        string id = n?["Id"]?.ToString() ?? "";
        string name = n?["Name"]?.ToString() ?? "";
        string baseUrl = n?["BaseUrl"]?.ToString() ?? "";
        string healthToken = n?["HealthRouteToken"]?.ToString() ?? "";
        bool enabled = n?["IsEnabled"]?.GetValue<bool>() ?? true;

        if (!enabled)
        {
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine($"  [{i + 1}] {name} ({id}): ВЫКЛЮЧЕН в конфигурации. Пропуск.");
            Console.ResetColor();
            continue;
        }

        string url = $"{baseUrl.TrimEnd('/')}/api/v1/health-{healthToken}";
        Console.Write($"  [{i + 1}] Проверка {name} ({url})... ");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var response = client.GetAsync(url).GetAwaiter().GetResult();
            sw.Stop();

            if (response.IsSuccessStatusCode)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"[OK] 200 OK ({sw.ElapsedMilliseconds} мс) — доступен и активен!");
                Console.ResetColor();
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[FAIL] HTTP {(int)response.StatusCode} ({sw.ElapsedMilliseconds} мс) — отказ!");
                Console.ResetColor();
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[FAIL] Ошибка соединения ({sw.ElapsedMilliseconds} мс): {ex.Message}");
            Console.ResetColor();
        }
    }
}

static void PerformFullResyncToNode(string repoRoot, string primaryPath, string webSettingsPath, string workerSettingsPath)
{
    var nodes = LoadVerifierNodes(primaryPath);
    if (nodes.Count == 0)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("\n[!] Список узлов пуст. Добавьте узел перед синхронизацией.");
        Console.ResetColor();
        return;
    }

    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── 🔄 Принудительная синхронизация базы данных на узел (Full Resync) ───");
    Console.ResetColor();

    for (int i = 0; i < nodes.Count; i++)
    {
        var n = nodes[i];
        string id = n?["Id"]?.ToString() ?? "";
        string name = n?["Name"]?.ToString() ?? "";
        string url = n?["BaseUrl"]?.ToString() ?? "";
        bool enabled = n?["IsEnabled"]?.GetValue<bool>() ?? true;
        Console.WriteLine($"  [{i + 1}] {name} ({id}) — {url} [{(enabled ? "ВКЛ" : "ВЫКЛ")}]");
    }

    Console.Write($"\nВыберите номер узла для синхронизации [1-{nodes.Count}] (или 0 для отмены): ");
    if (!int.TryParse(Console.ReadLine()?.Trim(), out int idx) || idx < 1 || idx > nodes.Count) return;

    var targetNode = nodes[idx - 1];
    string targetId = targetNode?["Id"]?.ToString() ?? "";
    string targetName = targetNode?["Name"]?.ToString() ?? "";
    string targetUrl = targetNode?["BaseUrl"]?.ToString() ?? "";
    string targetRouteToken = targetNode?["RouteToken"]?.ToString() ?? "";
    bool isEnabled = targetNode?["IsEnabled"]?.GetValue<bool>() ?? true;

    if (!isEnabled)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"[-] Узел '{targetName}' отключен в конфигурации. Включите его перед синхронизацией.");
        Console.ResetColor();
        return;
    }

    // 1. Resolve master key
    string absKeyPath = ResolveMasterKeyPath(repoRoot, webSettingsPath, workerSettingsPath);

    if (!File.Exists(absKeyPath))
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Ошибка: файл приватного ключа не найден ({absKeyPath}).");
        Console.WriteLine("    Сначала сгенерируйте мастер-ключ в меню управления ключами.");
        Console.ResetColor();
        return;
    }

    byte[] seed;
    try
    {
        byte[] raw = File.ReadAllBytes(absKeyPath);
        if (raw.Length == 32) seed = raw;
        else
        {
            string txt = Encoding.UTF8.GetString(raw).Trim('\uFEFF', ' ', '\r', '\n', '\t');
            seed = txt.Length == 64 ? Convert.FromHexString(txt) : Convert.FromBase64String(txt);
        }
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Ошибка чтения мастер-ключа: {ex.Message}");
        Console.ResetColor();
        return;
    }

    // 2. Resolve database path
    string dbPath = ResolveDatabasePath(repoRoot, webSettingsPath, workerSettingsPath);

    if (!File.Exists(dbPath))
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Ошибка: файл БД не найден ({dbPath}).");
        Console.ResetColor();
        return;
    }

    Console.WriteLine($"\n[1/3] Чтение актуальных и архивных версий из БД ({dbPath})...");
    var optionsBuilder = new DbContextOptionsBuilder<AppDbContext>();
    optionsBuilder.UseSqlite($"Data Source={dbPath}");
    using var db = new AppDbContext(optionsBuilder.Options);

    var versions = db.Versions
        .AsNoTracking()
        .Where(v => v.Status == DocumentControl.Domain.Enums.VersionStatus.Actual ||
                    v.Status == DocumentControl.Domain.Enums.VersionStatus.Obsolete ||
                    v.Status == DocumentControl.Domain.Enums.VersionStatus.Canceled)
        .OrderBy(v => v.Id)
        .ToList();

    var packages = db.Packages
        .AsNoTracking()
        .ToDictionary(p => p.PackageId, p => p.Name);

    Console.WriteLine($"      Найдено версий для синхронизации: {versions.Count}");
    if (versions.Count == 0)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("      (В БД пока нет версий со статусом Actual или Obsolete. Нечего отправлять).");
        Console.ResetColor();
        return;
    }

    Console.WriteLine($"[2/3] Подготовка подписанных пакетов и отправка на {targetUrl}...");
    var privKeyParams = new Ed25519PrivateKeyParameters(seed, 0);
    var signer = new Org.BouncyCastle.Crypto.Signers.Ed25519Signer();

    using var http = new HttpClient();
    http.Timeout = TimeSpan.FromSeconds(15);

    int batchSize = 500;
    int sentCount = 0;
    var totalSw = System.Diagnostics.Stopwatch.StartNew();

    for (int offset = 0; offset < versions.Count; offset += batchSize)
    {
        var batch = versions.Skip(offset).Take(batchSize).ToList();
        var items = batch.Select(v =>
        {
            string pkgName = packages.TryGetValue(v.PackageId, out var name) ? name : v.PackageId.ToString();
            int edgeStatus = v.Status switch
            {
                DocumentControl.Domain.Enums.VersionStatus.Actual   => 1,
                DocumentControl.Domain.Enums.VersionStatus.Canceled => 4,
                _                                                   => 2
            };

            int? supersededBy = null;
            if (v.Status == DocumentControl.Domain.Enums.VersionStatus.Obsolete ||
                v.Status == DocumentControl.Domain.Enums.VersionStatus.Canceled)
            {
                var newer = versions
                    .Where(n => n.PackageId == v.PackageId && n.SequenceNumber > v.SequenceNumber)
                    .OrderBy(n => n.SequenceNumber)
                    .FirstOrDefault();
                supersededBy = newer?.Id;
            }

            return new
            {
                id = v.Id,
                packageName = pkgName,
                sequenceNumber = v.SequenceNumber,
                rawSourceName = v.RawSourceName,
                isFolder = v.IsFolder,
                status = edgeStatus,
                publishedAt = v.PublishedAt,
                obsoletedAt = v.ObsoletedAt,
                supersededById = supersededBy,
                fileHashSha256 = v.FileHashSha256,
                fileSizeBytes = v.FileSizeBytes,
                note = v.Note
            };
        }).ToArray();

        var payload = new { versions = items };
        var jsonOpts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        string bodyJson = JsonSerializer.Serialize(payload, jsonOpts);
        string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        string nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

        // Canonical payload "{timestamp}:{nonce}:{body}"
        string canonical = $"{timestamp}:{nonce}:{bodyJson}";
        byte[] canonicalBytes = Encoding.UTF8.GetBytes(canonical);

        signer.Init(true, privKeyParams);
        signer.BlockUpdate(canonicalBytes, 0, canonicalBytes.Length);
        byte[] sigBytes = signer.GenerateSignature();
        string signature = Convert.ToHexString(sigBytes).ToLowerInvariant();

        string syncUrl = $"{targetUrl.TrimEnd('/')}/api/v1/sync-{targetRouteToken}";
        using var req = new HttpRequestMessage(HttpMethod.Post, syncUrl)
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("X-DCS-Timestamp", timestamp);
        req.Headers.TryAddWithoutValidation("X-DCS-Nonce", nonce);
        req.Headers.TryAddWithoutValidation("X-DCS-Signature", signature);

        var batchSw = System.Diagnostics.Stopwatch.StartNew();
        var resp = http.SendAsync(req).GetAwaiter().GetResult();
        batchSw.Stop();

        if (resp.IsSuccessStatusCode)
        {
            string respContent = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            sentCount += items.Length;
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"      Пакет {offset / batchSize + 1}: {items.Length} версий отправлено успешно ({batchSw.ElapsedMilliseconds} мс). Ответ: {respContent}");
            Console.ResetColor();
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"      [-] Ошибка отправки пакета: HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
            Console.ResetColor();
            return;
        }
    }
    totalSw.Stop();

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"\n[3/3] [УСПЕХ] Синхронизация завершена! Всего отправлено версий: {sentCount} за {totalSw.ElapsedMilliseconds} мс.");
    Console.ResetColor();
}

// ══════════════════════════════════════════════════════════════════════
// 8. УПРАВЛЕНИЕ МАСТЕР-КЛЮЧОМ Ed25519 И ЭКСПОРТ ДЛЯ НОД
// ══════════════════════════════════════════════════════════════════════
static void ShowMasterKeyManagement(string repoRoot, string webSettingsPath, string workerSettingsPath)
{
    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("   🔑 УПРАВЛЕНИЕ МАСТЕР-КЛЮЧОМ DCS (Ed25519) И ЭКСПОРТ ДЛЯ НОД  ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        // 1. Resolve key path from config
        string configuredRelPath = "data/keys/dcs_master.key";
        string activeConfigPath = File.Exists(webSettingsPath) ? webSettingsPath : workerSettingsPath;
        if (File.Exists(activeConfigPath))
        {
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(activeConfigPath));
                var fromConfig = doc?["Security"]?["Ed25519"]?["PrivateKeyPath"]?.ToString()
                    ?? doc?["Sync"]?["PrivateKeyPath"]?.ToString()
                    ?? doc?["Security"]?["PrivateKeyPath"]?.ToString();
                if (!string.IsNullOrWhiteSpace(fromConfig))
                    configuredRelPath = fromConfig;
            }
            catch { }
        }
        string absoluteKeyPath = ResolveMasterKeyPath(repoRoot, webSettingsPath, workerSettingsPath);

        bool fileExists = File.Exists(absoluteKeyPath);
        bool permsValid = false;
        string permError = "";
        if (fileExists)
        {
            try
            {
                KeyPermissionValidator.Validate(absoluteKeyPath);
                permsValid = true;
            }
            catch (Exception ex)
            {
                permError = ex.Message;
            }
        }

        byte[]? pubKeyBytes = null;
        string pubHex = "";
        string pubB64 = "";
        string seedMasked = "";
        string readError = "";

        if (fileExists)
        {
            try
            {
                byte[] raw = File.ReadAllBytes(absoluteKeyPath);
                byte[] seed;
                if (raw.Length == 32)
                {
                    seed = raw;
                }
                else
                {
                    string txt = Encoding.UTF8.GetString(raw).Trim('\uFEFF', ' ', '\r', '\n', '\t');
                    if (txt.Length == 64)
                        seed = Convert.FromHexString(txt);
                    else if (txt.Length == 44)
                        seed = Convert.FromBase64String(txt);
                    else
                        throw new FormatException($"Длина содержимого файла ({txt.Length}) не соответствует 64 hex или 44 base64.");
                }

                if (seed.Length != 32)
                    throw new FormatException($"Размер seed не равен 32 байтам ({seed.Length}).");

                string fullHex = Convert.ToHexString(seed).ToLowerInvariant();
                seedMasked = $"{fullHex.Substring(0, 4)}...{fullHex.Substring(fullHex.Length - 4)} (32 байта, надежно скрыт)";

                var privParams = new Ed25519PrivateKeyParameters(seed, 0);
                var pubParams = privParams.GeneratePublicKey();
                pubKeyBytes = pubParams.GetEncoded();
                pubHex = Convert.ToHexString(pubKeyBytes).ToLowerInvariant();
                pubB64 = Convert.ToBase64String(pubKeyBytes);
            }
            catch (Exception ex)
            {
                readError = ex.Message;
            }
        }

        Console.WriteLine($"  Путь к приватному ключу : {absoluteKeyPath}");
        Console.Write("  Статус файла ключа      : ");
        if (!fileExists)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("[ОТСУТСТВУЕТ] — ключ еще не сгенерирован");
            Console.ResetColor();
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.Write("[СУЩЕСТВУЕТ] ");
            Console.ResetColor();

            if (permsValid)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("— Права защищены (OS ACL / chmod 600 соблюдены)");
                Console.ResetColor();
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"— ПРЕДУПРЕЖДЕНИЕ: {permError}");
                Console.ResetColor();
            }
        }

        if (fileExists && !string.IsNullOrEmpty(readError))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"  [!] Ошибка чтения ключа : {readError}");
            Console.ResetColor();
        }

        if (pubKeyBytes != null)
        {
            Console.WriteLine();
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("─── 📋 ПУБЛИЧНЫЙ КЛЮЧ DCS (для указания в Verifier: Sync:DcsPublicKey) ───");
            Console.ResetColor();
            Console.WriteLine($"  HEX (64 симв., рекомендуемый) : {pubHex}");
            Console.WriteLine($"  Base64 (44 симв.)              : {pubB64}");
            Console.WriteLine($"  Приватный seed (маска)         : {seedMasked}");
            Console.WriteLine();
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine("  [ПРИМЕЧАНИЕ]: Этот публичный ключ задается на каждом удаленном узле Верификатора");
            Console.WriteLine("  в его appsettings.json в секции \"Sync\": { \"DcsPublicKey\": \"<HEX>\" }.");
            Console.WriteLine("  Верификатор использует его для криптографической проверки подписи пакетов от Мастера.");
            Console.ResetColor();
        }

        Console.WriteLine();
        Console.WriteLine("  1. 📋 Скопировать публичный ключ (HEX) в буфер обмена");
        Console.WriteLine("  2. 💾 Экспортировать публичный ключ в файл (.key / .txt)");
        Console.WriteLine("  3. ⚡ Сгенерировать новый приватный мастер-ключ (с безопасными правами)");
        if (fileExists)
        {
            Console.WriteLine("  4. 🛡️ Принудительно выставить безопасные права доступа (NTFS ACL / chmod 600)");
        }
        Console.WriteLine("  5. 📂 Изменить путь к файлу мастер-ключа в appsettings.json");
        Console.WriteLine("  0. 🔙 Назад в меню узлов");
        Console.WriteLine();
        Console.Write("Выберите действие: ");

        var act = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(act) || act == "0") return;

        switch (act)
        {
            case "1":
                if (string.IsNullOrEmpty(pubHex))
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine("[-] Сначала создайте мастер-ключ (пункт 3).");
                    Console.ResetColor();
                }
                else
                {
                    CopyToClipboard(pubHex);
                }
                Pause();
                break;

            case "2":
                if (string.IsNullOrEmpty(pubHex))
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine("[-] Сначала создайте мастер-ключ (пункт 3).");
                    Console.ResetColor();
                }
                else
                {
                    ExportPublicKeyToFile(repoRoot, pubHex);
                }
                Pause();
                break;

            case "3":
                GenerateNewMasterKey(absoluteKeyPath, fileExists);
                Pause();
                break;

            case "4":
                if (fileExists)
                {
                    FixKeyPermissions(absoluteKeyPath);
                    Pause();
                }
                break;

            case "5":
                ChangeKeyPathInConfig(webSettingsPath, workerSettingsPath, configuredRelPath);
                Pause();
                break;

            default:
                break;
        }
    }
}

static void GenerateNewMasterKey(string keyPath, bool alreadyExists)
{
    if (alreadyExists)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("\n[ВНИМАНИЕ] Файл приватного ключа уже существует!");
        Console.WriteLine("Если вы сгенерируете новый ключ, все настроенные ранее узлы Верификатора");
        Console.WriteLine("перестанут принимать пакеты синхронизации до тех пор, пока им не пропишут новый DcsPublicKey.");
        Console.ResetColor();
        Console.Write("Вы действительно хотите перезаписать мастер-ключ? (y/n): ");
        var confirm = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (confirm != "y" && confirm != "д") return;
    }

    try
    {
        string? dir = Path.GetDirectoryName(keyPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        byte[] seed = new byte[32];
        using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
        {
            rng.GetBytes(seed);
        }

        string hex = Convert.ToHexString(seed).ToLowerInvariant();
        File.WriteAllBytes(keyPath, Encoding.UTF8.GetBytes(hex));

        // Enforce strict OS permissions immediately
        KeyPermissionValidator.SetSecureFilePermissions(keyPath);

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\n[OK] Новый мастер-ключ успешно создан: {keyPath}");
        Console.WriteLine("[OK] На файл установлены строгие права доступа (доступ только SYSTEM и текущему пользователю).");
        Console.ResetColor();
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"\n[-] Ошибка создания ключа: {ex.Message}");
        Console.ResetColor();
    }
}

static void FixKeyPermissions(string keyPath)
{
    try
    {
        KeyPermissionValidator.SetSecureFilePermissions(keyPath);
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\n[OK] Права доступа успешно обновлены для '{keyPath}'.");
        Console.WriteLine("  - Windows: наследование отключено, права даны строго SYSTEM и текущему пользователю.");
        Console.WriteLine("  - Linux: установлены права chmod 600 (rw-------).");
        Console.ResetColor();
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"\n[-] Ошибка установки прав: {ex.Message}");
        Console.ResetColor();
    }
}

static void ExportPublicKeyToFile(string repoRoot, string pubHex)
{
    string defaultExportDir = Path.Combine(repoRoot, "data", "keys");
    string defaultExportFile = Path.Combine(defaultExportDir, "dcs_public.key");

    Console.Write($"\nПуть для сохранения файла [{defaultExportFile}]: ");
    var input = Console.ReadLine()?.Trim();
    string targetPath = string.IsNullOrWhiteSpace(input) ? defaultExportFile : Path.GetFullPath(input);

    try
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllText(targetPath, pubHex, Encoding.UTF8);

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[OK] Публичный ключ сохранен в: {targetPath}");
        Console.WriteLine($"     Содержимое: {pubHex}");
        Console.ResetColor();
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Ошибка экспорта файла: {ex.Message}");
        Console.ResetColor();
    }
}

static void ChangeKeyPathInConfig(string webPath, string workerPath, string currentRelPath)
{
    Console.Write($"\nВведите новый относительный или абсолютный путь к приватному ключу [{currentRelPath}]: ");
    var input = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(input)) return;

    var configs = new[] { webPath, workerPath };
    foreach (var p in configs)
    {
        if (!File.Exists(p)) continue;
        try
        {
            UpdateConfig(p, root =>
            {
                var sec = root["Security"] as JsonObject;
                if (sec == null) { sec = new JsonObject(); root["Security"] = sec; }
                var ed = sec["Ed25519"] as JsonObject;
                if (ed == null) { ed = new JsonObject(); sec["Ed25519"] = ed; }
                ed["PrivateKeyPath"] = input;
            });
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"[OK] Обновлен {p}");
            Console.ResetColor();
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Ошибка обновления {p}: {ex.Message}");
            Console.ResetColor();
        }
    }
}

static void CopyToClipboard(string text)
{
    try
    {
        if (OperatingSystem.IsWindows())
        {
            var psi = new System.Diagnostics.ProcessStartInfo("clip.exe")
            {
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p != null)
            {
                using var sw = p.StandardInput;
                sw.Write(text);
                sw.Close();
                p.WaitForExit(1000);
            }
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("[OK] Публичный ключ скопирован в буфер обмена Windows!");
            Console.ResetColor();
            return;
        }
        else if (OperatingSystem.IsLinux())
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("wl-copy")
                {
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var p = System.Diagnostics.Process.Start(psi);
                if (p != null)
                {
                    using var sw = p.StandardInput;
                    sw.Write(text);
                    sw.Close();
                    p.WaitForExit(1000);
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine("[OK] Публичный ключ скопирован в буфер обмена (wl-copy)!");
                    Console.ResetColor();
                    return;
                }
            }
            catch { }

            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("xclip", "-selection clipboard")
                {
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var p = System.Diagnostics.Process.Start(psi);
                if (p != null)
                {
                    using var sw = p.StandardInput;
                    sw.Write(text);
                    sw.Close();
                    p.WaitForExit(1000);
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine("[OK] Публичный ключ скопирован в буфер обмена (xclip)!");
                    Console.ResetColor();
                    return;
                }
            }
            catch { }
        }
    }
    catch { }

    Console.WriteLine("Буфер обмена ОС недоступен в данной консоли. Скопируйте строку выше вручную.");
}

// ══════════════════════════════════════════════════════════════════════
// 8. РЕЗЕРВНОЕ КОПИРОВАНИЕ И ВОССТАНОВЛЕНИЕ (БД, КОНФИГИ, МАСТЕР-КЛЮЧ)
// ══════════════════════════════════════════════════════════════════════
static void MenuBackupAndRestore(string repoRoot, string webSettingsPath, string workerSettingsPath)
{
    string backupsDir = ResolveBackupsDirectory(repoRoot);
    try
    {
        if (!Directory.Exists(backupsDir))
            Directory.CreateDirectory(backupsDir);
    }
    catch { }

    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("   💾 РЕЗЕРВНОЕ КОПИРОВАНИЕ И ВОССТАНОВЛЕНИЕ СИСТЕМЫ (DCS)     ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        string dbPath = ResolveDatabasePath(repoRoot, webSettingsPath, workerSettingsPath);
        string keyPath = ResolveMasterKeyPath(repoRoot, webSettingsPath, workerSettingsPath);
        string webNodesPath = ResolveAllConfiguratorNodesPaths(repoRoot, webSettingsPath, workerSettingsPath).FirstOrDefault(File.Exists)
            ?? Path.Combine(Path.GetDirectoryName(webSettingsPath) ?? repoRoot, "nodes.json");

        int existingBackupsCount = 0;
        try
        {
            if (Directory.Exists(backupsDir))
                existingBackupsCount = Directory.GetFiles(backupsDir, "*.zip").Length;
        }
        catch { }

        Console.WriteLine($"  Каталог резервных копий : {backupsDir} (архивов: {existingBackupsCount})");
        Console.WriteLine($"  База данных SQLite      : {dbPath} [{(File.Exists(dbPath) ? "НАЙДЕНА" : "ОТСУТСТВУЕТ")}]");
        Console.WriteLine($"  Конфигурации            : Web [{(File.Exists(webSettingsPath) ? "OK" : "НЕТ")}], Worker [{(File.Exists(workerSettingsPath) ? "OK" : "НЕТ")}], nodes.json [{(File.Exists(webNodesPath) ? "OK" : "НЕТ")}]");
        Console.WriteLine($"  Приватный мастер-ключ   : {keyPath} [{(File.Exists(keyPath) ? "НАЙДЕН" : "ОТСУТСТВУЕТ")}]");
        Console.WriteLine();
        Console.WriteLine("  1. 💾 Создать полную резервную копию (Онлайн-снимок БД + конфиги + опционально мастер-ключ)");
        Console.WriteLine("  2. 📋 Просмотр списка резервных копий (дата, размер, состав архива)");
        Console.WriteLine("  3. 🔄 Восстановление из резервной копии (только конфиги / только БД / полное)");
        Console.WriteLine("  4. 🗑️ Удаление старых архивов резервных копий");
        Console.WriteLine("  0. 🔙 Назад в главное меню");
        Console.WriteLine();
        Console.Write("Выберите действие [0-4]: ");

        var choice = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(choice) || choice == "0") return;

        switch (choice)
        {
            case "1":
                CreateFullBackupInConsole(repoRoot, backupsDir, dbPath, webSettingsPath, workerSettingsPath, keyPath);
                Pause();
                break;
            case "2":
                ListBackupsInConsole(backupsDir);
                Pause();
                break;
            case "3":
                RestoreFromBackupInConsole(repoRoot, backupsDir, dbPath, webSettingsPath, workerSettingsPath, keyPath);
                Pause();
                break;
            case "4":
                DeleteBackupsInConsole(backupsDir);
                Pause();
                break;
            default:
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("Неизвестный пункт меню.");
                Console.ResetColor();
                Thread.Sleep(800);
                break;
        }
    }
}

static string ResolveBackupsDirectory(string repoRoot)
{
    if (OperatingSystem.IsWindows())
        return @"C:\DocControl\Backups";

    if (Directory.Exists("/var/lib/doccontrol"))
        return "/var/lib/doccontrol/backups";

    return Path.Combine(repoRoot, "data", "backups");
}

static string ResolveDatabasePath(string repoRoot, string webSettingsPath, string workerSettingsPath)
{
    string? configuredDb = null;
    string activeConfig = File.Exists(webSettingsPath) ? webSettingsPath : workerSettingsPath;
    if (File.Exists(activeConfig))
    {
        try
        {
            var doc = JsonNode.Parse(File.ReadAllText(activeConfig));
            configuredDb = doc?["Database"]?["Path"]?.ToString();
        }
        catch { }
    }

    return AppPathResolver.ResolveDatabasePath(configuredDb);
}

static string ResolveMasterKeyPath(string repoRoot, string webSettingsPath, string workerSettingsPath)
{
    string configuredRelPath = "data/keys/dcs_master.key";
    string activeConfigPath = File.Exists(webSettingsPath) ? webSettingsPath : workerSettingsPath;
    if (File.Exists(activeConfigPath))
    {
        try
        {
            var doc = JsonNode.Parse(File.ReadAllText(activeConfigPath));
            var fromConfig = doc?["Security"]?["Ed25519"]?["PrivateKeyPath"]?.ToString()
                ?? doc?["Sync"]?["PrivateKeyPath"]?.ToString()
                ?? doc?["Security"]?["PrivateKeyPath"]?.ToString();
            if (!string.IsNullOrWhiteSpace(fromConfig))
                configuredRelPath = fromConfig;
        }
        catch { }
    }

    if (OperatingSystem.IsLinux())
    {
        const string linuxCentralPath = "/var/lib/doccontrol/keys/dcs_master.key";
        if (File.Exists(linuxCentralPath))
            return linuxCentralPath;

        if (configuredRelPath.StartsWith("C:", StringComparison.OrdinalIgnoreCase) || configuredRelPath.Contains('\\'))
            configuredRelPath = "data/keys/dcs_master.key";

        if (Path.IsPathRooted(configuredRelPath))
            return Path.GetFullPath(configuredRelPath);

        if (Directory.Exists("/var/lib/doccontrol/keys") && string.IsNullOrEmpty(AppPathResolver.FindSolutionRoot()))
            return linuxCentralPath;

        return Path.GetFullPath(Path.Combine(repoRoot, configuredRelPath));
    }

    if (Path.IsPathRooted(configuredRelPath))
        return Path.GetFullPath(configuredRelPath);

    string repoCandidate = Path.GetFullPath(Path.Combine(repoRoot, configuredRelPath));
    if (File.Exists(repoCandidate))
        return repoCandidate;

    if (OperatingSystem.IsWindows() && File.Exists(@"C:\DocControl\Data\keys\dcs_master.key"))
        return @"C:\DocControl\Data\keys\dcs_master.key";

    return repoCandidate;
}

static void CreateFullBackupInConsole(
    string repoRoot,
    string backupsDir,
    string dbPath,
    string webSettingsPath,
    string workerSettingsPath,
    string keyPath)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── 💾 Создание полной резервной копии системы ───");
    Console.ResetColor();

    Console.Write("Введите комментарий / метку к резервной копии (Enter — без комментария): ");
    string? label = Console.ReadLine()?.Trim();

    bool includeMasterKey = false;
    if (File.Exists(keyPath))
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.Write("Включить резервную копию приватного мастер-ключа dcs_master.key в архив? [y/N]: ");
        Console.ResetColor();
        var keyAns = Console.ReadLine()?.Trim().ToLowerInvariant();
        includeMasterKey = keyAns == "y" || keyAns == "д" || keyAns == "yes";
    }

    Directory.CreateDirectory(backupsDir);
    string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
    string zipFileName = $"dcs_backup_{timestamp}.zip";
    string zipFilePath = Path.Combine(backupsDir, zipFileName);
    if (File.Exists(zipFilePath))
    {
        zipFileName = $"dcs_backup_{timestamp}_{Guid.NewGuid().ToString("N")[..4]}.zip";
        zipFilePath = Path.Combine(backupsDir, zipFileName);
    }

    string tempDbSnapshot = Path.Combine(Path.GetTempPath(), $"dcs_online_backup_{Guid.NewGuid():N}.db");
    int packagesCount = 0;
    int versionsCount = 0;

    try
    {
        using var archiveStream = new FileStream(zipFilePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: false);

        // 1. Горячий онлайн-бэкап SQLite БД через BackupDatabase
        if (File.Exists(dbPath))
        {
            Console.WriteLine("[1/4] Выполнение горячего онлайн-снимка SQLite БД (BackupDatabase в режиме WAL)...");
            using (var sourceConn = new SqliteConnection($"Data Source={dbPath}"))
            using (var destConn = new SqliteConnection($"Data Source={tempDbSnapshot}"))
            {
                sourceConn.Open();
                destConn.Open();
                sourceConn.BackupDatabase(destConn);

                try
                {
                    using var cmdPkg = sourceConn.CreateCommand();
                    cmdPkg.CommandText = "SELECT COUNT(*) FROM Packages;";
                    packagesCount = Convert.ToInt32(cmdPkg.ExecuteScalar());

                    using var cmdVer = sourceConn.CreateCommand();
                    cmdVer.CommandText = "SELECT COUNT(*) FROM Versions;";
                    versionsCount = Convert.ToInt32(cmdVer.ExecuteScalar());
                }
                catch { }
            }

            SqliteConnection.ClearAllPools();
            archive.CreateEntryFromFile(tempDbSnapshot, "document_control.db", CompressionLevel.Optimal);
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"      [+] Снимок БД упакован (комплектов: {packagesCount}, версий: {versionsCount}).");
            Console.ResetColor();
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[1/4] [!] Файл БД '{dbPath}' не найден — пропущен.");
            Console.ResetColor();
        }

        // 2. Упаковка конфигурационных файлов
        Console.WriteLine("[2/4] Упаковка конфигурационных файлов (appsettings.json, nodes.json)...");
        if (File.Exists(webSettingsPath))
            archive.CreateEntryFromFile(webSettingsPath, "web_appsettings.json", CompressionLevel.Optimal);

        if (File.Exists(workerSettingsPath))
            archive.CreateEntryFromFile(workerSettingsPath, "worker_appsettings.json", CompressionLevel.Optimal);

        string? nodesSource = ResolveAllConfiguratorNodesPaths(repoRoot, webSettingsPath, workerSettingsPath).FirstOrDefault(File.Exists);
        if (!string.IsNullOrEmpty(nodesSource) && File.Exists(nodesSource))
            archive.CreateEntryFromFile(nodesSource, "nodes.json", CompressionLevel.Optimal);

        // 3. Опциональная упаковка мастер-ключа
        if (includeMasterKey && File.Exists(keyPath))
        {
            Console.WriteLine("[3/4] Упаковка резервной копии мастер-ключа dcs_master.key...");
            archive.CreateEntryFromFile(keyPath, "dcs_master.key", CompressionLevel.Optimal);
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("      [!] ВНИМАНИЕ: Архив содержит приватный мастер-ключ Ed25519! Храните архив в защищённом месте.");
            Console.ResetColor();
        }
        else
        {
            Console.WriteLine("[3/4] Приватный мастер-ключ dcs_master.key не включён в архив (Zero-Trust по умолчанию).");
        }

        // 4. Запись манифеста backup_manifest.json
        Console.WriteLine("[4/4] Формирование манифеста backup_manifest.json...");
        var manifest = new
        {
            createdAtUtc = DateTime.UtcNow,
            machineName = Environment.MachineName,
            packagesCount = packagesCount,
            versionsCount = versionsCount,
            label = string.IsNullOrWhiteSpace(label) ? null : label,
            includesMasterKey = includeMasterKey && File.Exists(keyPath)
        };

        var manifestEntry = archive.CreateEntry("backup_manifest.json", CompressionLevel.Optimal);
        using (var entryStream = manifestEntry.Open())
        {
            JsonSerializer.Serialize(entryStream, manifest, new JsonSerializerOptions { WriteIndented = true });
        }

        archive.Dispose();
        long finalSize = new FileInfo(zipFilePath).Length;

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\n[OK] Резервная копия успешно создана!");
        Console.WriteLine($"     Файл   : {zipFilePath}");
        Console.WriteLine($"     Размер : {finalSize / 1024.0:F1} КБ ({finalSize:N0} байт)");
        Console.ResetColor();
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"\n[-] Ошибка создания резервной копии: {ex.Message}");
        Console.ResetColor();
    }
    finally
    {
        try
        {
            if (File.Exists(tempDbSnapshot))
                File.Delete(tempDbSnapshot);
        }
        catch { }
    }
}

static List<FileInfo> GetBackupFiles(string backupsDir)
{
    if (!Directory.Exists(backupsDir))
        return new List<FileInfo>();

    return new DirectoryInfo(backupsDir)
        .GetFiles("*.zip")
        .OrderByDescending(f => f.CreationTimeUtc)
        .ToList();
}

static (List<string> Contents, string Label, int? Packages, int? Versions) InspectBackupArchive(string zipPath)
{
    var contents = new List<string>();
    string label = "";
    int? pkgs = null;
    int? vers = null;

    try
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entryNames = new HashSet<string>(archive.Entries.Select(e => e.FullName), StringComparer.OrdinalIgnoreCase);

        if (entryNames.Contains("document_control.db")) contents.Add("БД");
        if (entryNames.Contains("web_appsettings.json")) contents.Add("Web-конфиг");
        if (entryNames.Contains("worker_appsettings.json")) contents.Add("Worker-конфиг");
        if (entryNames.Contains("nodes.json")) contents.Add("nodes.json");
        if (entryNames.Contains("dcs_master.key")) contents.Add("🔑 dcs_master.key");

        var manifestEntry = archive.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName, "backup_manifest.json", StringComparison.OrdinalIgnoreCase));
        if (manifestEntry != null)
        {
            using var s = manifestEntry.Open();
            var node = JsonNode.Parse(s);
            if (node != null)
            {
                label = (node["label"] ?? node["Label"])?.ToString() ?? "";
                if (int.TryParse((node["packagesCount"] ?? node["PackagesCount"])?.ToString(), out int p)) pkgs = p;
                if (int.TryParse((node["versionsCount"] ?? node["VersionsCount"])?.ToString(), out int v)) vers = v;
            }
        }
    }
    catch
    {
        contents.Add("ошибка чтения архива");
    }

    return (contents, label, pkgs, vers);
}

static void ListBackupsInConsole(string backupsDir)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine($"\n─── 📋 Список резервных копий в {backupsDir} ───");
    Console.ResetColor();

    var files = GetBackupFiles(backupsDir);
    if (files.Count == 0)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("  (Резервные копии не найдены)");
        Console.ResetColor();
        return;
    }

    for (int i = 0; i < files.Count; i++)
    {
        var f = files[i];
        var (contents, label, pkgs, vers) = InspectBackupArchive(f.FullName);
        string contentsStr = contents.Count > 0 ? string.Join(", ", contents) : "пусто";
        string statsStr = (pkgs.HasValue || vers.HasValue) ? $" [Комплектов: {pkgs ?? 0}, Версий: {vers ?? 0}]" : "";

        Console.ForegroundColor = ConsoleColor.White;
        Console.Write($"  [{i + 1}] {f.Name}");
        Console.ResetColor();
        Console.WriteLine($" — {f.CreationTime:dd.MM.yyyy HH:mm:ss} ({f.Length / 1024.0:F1} КБ)");
        Console.WriteLine($"      Состав : {contentsStr}{statsStr}");
        if (!string.IsNullOrWhiteSpace(label))
            Console.WriteLine($"      Метка  : {label}");
    }
}

static bool TryValidateBackupFilePath(string backupsDir, string filePath, out string validatedFullPath)
{
    validatedFullPath = "";
    if (string.IsNullOrWhiteSpace(filePath)) return false;

    string fullBackupsDir = Path.GetFullPath(backupsDir);
    if (!fullBackupsDir.EndsWith(Path.DirectorySeparatorChar.ToString()))
        fullBackupsDir += Path.DirectorySeparatorChar;

    string candidate = Path.GetFullPath(filePath);
    if (!candidate.StartsWith(fullBackupsDir, StringComparison.OrdinalIgnoreCase))
        return false;

    if (!candidate.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        return false;

    if (Path.GetFileName(candidate) != Path.GetFileName(filePath))
        return false;

    validatedFullPath = candidate;
    return File.Exists(validatedFullPath);
}

static void RestoreFromBackupInConsole(
    string repoRoot,
    string backupsDir,
    string dbPath,
    string webSettingsPath,
    string workerSettingsPath,
    string keyPath)
{
    var files = GetBackupFiles(backupsDir);
    if (files.Count == 0)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("\n[!] Нет доступных архивов резервных копий для восстановления.");
        Console.ResetColor();
        return;
    }

    ListBackupsInConsole(backupsDir);
    Console.Write($"\nВыберите номер резервной копии для восстановления [1-{files.Count}] (или 0 для отмены): ");
    if (!int.TryParse(Console.ReadLine()?.Trim(), out int idx) || idx < 1 || idx > files.Count)
        return;

    var selectedFile = files[idx - 1];
    if (!TryValidateBackupFilePath(backupsDir, selectedFile.FullName, out string validZipPath))
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[-] Ошибка безопасности: недопустимый путь к файлу архива.");
        Console.ResetColor();
        return;
    }

    Console.WriteLine($"\nВыбран архив: {selectedFile.Name}");
    Console.WriteLine("  1. ⚙️ Восстановить только конфигурационные файлы (appsettings.json, nodes.json)");
    Console.WriteLine("  2. 🗄️ Восстановить только базу данных document_control.db (с созданием страховочной копии .pre_restore.bak)");
    Console.WriteLine("  3. 🔄 Полное восстановление (БД + конфигурационные файлы)");
    Console.WriteLine("  0. Отмена");
    Console.Write("\nВыберите режим восстановления [0-3]: ");

    var mode = Console.ReadLine()?.Trim();
    if (mode != "1" && mode != "2" && mode != "3")
        return;

    bool restoreConfigs = mode == "1" || mode == "3";
    bool restoreDb = mode == "2" || mode == "3";

    Console.ForegroundColor = ConsoleColor.Yellow;
    Console.Write("Подтвердите выполнение восстановления (текущие данные будут перезаписаны) [y/N]: ");
    Console.ResetColor();
    var confirm = Console.ReadLine()?.Trim().ToLowerInvariant();
    if (confirm != "y" && confirm != "д" && confirm != "yes")
    {
        Console.WriteLine("Восстановление отменено.");
        return;
    }

    try
    {
        using var archive = ZipFile.OpenRead(validZipPath);

        if (restoreDb)
        {
            var dbEntry = archive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName, "document_control.db", StringComparison.OrdinalIgnoreCase));

            if (dbEntry == null)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("[!] В выбранном архиве отсутствует файл document_control.db.");
                Console.ResetColor();
            }
            else
            {
                string? dbDir = Path.GetDirectoryName(dbPath);
                if (!string.IsNullOrEmpty(dbDir) && !Directory.Exists(dbDir))
                    Directory.CreateDirectory(dbDir);

                // 1. Создание страховочной копии .pre_restore.bak
                if (File.Exists(dbPath))
                {
                    string safetyBackupPath = $"{dbPath}.pre_restore.bak";
                    try
                    {
                        if (File.Exists(safetyBackupPath))
                            File.Delete(safetyBackupPath);

                        using (var currentConn = new SqliteConnection($"Data Source={dbPath}"))
                        using (var bakConn = new SqliteConnection($"Data Source={safetyBackupPath}"))
                        {
                            currentConn.Open();
                            bakConn.Open();
                            currentConn.BackupDatabase(bakConn);
                        }
                        SqliteConnection.ClearAllPools();
                    }
                    catch
                    {
                        File.Copy(dbPath, safetyBackupPath, overwrite: true);
                    }

                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"[+] Создана страховочная копия текущей БД: {safetyBackupPath}");
                    Console.ResetColor();
                }

                // 2. Извлечение снимка во временный файл и безопасное восстановление через SQLite Backup API
                string tempExtractDb = Path.Combine(Path.GetTempPath(), $"dcs_restore_{Guid.NewGuid():N}.db");
                try
                {
                    dbEntry.ExtractToFile(tempExtractDb, overwrite: true);

                    using (var srcConn = new SqliteConnection($"Data Source={tempExtractDb}"))
                    using (var targetConn = new SqliteConnection($"Data Source={dbPath}"))
                    {
                        srcConn.Open();
                        targetConn.Open();
                        srcConn.BackupDatabase(targetConn);
                    }
                    SqliteConnection.ClearAllPools();

                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"[OK] База данных успешно восстановлена в: {dbPath}");
                    Console.ResetColor();
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempExtractDb))
                            File.Delete(tempExtractDb);
                    }
                    catch { }
                }
            }
        }

        if (restoreConfigs)
        {
            var webEntry = archive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName, "web_appsettings.json", StringComparison.OrdinalIgnoreCase));
            if (webEntry != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(webSettingsPath)!);
                webEntry.ExtractToFile(webSettingsPath, overwrite: true);
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"[OK] Восстановлен Web appsettings.json: {webSettingsPath}");
                Console.ResetColor();
            }

            var workerEntry = archive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName, "worker_appsettings.json", StringComparison.OrdinalIgnoreCase));
            if (workerEntry != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(workerSettingsPath)!);
                workerEntry.ExtractToFile(workerSettingsPath, overwrite: true);
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"[OK] Восстановлен Worker appsettings.json: {workerSettingsPath}");
                Console.ResetColor();
            }

            var nodesEntry = archive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName, "nodes.json", StringComparison.OrdinalIgnoreCase));
            if (nodesEntry != null)
            {
                var nodesTargets = ResolveAllConfiguratorNodesPaths(repoRoot, webSettingsPath, workerSettingsPath);
                foreach (var nt in nodesTargets)
                {
                    string? ntDir = Path.GetDirectoryName(nt);
                    if (!string.IsNullOrEmpty(ntDir))
                        Directory.CreateDirectory(ntDir);
                    nodesEntry.ExtractToFile(nt, overwrite: true);
                }

                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"[OK] Восстановлен nodes.json для Web и Worker.");
                Console.ResetColor();
            }

            var keyEntry = archive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName, "dcs_master.key", StringComparison.OrdinalIgnoreCase));
            if (keyEntry != null && mode == "3")
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.Write("\nВ архиве обнаружена резервная копия мастер-ключа dcs_master.key. Восстановить ключ? [y/N]: ");
                Console.ResetColor();
                var keyConfirm = Console.ReadLine()?.Trim().ToLowerInvariant();
                if (keyConfirm == "y" || keyConfirm == "д" || keyConfirm == "yes")
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
                    keyEntry.ExtractToFile(keyPath, overwrite: true);
                    try
                    {
                        KeyPermissionValidator.SetSecureFilePermissions(keyPath);
                    }
                    catch { }

                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"[OK] Мастер-ключ dcs_master.key восстановлен с защищёнными правами ОС: {keyPath}");
                    Console.ResetColor();
                }
            }
        }
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"\n[-] Ошибка восстановления из резервной копии: {ex.Message}");
        Console.ResetColor();
    }
}

static void DeleteBackupsInConsole(string backupsDir)
{
    var files = GetBackupFiles(backupsDir);
    if (files.Count == 0)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("\n[!] Архивы резервных копий не найдены.");
        Console.ResetColor();
        return;
    }

    ListBackupsInConsole(backupsDir);
    Console.Write($"\nВведите номер архива для удаления [1-{files.Count}] (или 0 для отмены): ");
    if (!int.TryParse(Console.ReadLine()?.Trim(), out int idx) || idx < 1 || idx > files.Count)
        return;

    var selectedFile = files[idx - 1];
    if (!TryValidateBackupFilePath(backupsDir, selectedFile.FullName, out string validZipPath))
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[-] Ошибка безопасности: недопустимый путь к файлу архива.");
        Console.ResetColor();
        return;
    }

    Console.Write($"Вы уверены, что хотите удалить архив '{selectedFile.Name}'? [y/N]: ");
    var confirm = Console.ReadLine()?.Trim().ToLowerInvariant();
    if (confirm != "y" && confirm != "д" && confirm != "yes")
        return;

    try
    {
        File.Delete(validZipPath);
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[OK] Архив '{selectedFile.Name}' успешно удалён.");
        Console.ResetColor();
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Ошибка удаления архива: {ex.Message}");
        Console.ResetColor();
    }
}

// ══════════════════════════════════════════════════════════════════════
// 9. УПРАВЛЕНИЕ ПОЛЬЗОВАТЕЛЯМИ ЦУ И АВАРИЙНЫЙ СБРОС ПАРОЛЯ АДМИНИСТРАТОРА
// ══════════════════════════════════════════════════════════════════════
static void MenuUsersAndRbac(string repoRoot, string webSettingsPath, string workerSettingsPath)
{
    while (true)
    {
        try { Console.Clear(); } catch { }
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("   👥 УПРАВЛЕНИЕ ПОЛЬЗОВАТЕЛЯМИ ЦУ (RBAC) И СБРОС ПАРОЛЯ       ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();

        string dbPath = ResolveDatabasePath(repoRoot, webSettingsPath, workerSettingsPath);
        Console.WriteLine($"  База данных ЦУ : {dbPath}");

        try
        {
            EnsureUsersTableAndSeedInConfigurator(dbPath);
            PrintUsersTableSummary(dbPath);
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"  [-] Ошибка доступа к таблице Users: {ex.Message}");
            Console.ResetColor();
        }

        Console.WriteLine();
        Console.WriteLine("  1. 📋 Обновить / подробно показать список пользователей ЦУ");
        Console.WriteLine("  2. 🚨 Аварийный сброс пароля и разблокировка главного администратора (admin)");
        Console.WriteLine("  3. 🔑 Сброс пароля и разблокировка любого пользователя");
        Console.WriteLine("  4. ➕ Создать нового пользователя ЦУ");
        Console.WriteLine("  5. 🛡️ Изменить роль существующего пользователя (Guest / Editor / Administrator)");
        Console.WriteLine("  6. 🔒 Заблокировать / Разблокировать аккаунт пользователя");
        Console.WriteLine("  0. 🔙 Назад в главное меню");
        Console.WriteLine();
        Console.Write("Выберите действие [0-6]: ");

        var choice = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(choice) || choice == "0") return;

        switch (choice)
        {
            case "1":
                ShowDetailedUsersList(dbPath);
                Pause();
                break;
            case "2":
                EmergencyResetAdminPassword(dbPath);
                Pause();
                break;
            case "3":
                ResetAnyUserPassword(dbPath);
                Pause();
                break;
            case "4":
                CreateNewUserInConsole(dbPath);
                Pause();
                break;
            case "5":
                ChangeUserRoleInConsole(dbPath);
                Pause();
                break;
            case "6":
                ToggleUserActiveStatusInConsole(dbPath);
                Pause();
                break;
            default:
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("Неизвестный пункт меню.");
                Console.ResetColor();
                Thread.Sleep(800);
                break;
        }
    }
}

static string HashPasswordPbkdf2(string password)
{
    const int iterations = 100_000;
    byte[] salt = RandomNumberGenerator.GetBytes(16);
    byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
        Encoding.UTF8.GetBytes(password),
        salt,
        iterations,
        HashAlgorithmName.SHA256,
        32);

    return $"{iterations}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
}

static string FormatRoleTitle(int roleValue)
{
    return (SystemRole)roleValue switch
    {
        SystemRole.Administrator => "Administrator (Администратор ЦУ)",
        SystemRole.Editor        => "Editor (Редактор / Инженер ПТО)",
        SystemRole.Guest         => "Guest (Гость / Только просмотр)",
        _                        => $"Unknown ({roleValue})"
    };
}

static void EnsureUsersTableAndSeedInConfigurator(string dbPath)
{
    string? dir = Path.GetDirectoryName(dbPath);
    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        Directory.CreateDirectory(dir);

    using var conn = new SqliteConnection($"Data Source={dbPath}");
    conn.Open();

    using (var createCmd = conn.CreateCommand())
    {
        createCmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS Users (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Username TEXT NOT NULL UNIQUE COLLATE NOCASE,
                DisplayName TEXT NOT NULL,
                PasswordHash TEXT NOT NULL,
                Role INTEGER NOT NULL,
                IsActive INTEGER NOT NULL DEFAULT 1,
                CreatedAt TEXT NOT NULL,
                LastLoginAt TEXT NULL
            );";
        createCmd.ExecuteNonQuery();
    }

    using var countCmd = conn.CreateCommand();
    countCmd.CommandText = "SELECT COUNT(*) FROM Users;";
    long count = Convert.ToInt64(countCmd.ExecuteScalar());

    if (count == 0)
    {
        string nowIso = DateTime.UtcNow.ToString("O");
        var defaultUsers = new (string Username, string DisplayName, string Password, SystemRole Role)[]
        {
            ("admin", "Администратор ЦУ", "Admin123!", SystemRole.Administrator)
        };

        foreach (var u in defaultUsers)
        {
            using var ins = conn.CreateCommand();
            ins.CommandText = @"
                INSERT INTO Users (Username, DisplayName, PasswordHash, Role, IsActive, CreatedAt, LastLoginAt)
                VALUES ($username, $displayName, $passwordHash, $role, 1, $createdAt, NULL);";
            ins.Parameters.AddWithValue("$username", u.Username);
            ins.Parameters.AddWithValue("$displayName", u.DisplayName);
            ins.Parameters.AddWithValue("$passwordHash", HashPasswordPbkdf2(u.Password));
            ins.Parameters.AddWithValue("$role", (int)u.Role);
            ins.Parameters.AddWithValue("$createdAt", nowIso);
            ins.ExecuteNonQuery();
        }
    }
}

static void PrintUsersTableSummary(string dbPath)
{
    Console.WriteLine();
    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine("─── Текущие учётные записи пользователей ЦУ ───");
    Console.ResetColor();
    Console.WriteLine($"  {"ID",-4} | {"Логин",-14} | {"Имя",-24} | {"Роль",-15} | {"Статус",-13} | {"Последний вход"}");
    Console.WriteLine("  " + new string('─', 92));

    using var conn = new SqliteConnection($"Data Source={dbPath}");
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT Id, Username, DisplayName, Role, IsActive, LastLoginAt FROM Users ORDER BY Id;";
    using var reader = cmd.ExecuteReader();

    while (reader.Read())
    {
        int id = reader.GetInt32(0);
        string username = reader.GetString(1);
        string displayName = reader.GetString(2);
        int role = reader.GetInt32(3);
        bool isActive = reader.GetInt32(4) != 0;
        string lastLogin = reader.IsDBNull(5) ? "никогда" : reader.GetString(5);
        if (DateTime.TryParse(lastLogin, out var dt))
            lastLogin = dt.ToLocalTime().ToString("dd.MM.yyyy HH:mm");

        string roleShort = ((SystemRole)role).ToString();
        string statusText = isActive ? "Активен" : "Заблокирован";

        Console.ForegroundColor = isActive ? ConsoleColor.White : ConsoleColor.DarkGray;
        Console.WriteLine($"  {id,-4} | {username,-14} | {displayName,-24} | {roleShort,-15} | {statusText,-13} | {lastLogin}");
        Console.ResetColor();
    }
}

static void ShowDetailedUsersList(string dbPath)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── 📋 Подробный список пользователей ЦУ (Таблица Users) ───");
    Console.ResetColor();

    using var conn = new SqliteConnection($"Data Source={dbPath}");
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT Id, Username, DisplayName, Role, IsActive, CreatedAt, LastLoginAt FROM Users ORDER BY Id;";
    using var reader = cmd.ExecuteReader();

    while (reader.Read())
    {
        int id = reader.GetInt32(0);
        string username = reader.GetString(1);
        string displayName = reader.GetString(2);
        int role = reader.GetInt32(3);
        bool isActive = reader.GetInt32(4) != 0;
        string createdAt = reader.GetString(5);
        string lastLogin = reader.IsDBNull(6) ? "никогда" : reader.GetString(6);

        Console.ForegroundColor = isActive ? ConsoleColor.Green : ConsoleColor.Yellow;
        Console.WriteLine($"  [{id}] {username} — {displayName}");
        Console.ResetColor();
        Console.WriteLine($"      Роль           : {FormatRoleTitle(role)}");
        Console.WriteLine($"      Статус         : {(isActive ? "Активен (вход разрешён)" : "Заблокирован (вход запрещён)")}");
        Console.WriteLine($"      Дата создания  : {createdAt}");
        Console.WriteLine($"      Последний вход : {lastLogin}");
        Console.WriteLine();
    }
}

static void EmergencyResetAdminPassword(string dbPath)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── 🚨 Аварийный сброс пароля главного администратора (admin) ───");
    Console.ResetColor();
    Console.WriteLine("Эта операция принудительно разблокирует учётную запись 'admin',");
    Console.WriteLine("восстановит ей роль Administrator и установит новый пароль PBKDF2-HMAC-SHA256.");
    Console.WriteLine();
    Console.Write("Введите новый пароль для 'admin' [по умолчанию Admin123!]: ");
    string? newPassword = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(newPassword))
        newPassword = "Admin123!";

    if (newPassword.Length < 6)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[-] Ошибка: пароль должен содержать не менее 6 символов.");
        Console.ResetColor();
        return;
    }

    string hash = HashPasswordPbkdf2(newPassword);

    using var conn = new SqliteConnection($"Data Source={dbPath}");
    conn.Open();

    using var checkCmd = conn.CreateCommand();
    checkCmd.CommandText = "SELECT Id FROM Users WHERE Username = 'admin' COLLATE NOCASE LIMIT 1;";
    var existingId = checkCmd.ExecuteScalar();

    if (existingId != null && existingId != DBNull.Value)
    {
        using var upd = conn.CreateCommand();
        upd.CommandText = @"
            UPDATE Users
            SET PasswordHash = $hash,
                Role = $role,
                IsActive = 1
            WHERE Id = $id;";
        upd.Parameters.AddWithValue("$hash", hash);
        upd.Parameters.AddWithValue("$role", (int)SystemRole.Administrator);
        upd.Parameters.AddWithValue("$id", Convert.ToInt32(existingId));
        upd.ExecuteNonQuery();
    }
    else
    {
        using var ins = conn.CreateCommand();
        ins.CommandText = @"
            INSERT INTO Users (Username, DisplayName, PasswordHash, Role, IsActive, CreatedAt, LastLoginAt)
            VALUES ('admin', 'Администратор ЦУ', $hash, $role, 1, $createdAt, NULL);";
        ins.Parameters.AddWithValue("$hash", hash);
        ins.Parameters.AddWithValue("$role", (int)SystemRole.Administrator);
        ins.Parameters.AddWithValue("$createdAt", DateTime.UtcNow.ToString("O"));
        ins.ExecuteNonQuery();
    }

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine("\n[OK] Доступ главного администратора 'admin' успешно восстановлен!");
    Console.WriteLine("     Логин  : admin");
    Console.WriteLine($"     Пароль : {newPassword}");
    Console.WriteLine("     Роль   : Administrator");
    Console.WriteLine("     Статус : Активен (разблокирован)");
    Console.ResetColor();
}

static void ResetAnyUserPassword(string dbPath)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── 🔑 Сброс пароля и разблокировка пользователя ───");
    Console.ResetColor();

    Console.Write("Введите ID или логин (Username) пользователя: ");
    string? identifier = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(identifier)) return;

    using var conn = new SqliteConnection($"Data Source={dbPath}");
    conn.Open();

    var user = FindUserByIdOrUsername(conn, identifier);
    if (user == null)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Пользователь '{identifier}' не найден.");
        Console.ResetColor();
        return;
    }

    Console.WriteLine($"Выбран пользователь: [{user.Value.Id}] {user.Value.Username} ({user.Value.DisplayName})");
    Console.Write("Введите новый пароль (не менее 6 символов): ");
    string? newPass = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(newPass) || newPass.Length < 6)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[-] Ошибка: пароль должен содержать не менее 6 символов.");
        Console.ResetColor();
        return;
    }

    string hash = HashPasswordPbkdf2(newPass);
    using var upd = conn.CreateCommand();
    upd.CommandText = "UPDATE Users SET PasswordHash = $hash, IsActive = 1 WHERE Id = $id;";
    upd.Parameters.AddWithValue("$hash", hash);
    upd.Parameters.AddWithValue("$id", user.Value.Id);
    upd.ExecuteNonQuery();

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"[OK] Пароль пользователя '{user.Value.Username}' успешно обновлён, аккаунт активирован.");
    Console.ResetColor();
}

static void CreateNewUserInConsole(string dbPath)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── ➕ Создание нового пользователя ЦУ ───");
    Console.ResetColor();

    Console.Write("Введите логин (Username, латиница/цифры): ");
    string? username = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(username)) return;

    Console.Write("Введите отображаемое имя (Ф.И.О. / должность): ");
    string? displayName = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(displayName)) displayName = username;

    Console.Write("Введите пароль (не менее 6 символов): ");
    string? password = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(password) || password.Length < 6)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[-] Ошибка: пароль должен содержать не менее 6 символов.");
        Console.ResetColor();
        return;
    }

    Console.WriteLine("\nВыберите системную роль:");
    Console.WriteLine("  0 — Guest (Гость: только просмотр реестра комплектов и версий)");
    Console.WriteLine("  1 — Editor (Редактор / Инженер ПТО: выпуск и отзыв версий, примечания, просмотр настроек)");
    Console.WriteLine("  2 — Administrator (Администратор ЦУ: полный доступ к настройкам, бэкапам и пользователям)");
    Console.Write("Укажите роль [0-2, по умолчанию 1 (Editor)]: ");
    string? roleStr = Console.ReadLine()?.Trim();
    SystemRole role = roleStr switch
    {
        "0" or "Guest" or "guest" => SystemRole.Guest,
        "2" or "Administrator" or "admin" => SystemRole.Administrator,
        _ => SystemRole.Editor
    };

    using var conn = new SqliteConnection($"Data Source={dbPath}");
    conn.Open();

    using (var check = conn.CreateCommand())
    {
        check.CommandText = "SELECT COUNT(*) FROM Users WHERE Username = $u COLLATE NOCASE;";
        check.Parameters.AddWithValue("$u", username);
        if (Convert.ToInt64(check.ExecuteScalar()) > 0)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Ошибка: пользователь с логином '{username}' уже существует.");
            Console.ResetColor();
            return;
        }
    }

    using var ins = conn.CreateCommand();
    ins.CommandText = @"
        INSERT INTO Users (Username, DisplayName, PasswordHash, Role, IsActive, CreatedAt, LastLoginAt)
        VALUES ($u, $dn, $hash, $role, 1, $createdAt, NULL);";
    ins.Parameters.AddWithValue("$u", username);
    ins.Parameters.AddWithValue("$dn", displayName);
    ins.Parameters.AddWithValue("$hash", HashPasswordPbkdf2(password));
    ins.Parameters.AddWithValue("$role", (int)role);
    ins.Parameters.AddWithValue("$createdAt", DateTime.UtcNow.ToString("O"));
    ins.ExecuteNonQuery();

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"\n[OK] Пользователь '{username}' ({displayName}) успешно создан с ролью {role}!");
    Console.ResetColor();
}

static void ChangeUserRoleInConsole(string dbPath)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── 🛡️ Изменение роли пользователя ЦУ ───");
    Console.ResetColor();

    Console.Write("Введите ID или логин (Username) пользователя: ");
    string? identifier = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(identifier)) return;

    using var conn = new SqliteConnection($"Data Source={dbPath}");
    conn.Open();

    var user = FindUserByIdOrUsername(conn, identifier);
    if (user == null)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Пользователь '{identifier}' не найден.");
        Console.ResetColor();
        return;
    }

    Console.WriteLine($"Пользователь : [{user.Value.Id}] {user.Value.Username} ({user.Value.DisplayName})");
    Console.WriteLine($"Текущая роль : {FormatRoleTitle(user.Value.Role)}");
    Console.WriteLine("\nДоступные роли:");
    Console.WriteLine("  0 — Guest (Гость)");
    Console.WriteLine("  1 — Editor (Редактор / Инженер ПТО)");
    Console.WriteLine("  2 — Administrator (Администратор ЦУ)");
    Console.Write("Выберите новую роль [0-2]: ");

    string? roleInput = Console.ReadLine()?.Trim();
    SystemRole? newRole = roleInput switch
    {
        "0" or "Guest" or "guest" => SystemRole.Guest,
        "1" or "Editor" or "editor" => SystemRole.Editor,
        "2" or "Administrator" or "admin" => SystemRole.Administrator,
        _ => null
    };

    if (newRole == null)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("Действие отменено.");
        Console.ResetColor();
        return;
    }

    // Защита последнего активного Администратора
    if (user.Value.Role == (int)SystemRole.Administrator &&
        user.Value.IsActive &&
        newRole.Value != SystemRole.Administrator)
    {
        if (CountOtherActiveAdministrators(conn, user.Value.Id) == 0)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("[-] ОШИБКА БЕЗОПАСНОСТИ: Нельзя понизить роль последнего активного Администратора ЦУ!");
            Console.ResetColor();
            return;
        }
    }

    using var upd = conn.CreateCommand();
    upd.CommandText = "UPDATE Users SET Role = $role WHERE Id = $id;";
    upd.Parameters.AddWithValue("$role", (int)newRole.Value);
    upd.Parameters.AddWithValue("$id", user.Value.Id);
    upd.ExecuteNonQuery();

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"[OK] Роль пользователя '{user.Value.Username}' изменена на: {FormatRoleTitle((int)newRole.Value)}");
    Console.ResetColor();
}

static void ToggleUserActiveStatusInConsole(string dbPath)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\n─── 🔒 Блокировка / Разблокировка пользователя ЦУ ───");
    Console.ResetColor();

    Console.Write("Введите ID или логин (Username) пользователя: ");
    string? identifier = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(identifier)) return;

    using var conn = new SqliteConnection($"Data Source={dbPath}");
    conn.Open();

    var user = FindUserByIdOrUsername(conn, identifier);
    if (user == null)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[-] Пользователь '{identifier}' не найден.");
        Console.ResetColor();
        return;
    }

    bool targetActive = !user.Value.IsActive;

    // Защита последнего активного Администратора от блокировки
    if (!targetActive && user.Value.Role == (int)SystemRole.Administrator && user.Value.IsActive)
    {
        if (CountOtherActiveAdministrators(conn, user.Value.Id) == 0)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("[-] ОШИБКА БЕЗОПАСНОСТИ: Нельзя заблокировать последнего активного Администратора ЦУ!");
            Console.ResetColor();
            return;
        }
    }

    using var upd = conn.CreateCommand();
    upd.CommandText = "UPDATE Users SET IsActive = $active WHERE Id = $id;";
    upd.Parameters.AddWithValue("$active", targetActive ? 1 : 0);
    upd.Parameters.AddWithValue("$id", user.Value.Id);
    upd.ExecuteNonQuery();

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"[OK] Статус пользователя '{user.Value.Username}' изменён на: {(targetActive ? "АКТИВЕН" : "ЗАБЛОКИРОВАН")}");
    Console.ResetColor();
}

static (int Id, string Username, string DisplayName, int Role, bool IsActive)? FindUserByIdOrUsername(SqliteConnection conn, string identifier)
{
    using var cmd = conn.CreateCommand();
    if (int.TryParse(identifier, out int id))
    {
        cmd.CommandText = "SELECT Id, Username, DisplayName, Role, IsActive FROM Users WHERE Id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", id);
    }
    else
    {
        cmd.CommandText = "SELECT Id, Username, DisplayName, Role, IsActive FROM Users WHERE Username = $u COLLATE NOCASE LIMIT 1;";
        cmd.Parameters.AddWithValue("$u", identifier);
    }

    using var reader = cmd.ExecuteReader();
    if (reader.Read())
    {
        return (
            reader.GetInt32(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3),
            reader.GetInt32(4) != 0
        );
    }
    return null;
}

static long CountOtherActiveAdministrators(SqliteConnection conn, int excludeUserId)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COUNT(*) FROM Users WHERE Role = $adminRole AND IsActive = 1 AND Id != $id;";
    cmd.Parameters.AddWithValue("$adminRole", (int)SystemRole.Administrator);
    cmd.Parameters.AddWithValue("$id", excludeUserId);
    return Convert.ToInt64(cmd.ExecuteScalar());
}

