using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace DocumentControl.Verifier.Configurator.Modules;

/// <summary>
/// Модуль определения путей развёртывания, хостинга Kestrel, БД SQLite, логирования и брендинга/времени.
/// </summary>
internal static class ServiceDeploymentModule
{
    public static (string RootDir, string SettingsPath) ResolveVerifierConfiguratorLayout(string startBaseDir)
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

    public static bool TryResolveNodeDeployPaths(string candidateRoot, out string deployRoot, out string settingsFile)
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

    public static string? FindRepoRoot(string startDir)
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

    public static string ResolveVerifierDbPath(string? configuredPath, string rootDir)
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

    public static void CheckAndDisplaySecurityWarning(string path)
    {
        var doc = ConsoleUiHelper.TryReadConfig(path);
        if (doc == null) return;

        string mode = doc["Hosting"]?["Mode"]?.ToString() ?? "Http";
        string ip = doc["Hosting"]?["Http"]?["Ip"]?.ToString() ?? "127.0.0.1";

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

    public static void ShowConfig(string path, string repoRoot)
    {
        try { Console.Clear(); } catch { }
        ConsoleUiHelper.PrintHeader();

        if (!File.Exists(path))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[ОШИБКА] Файл конфигурации не найден: {path}");
            Console.ResetColor();
            ConsoleUiHelper.Pause();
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
            var nginxCfg = NginxConfigModule.GetNginxConfigSettings(path, repoRoot);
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

        ConsoleUiHelper.Pause();
    }

    public static void MenuHosting(string path)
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

            var doc = ConsoleUiHelper.TryReadConfig(path);
            if (doc != null)
            {
                currentMode = doc["Hosting"]?["Mode"]?.ToString() ?? currentMode;
                currentIp = doc["Hosting"]?["Http"]?["Ip"]?.ToString() ?? currentIp;
                currentPort = int.TryParse(doc["Hosting"]?["Http"]?["Port"]?.ToString(), out var p) ? p : 5100;
                currentSocket = doc["Hosting"]?["UnixSocket"]?["Path"]?.ToString() ?? currentSocket;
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
                    ConsoleUiHelper.UpdateConfig(path, root =>
                    {
                        ConsoleUiHelper.EnsureSection(root, "Hosting")["Mode"] = "Http";
                        ConsoleUiHelper.EnsureSection(ConsoleUiHelper.EnsureSection(root, "Hosting"), "Http")["Ip"] = "127.0.0.1";
                    });
                    ConsoleUiHelper.PrintSuccess("Режим переключен на TCP Loopback (127.0.0.1). Внешний доступ изолирован.");
                    ConsoleUiHelper.Pause();
                    break;

                case "2":
                    ConsoleUiHelper.UpdateConfig(path, root =>
                    {
                        ConsoleUiHelper.EnsureSection(root, "Hosting")["Mode"] = "UnixSocket";
                    });
                    ConsoleUiHelper.PrintSuccess("Режим переключен на UNIX Domain Socket. Прямой TCP-порт закрыт.");
                    ConsoleUiHelper.Pause();
                    break;

                case "3":
                    ConsoleUiHelper.UpdateConfig(path, root =>
                    {
                        ConsoleUiHelper.EnsureSection(root, "Hosting")["Mode"] = "Dual";
                        ConsoleUiHelper.EnsureSection(ConsoleUiHelper.EnsureSection(root, "Hosting"), "Http")["Ip"] = "127.0.0.1";
                    });
                    ConsoleUiHelper.PrintSuccess("Режим переключен на Dual (TCP Loopback + UNIX Socket).");
                    ConsoleUiHelper.Pause();
                    break;

                case "4":
                    if (activeIps.Count == 0)
                    {
                        ConsoleUiHelper.PrintError("Активные внешние сетевые интерфейсы не найдены.");
                        ConsoleUiHelper.Pause();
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
                        ConsoleUiHelper.UpdateConfig(path, root =>
                        {
                            ConsoleUiHelper.EnsureSection(root, "Hosting")["Mode"] = "Http";
                            ConsoleUiHelper.EnsureSection(ConsoleUiHelper.EnsureSection(root, "Hosting"), "Http")["Ip"] = selectedIp;
                        });
                        ConsoleUiHelper.PrintSuccess($"Kestrel привязан строго к интерфейсу {selectedIp}:{currentPort} (localhost отключен).");
                    }
                    ConsoleUiHelper.Pause();
                    break;

                case "5":
                    ConsoleUiHelper.UpdateConfig(path, root =>
                    {
                        ConsoleUiHelper.EnsureSection(root, "Hosting")["Mode"] = "Http";
                        ConsoleUiHelper.EnsureSection(ConsoleUiHelper.EnsureSection(root, "Hosting"), "Http")["Ip"] = "0.0.0.0";
                    });
                    ConsoleUiHelper.PrintSuccess($"Kestrel привязан ко всем сетевым интерфейсам (0.0.0.0:{currentPort}).");
                    ConsoleUiHelper.Pause();
                    break;

                case "6":
                    Console.Write($"Введите локальный порт [текущий: {currentPort}]: ");
                    var portStr = Console.ReadLine()?.Trim();
                    if (int.TryParse(portStr, out int newPort) && newPort > 0 && newPort <= 65535)
                    {
                        ConsoleUiHelper.UpdateConfig(path, root =>
                        {
                            ConsoleUiHelper.EnsureSection(ConsoleUiHelper.EnsureSection(root, "Hosting"), "Http")["Port"] = newPort;
                        });
                        ConsoleUiHelper.PrintSuccess($"Порт изменен на {newPort}. Не забудьте обновить upstream в nginx.conf!");
                    }
                    else
                    {
                        ConsoleUiHelper.PrintError("Некорректный номер порта (допустимо: 1-65535).");
                    }
                    ConsoleUiHelper.Pause();
                    break;

                case "7":
                    Console.Write($"Введите путь к UNIX-сокету [текущий: {currentSocket}]: ");
                    var newSock = Console.ReadLine()?.Trim();
                    if (!string.IsNullOrWhiteSpace(newSock))
                    {
                        ConsoleUiHelper.UpdateConfig(path, root =>
                        {
                            ConsoleUiHelper.EnsureSection(ConsoleUiHelper.EnsureSection(root, "Hosting"), "UnixSocket")["Path"] = newSock;
                        });
                        ConsoleUiHelper.PrintSuccess($"Путь к сокету изменен на '{newSock}'.");
                    }
                    ConsoleUiHelper.Pause();
                    break;

                default:
                    break;
            }
        }
    }

    public static List<(string Name, string Ip)> GetActiveLocalAdapterIps()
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

    public static void MenuDatabase(string path, string repoRoot)
    {
        try { Console.Clear(); } catch { }
        ConsoleUiHelper.PrintHeader();
        Console.WriteLine("─── 🗄️ База данных SQLite (Public Registry) ───\n");

        string? rawDbPath = ConsoleUiHelper.TryReadConfig(path)?["Database"]?["Path"]?.ToString();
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
            ConsoleUiHelper.UpdateConfig(path, doc => ConsoleUiHelper.EnsureSection(doc, "Database")["Path"] = input);
            ConsoleUiHelper.PrintSuccess($"Путь к базе данных обновлен на: {input}");
        }
        ConsoleUiHelper.Pause();
    }

    public static void MenuLogging(string path)
    {
        try { Console.Clear(); } catch { }
        ConsoleUiHelper.PrintHeader();
        Console.WriteLine("─── 📝 Логирование (Serilog) ───\n");

        string currentLvl = ConsoleUiHelper.TryReadConfig(path)?["Serilog"]?["MinimumLevel"]?["Default"]?.ToString() ?? "Information";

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
            ConsoleUiHelper.UpdateConfig(path, doc =>
            {
                var serilog = ConsoleUiHelper.EnsureSection(doc, "Serilog");
                var minLvl = ConsoleUiHelper.EnsureSection(serilog, "MinimumLevel");
                minLvl["Default"] = selected;
            });
            ConsoleUiHelper.PrintSuccess($"Уровень логирования изменен на: {selected}");
        }
        ConsoleUiHelper.Pause();
    }

    public static void MenuBrandingAndTime(string path)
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

            var doc = ConsoleUiHelper.TryReadConfig(path);
            if (doc != null)
            {
                timeMode = doc["Time"]?["Mode"]?.ToString() ?? "Utc";
                timeZoneId = doc["Time"]?["TimeZoneId"]?.ToString() ?? "";
                if (int.TryParse(doc["Time"]?["ManualOffsetMinutes"]?.ToString(), out int off))
                    manualOffsetMinutes = off;
                footerText = doc["Branding"]?["FooterText"]?.ToString() ?? DefaultFooter;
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
                    ConsoleUiHelper.UpdateConfig(path, root => ConsoleUiHelper.EnsureSection(root, "Time")["Mode"] = "Utc");
                    ConsoleUiHelper.PrintSuccess("Режим отображения времени установлен на: Utc (всегда UTC).");
                    ConsoleUiHelper.Pause();
                    break;

                case "2":
                    ConsoleUiHelper.UpdateConfig(path, root => ConsoleUiHelper.EnsureSection(root, "Time")["Mode"] = "System");
                    ConsoleUiHelper.PrintSuccess($"Режим отображения времени установлен на: System ({TimeZoneInfo.Local.DisplayName}).");
                    ConsoleUiHelper.Pause();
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
                            ConsoleUiHelper.UpdateConfig(path, root =>
                            {
                                var timeSec = ConsoleUiHelper.EnsureSection(root, "Time");
                                timeSec["Mode"] = "TimeZone";
                                timeSec["TimeZoneId"] = tzInfo.Id;
                            });
                            ConsoleUiHelper.PrintSuccess($"Установлен часовой пояс: {tzInfo.Id} ({tzInfo.DisplayName}).");
                        }
                        catch
                        {
                            ConsoleUiHelper.PrintError($"Часовой пояс '{candidateTz}' не найден в операционной системе.");
                        }
                    }
                    ConsoleUiHelper.Pause();
                    break;

                case "4":
                    Console.WriteLine("\nЗадайте ручное смещение относительно UTC:");
                    Console.WriteLine("  • Введите смещение в часах (например: +3, 5, -4, 3:30)");
                    Console.WriteLine("  • Или введите текущее местное время в формате ЧЧ:ММ для автоматического расчёта смещения");
                    Console.Write("Введите смещение или текущее время: ");
                    var offsetInput = Console.ReadLine()?.Trim();
                    if (TryParseManualOffsetMinutes(offsetInput, out int parsedMinutes))
                    {
                        ConsoleUiHelper.UpdateConfig(path, root =>
                        {
                            var timeSec = ConsoleUiHelper.EnsureSection(root, "Time");
                            timeSec["Mode"] = "ManualOffset";
                            timeSec["ManualOffsetMinutes"] = parsedMinutes;
                        });
                        ConsoleUiHelper.PrintSuccess($"Установлено ручное смещение: {parsedMinutes} мин. (UTC{(parsedMinutes >= 0 ? "+" : "")}{parsedMinutes / 60.0:0.##}).");
                    }
                    else
                    {
                        ConsoleUiHelper.PrintError("Не удалось распознать смещение. Укажите часы (от -14 до +14, например +3) или время ЧЧ:ММ.");
                    }
                    ConsoleUiHelper.Pause();
                    break;

                case "5":
                    Console.WriteLine("\nВведите новую подпись в подвале сайта (от 1 до 100 символов, max 100 символов):");
                    Console.Write("> ");
                    var newFooter = Console.ReadLine()?.Trim();
                    if (string.IsNullOrWhiteSpace(newFooter))
                    {
                        ConsoleUiHelper.PrintError("Подпись не может быть пустой (допустимая длина: от 1 до 100 символов).");
                    }
                    else if (newFooter.Length > 100)
                    {
                        ConsoleUiHelper.PrintError($"Превышена максимальная длина подписи: введено {newFooter.Length} симв. (max 100 символов). Изменения отклонены.");
                    }
                    else
                    {
                        ConsoleUiHelper.UpdateConfig(path, root => ConsoleUiHelper.EnsureSection(root, "Branding")["FooterText"] = newFooter);
                        ConsoleUiHelper.PrintSuccess($"Подпись сайта обновлена ({newFooter.Length}/100 симв.): \"{newFooter}\"");
                    }
                    ConsoleUiHelper.Pause();
                    break;

                case "6":
                    ConsoleUiHelper.UpdateConfig(path, root => ConsoleUiHelper.EnsureSection(root, "Branding")["FooterText"] = DefaultFooter);
                    ConsoleUiHelper.PrintSuccess($"Подпись сайта сброшена к значению по умолчанию: \"{DefaultFooter}\"");
                    ConsoleUiHelper.Pause();
                    break;

                default:
                    break;
            }
        }
    }

    private static string ResolveSupportedTimeZoneId(string ianaId, string windowsId)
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

    private static string? PromptCustomTimeZoneId()
    {
        Console.Write("Введите ID часового пояса (например, Europe/Moscow или Russian Standard Time): ");
        return Console.ReadLine()?.Trim();
    }

    private static bool TryParseManualOffsetMinutes(string? input, out int offsetMinutes)
    {
        offsetMinutes = 0;
        if (string.IsNullOrWhiteSpace(input))
            return false;

        string trimmed = input.Trim();
        if (trimmed.StartsWith("UTC", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[3..].Trim();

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
                offsetMinutes = (int)Math.Round(diff / 15.0) * 15;
                return true;
            }
        }

        return false;
    }
}
