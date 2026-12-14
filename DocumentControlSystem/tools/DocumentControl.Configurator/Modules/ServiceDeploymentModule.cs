using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DocumentControl.Application.Common;
using DocumentControl.Application.Options;

namespace DocumentControl.Configurator.Modules;

/// <summary>
/// Модуль развёртывания, сетевых настроек, хранилища (WatchPath/OutputRoot/SMB),
/// обработки/QR-штампа и системных настроек ЦУ.
/// </summary>
internal static class ServiceDeploymentModule
{
    public static (string RootDir, string WebSettingsPath, string WorkerSettingsPath) ResolveMasterConfiguratorLayout(string startBaseDir)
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

    public static string? FindRepoRoot(string startDir)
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

    private static bool TryResolveMasterDeployPaths(string candidateRoot, out string deployRoot, out string webConfig, out string workerConfig)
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

    // ══════════════════════════════════════════════════════════════════════
    // 2. СЕТЬ И ВЕБ-ПАНЕЛЬ
    // ══════════════════════════════════════════════════════════════════════
    public static void MenuNetwork(string webPath, string repoRoot)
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

            var activeIps = DiagnosticsModule.GetActiveIpAddresses();
            bool isCurrentIpInvalid = false;
            if (currentUrls.Contains("://") && !currentUrls.Contains("localhost") && !currentUrls.Contains("*") && !currentUrls.Contains("0.0.0.0"))
            {
                foreach (var part in currentUrls.Split(';', ','))
                {
                    if (Uri.TryCreate(part.Trim().Replace("://*:", "://0.0.0.0:"), UriKind.Absolute, out var u) &&
                        IPAddress.TryParse(u.Host, out var parsedIp) &&
                        !IPAddress.IsLoopback(parsedIp))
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
            DiagnosticsModule.CheckMasterPortConflictInMenu(currentUrls);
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
            Console.WriteLine("  3. Выбрать конкретный интерфейс ПК   : ТОЛЬКО выбранный IP адаптера (localhost слушать НЕ будет)");
            Console.WriteLine("  4. Доменный адрес                    : привязка домена к выбранному интерфейсу (без лишнего localhost)");
            Console.WriteLine("  5. Произвольный адрес прослушивания  : ручной ввод Urls с автонастройкой AllowedHosts");
            Console.WriteLine("  6. Настроить доверенные хосты        : ручной ввод AllowedHosts");
            Console.WriteLine("  7. 🔐 Настроить TLS / HTTPS          : генерация сертификата (256-бит ECDSA / RSA-4096 + 256-бит ключ PFX)");
            Console.WriteLine("  8. 🔓 Отключить TLS / HTTPS          : переключить панель на HTTP");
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
                        ConsoleUiHelper.Pause();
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
                    Console.WriteLine($"\nВведите URL или список через ';' (например: {activeScheme}://192.0.2.10:{defaultSchemePort}):");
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
                    TlsCertificateModule.GenerateSelfSignedKestrelCert(webPath, repoRoot);
                    break;

                case "8":
                    TlsCertificateModule.DisableKestrelHttps(webPath);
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

    private static string DeriveAllowedHostsFromUrls(string rawUrls)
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

    private static void ApplyWebAddress(string webPath, string urls, string allowedHosts)
    {
        ConsoleUiHelper.UpdateConfig(webPath, node =>
        {
            node["Urls"] = urls;
            node["AllowedHosts"] = allowedHosts;
        });

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n[OK] Сетевой адрес веб-панели сохранен в appsettings.json:");
        Console.WriteLine($"     Urls        : {urls}");
        Console.WriteLine($"     AllowedHosts: {allowedHosts}");
        Console.ResetColor();

        DiagnosticsModule.CheckMasterPortConflictInMenu(urls);

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n[!] Для применения изменений перезапустите веб-панель.");
        Console.ResetColor();
        ConsoleUiHelper.Pause();
    }

    private static void ConfigureAllowedHosts(string webPath)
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

        ConsoleUiHelper.UpdateConfig(webPath, node =>
        {
            node["AllowedHosts"] = input;
        });

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\n[OK] AllowedHosts успешно обновлен: {input}");
        Console.WriteLine("     Для применения изменений перезапустите веб-панель.");
        Console.ResetColor();
        ConsoleUiHelper.Pause();
    }

    // ══════════════════════════════════════════════════════════════════════
    // 3. ХРАНИЛИЩЕ, ПАПКИ И БЕЗОПАСНОСТЬ
    // ══════════════════════════════════════════════════════════════════════
    public static void MenuStorageAndSecurity(string webPath, string workerPath)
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
                    ConsoleUiHelper.Pause();
                    break;
                case "2":
                    SetOutputRoot(webPath, workerPath);
                    ConsoleUiHelper.Pause();
                    break;
                case "3":
                    AddAllowedRoot(webPath, workerPath);
                    ConsoleUiHelper.Pause();
                    break;
                case "4":
                    RemoveAllowedRoot(webPath, workerPath);
                    ConsoleUiHelper.Pause();
                    break;
                case "5":
                    DiagnosticsModule.TestPathPermissions();
                    ConsoleUiHelper.Pause();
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

    private static void AddAllowedRoot(string webPath, string workerPath)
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

        ConsoleUiHelper.AddAllowedRootDirect(webPath, input);
        ConsoleUiHelper.AddAllowedRootDirect(workerPath, input);

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[OK] Путь '{input}' добавлен в белый список.");
        Console.ResetColor();
    }

    private static void RemoveAllowedRoot(string webPath, string workerPath)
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

        void RemoveFrom(string path) => ConsoleUiHelper.UpdateConfig(path, doc =>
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

    private static void SetWatchPath(string webPath, string workerPath)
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
            DiagnosticsModule.WarnIfLinuxSandboxBlocked(selectedPath);
            EnsureLocalLinuxFolderReady(selectedPath);
            DiagnosticsModule.TestDirectoryAccessAsServiceUser(selectedPath, testWrite: false);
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
            ConsoleUiHelper.AddAllowedRootDirect(webPath, selectedPath);
            ConsoleUiHelper.AddAllowedRootDirect(workerPath, selectedPath);
        }

        void SetIn(string path) => ConsoleUiHelper.UpdateConfig(path, doc =>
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

    private static void SetOutputRoot(string webPath, string workerPath)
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
                ConsoleUiHelper.UpdateOutputRoot(webPath, "");
                ConsoleUiHelper.UpdateOutputRoot(workerPath, "");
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
                ConsoleUiHelper.UpdateOutputRoot(webPath, "");
                ConsoleUiHelper.UpdateOutputRoot(workerPath, "");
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
            DiagnosticsModule.WarnIfLinuxSandboxBlocked(input);
            EnsureLocalLinuxFolderReady(input);
            DiagnosticsModule.TestDirectoryAccessAsServiceUser(input, testWrite: true);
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
                Console.WriteLine("[!] Директория не найдена или сетевой узел временно недоступен.");
                Console.WriteLine("    Путь всё равно может быть сохранён в конфигурацию (система перейдёт в режим автоповтора подключения).");
                Console.ResetColor();
            }
        }

        Console.Write("\nДобавить путь в белый список безопасности (Security:AllowedRoots), если его там нет? (y/n) [y]: ");
        var allowAns = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(allowAns) || allowAns == "y" || allowAns == "д" || allowAns == "yes")
        {
            ConsoleUiHelper.AddAllowedRootDirect(webPath, input);
            ConsoleUiHelper.AddAllowedRootDirect(workerPath, input);
        }

        ConsoleUiHelper.UpdateOutputRoot(webPath, input);
        ConsoleUiHelper.UpdateOutputRoot(workerPath, input);

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\n[OK] Папка выхода (OutputDir) успешно сохранена в Web и Worker: {input}");
        Console.ResetColor();

        PromptLinuxServiceRestartIfApplicable();
    }

    private static void EnsureLocalLinuxFolderReady(string path)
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
                ConsoleUiHelper.TryChownToServiceUser(path);
                ConsoleUiHelper.RunProcessCapture("chmod", ["0770", path]);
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

    private static string? MountLinuxSmbShareWizard(string role, bool requireWriteTest)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"\n─── Мастер подключения SMB/Windows-шары ({(role == "source" ? "Источник / WatchPath" : "Выход / OutputDir")}) ───");
        Console.ResetColor();

        var uidRes = ConsoleUiHelper.RunProcessCapture("id", ["-u"]);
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
                    ConsoleUiHelper.RunProcessCapture("apt-get", ["update", "-qq"]);
                    rc = ConsoleUiHelper.RunProcessCapture("apt-get", ["install", "-y", "-qq", "cifs-utils"]).ExitCode;
                }
                else if (File.Exists("/usr/bin/dnf"))
                {
                    rc = ConsoleUiHelper.RunProcessCapture("dnf", ["install", "-y", "cifs-utils"]).ExitCode;
                }
                else if (File.Exists("/usr/bin/yum"))
                {
                    rc = ConsoleUiHelper.RunProcessCapture("yum", ["install", "-y", "cifs-utils"]).ExitCode;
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

        Console.Write("\nАдрес SMB-шары (например, //fileserver.company.local/dcs-output или \\\\SERVER\\share; 0 — отмена): ");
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

        DiagnosticsModule.WarnIfLinuxSandboxBlocked(mountPoint);

        Console.Write("Логин SMB (оставьте пустым для гостевого доступа): ");
        var smbUser = Console.ReadLine()?.Trim() ?? "";
        string smbPass = "";
        string smbDomain = "";
        if (!string.IsNullOrEmpty(smbUser))
        {
            Console.Write("Пароль SMB: ");
            smbPass = ConsoleUiHelper.ReadSecretLine();
            Console.Write("Домен / рабочая группа (необязательно, Enter — пропустить): ");
            smbDomain = Console.ReadLine()?.Trim() ?? "";
        }

        try
        {
            Directory.CreateDirectory(mountPoint);
            ConsoleUiHelper.TryChownToServiceUser(mountPoint);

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

                ConsoleUiHelper.WriteSensitiveTextFile(credFile, credSb.ToString());
                ConsoleUiHelper.RunProcessCapture("chown", ["root:root", credFile]);
                ConsoleUiHelper.RunProcessCapture("chmod", ["0600", credFile]);
                optList.Add($"credentials={credFile}");
            }
            else
            {
                optList.Add("guest");
            }

            var dcsUid = ConsoleUiHelper.RunProcessCapture("id", ["-u", "doccontrol"]);
            var dcsGid = ConsoleUiHelper.RunProcessCapture("id", ["-g", "doccontrol"]);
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
            ConsoleUiHelper.RunProcessCapture("systemctl", ["daemon-reload"]);

            Console.WriteLine($"\nМонтирование {normalizedShare} -> {mountPoint}...");
            var mountRes = ConsoleUiHelper.RunProcessCapture("mount", [mountPoint]);
            if (mountRes.ExitCode != 0)
            {
                var directOpts = string.Join(",", optList.Where(o => o != "x-systemd.automount" && o != "_netdev" && o != "nofail"));
                mountRes = ConsoleUiHelper.RunProcessCapture("mount", ["-t", "cifs", normalizedShare, mountPoint, "-o", directOpts]);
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

            DiagnosticsModule.TestDirectoryAccessAsServiceUser(mountPoint, testWrite: requireWriteTest);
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

    private static void StopAndUnmountLinuxMount(string mountPoint)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(mountPoint))
            return;

        string norm = mountPoint.TrimEnd('/');
        if (string.IsNullOrEmpty(norm))
            return;

        var esc = ConsoleUiHelper.RunProcessCapture("systemd-escape", ["--path", norm]);
        if (esc.ExitCode == 0 && !string.IsNullOrWhiteSpace(esc.StdOut))
        {
            string unitBase = esc.StdOut.Trim();
            ConsoleUiHelper.RunProcessCapture("systemctl", ["stop", $"{unitBase}.automount", $"{unitBase}.mount"]);
        }

        var um = ConsoleUiHelper.RunProcessCapture("umount", [norm]);
        if (um.ExitCode != 0)
        {
            ConsoleUiHelper.RunProcessCapture("umount", ["-l", norm]);
        }
    }

    private static void ManageMountedLinuxShares(string webPath, string workerPath)
    {
        while (true)
        {
            try { Console.Clear(); } catch { }
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("===============================================================");
            Console.WriteLine("      УПРАВЛЕНИЕ И УДАЛЕНИЕ ПРИМОНТИРОВАННЫХ SMB-ШАР (LINUX)   ");
            Console.WriteLine("===============================================================");
            Console.ResetColor();

            var uidRes = ConsoleUiHelper.RunProcessCapture("id", ["-u"]);
            if (uidRes.ExitCode != 0 || uidRes.StdOut.Trim() != "0")
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("[-] Для отмонтирования и удаления шар из /etc/fstab требуются права root.");
                Console.WriteLine("    Запустите конфигуратор командой: sudo rev-dcs master conf");
                Console.ResetColor();
                ConsoleUiHelper.Pause();
                return;
            }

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
                ConsoleUiHelper.Pause();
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
                ConsoleUiHelper.Pause();
                continue;
            }

            try
            {
                Console.WriteLine("\n[1/4] Остановка automount и отмонтирование из ОС...");
                StopAndUnmountLinuxMount(target.MountPoint);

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
                ConsoleUiHelper.RunProcessCapture("systemctl", ["daemon-reload"]);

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

                Console.Write("[4/4] Также убрать путь из настроек ЦУ (WatchPath / OutputDir / AllowedRoots)? (y/n) [y]: ");
                var cleanCfg = Console.ReadLine()?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(cleanCfg) || cleanCfg == "y" || cleanCfg == "д" || cleanCfg == "yes")
                {
                    foreach (string cfgPath in new[] { webPath, workerPath })
                    {
                        ConsoleUiHelper.UpdateConfig(cfgPath, doc =>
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

                var mpCheck = ConsoleUiHelper.RunProcessCapture("mountpoint", ["-q", target.MountPoint]);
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

            ConsoleUiHelper.Pause();
        }
    }

    private static void PromptLinuxServiceRestartIfApplicable()
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/var/lib/doccontrol"))
            return;

        var uidRes = ConsoleUiHelper.RunProcessCapture("id", ["-u"]);
        if (uidRes.ExitCode != 0 || uidRes.StdOut.Trim() != "0")
            return;

        Console.Write("\nПерезапустить службы dcs-web и dcs-worker сейчас, чтобы сразу применить изменения? (y/n) [y]: ");
        var ans = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(ans) || ans == "y" || ans == "д" || ans == "yes")
        {
            var r1 = ConsoleUiHelper.RunProcessCapture("systemctl", ["restart", "dcs-web.service", "dcs-worker.service"]);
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

    // ══════════════════════════════════════════════════════════════════════
    // 4. ОБРАБОТКА ДОКУМЕНТОВ, ПЕЧАТЬ И ЛИМИТЫ РАЗМЕРА
    // ══════════════════════════════════════════════════════════════════════
    public static void MenuProcessingAndStamp(string webPath, string workerPath)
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

            var stamp = ConsoleUiHelper.GetStampConfig(webPath) ?? ConsoleUiHelper.GetStampConfig(workerPath);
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

    private static void ConfigureMaxPackageSize(string webPath, string workerPath)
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
            ConsoleUiHelper.Pause();
            return;
        }

        void UpdateWorker(string path) => ConsoleUiHelper.UpdateConfig(path, doc =>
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
        ConsoleUiHelper.Pause();
    }

    private static void ConfigureMaxVersionSize(string webPath, string workerPath)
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
            ConsoleUiHelper.Pause();
            return;
        }

        void UpdateWorker(string path) => ConsoleUiHelper.UpdateConfig(path, doc =>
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
        ConsoleUiHelper.Pause();
    }

    private static void ConfigureStampSettings(string webPath, string workerPath)
    {
        while (true)
        {
            try { Console.Clear(); } catch { }
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("===============================================================");
            Console.WriteLine("       НАСТРОЙКИ ПЕЧАТИ И НАЛОЖЕНИЯ QR-КОДА НА ЧЕРТЕЖИ         ");
            Console.WriteLine("===============================================================");
            Console.ResetColor();

            var stamp = ConsoleUiHelper.GetStampConfig(webPath) ?? ConsoleUiHelper.GetStampConfig(workerPath);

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
            Console.WriteLine(" 10. Сбросить к ГОСТ по умолчанию");
            Console.WriteLine("  0. Назад");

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
                    ConsoleUiHelper.UpdateStampConfig(webPath, workerPath, s => s["PositioningMode"] = newMode);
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
                    ConsoleUiHelper.UpdateStampConfig(webPath, workerPath, s => s["BadgeType"] = newBadge);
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
                        ConsoleUiHelper.UpdateStampConfig(webPath, workerPath, s => s["BadgeText"] = newText);
                    }
                    break;

                case "4":
                    Console.Write($"\nВведите максимальный (базовый) размер QR в мм (14 - 50) [текущий: {maxQrSize}]: ");
                    var maxInput = Console.ReadLine()?.Trim().Replace(',', '.');
                    float newMax = float.TryParse(maxInput, NumberStyles.Float, CultureInfo.InvariantCulture, out float pMax) && pMax >= 10 && pMax <= 100
                        ? pMax
                        : (float.TryParse(maxQrSize, out float curM) ? curM : 20.0f);

                    Console.Write($"Введите минимальный размер QR при адаптивном сжатии в мм (10 - 25) [текущий: {minQrSize}]: ");
                    var minInput = Console.ReadLine()?.Trim().Replace(',', '.');
                    float newMin = float.TryParse(minInput, NumberStyles.Float, CultureInfo.InvariantCulture, out float pMin) && pMin >= 8 && pMin <= newMax
                        ? pMin
                        : (float.TryParse(minQrSize, out float curMn) ? curMn : 14.0f);

                    ConsoleUiHelper.UpdateStampConfig(webPath, workerPath, s =>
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
                    ConsoleUiHelper.UpdateStampConfig(webPath, workerPath, s => s["EccLevel"] = newEcc);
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
                    ConsoleUiHelper.UpdateStampConfig(webPath, workerPath, s =>
                    {
                        s["TargetPages"] = newPages;
                        s["PageRange"] = newPageRange;
                    });
                    break;

                case "7":
                    Console.WriteLine($"\nТекущий базовый URL: {(string.IsNullOrEmpty(url) ? "(не задан)" : url)}");
                    Console.WriteLine("Примеры: https://verify.company.local/v/ или http://192.0.2.10:5000/v/");
                    Console.WriteLine("Оставьте пустым для кодирования только номера версии (например, '000008').");
                    Console.Write("Введите URL: ");
                    var newUrl = Console.ReadLine()?.Trim();
                    ConsoleUiHelper.UpdateStampConfig(webPath, workerPath, s => s["VerificationBaseUrl"] = newUrl ?? "");
                    break;

                case "8":
                    Console.Write($"\nВведите смещение по горизонтали OffsetX в мм [текущее: {offsetX}]: ");
                    var oxStr = Console.ReadLine()?.Trim().Replace(',', '.');
                    Console.Write($"Введите смещение по вертикали OffsetY в мм [текущее: {offsetY}]: ");
                    var oyStr = Console.ReadLine()?.Trim().Replace(',', '.');
                    if (float.TryParse(oxStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float ox) &&
                        float.TryParse(oyStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float oy))
                    {
                        ConsoleUiHelper.UpdateStampConfig(webPath, workerPath, s =>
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
                    if (float.TryParse(mxStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float mx) &&
                        float.TryParse(myStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float my))
                    {
                        ConsoleUiHelper.UpdateStampConfig(webPath, workerPath, s =>
                        {
                            s["ManualA4X"] = mx;
                            s["ManualA4Y"] = my;
                        });
                    }
                    break;

                case "10":
                    ConsoleUiHelper.UpdateStampConfig(webPath, workerPath, s =>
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
    // 6. СИСТЕМНЫЕ НАСТРОЙКИ
    // ══════════════════════════════════════════════════════════════════════
    public static void MenuSystem(string webPath, string workerPath)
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
                    var opts = new TimeDisplayOptions { Mode = tMode, TimeZoneId = tTz, ManualOffsetMinutes = tOff };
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
                    ConsoleUiHelper.Pause();
                    break;
                case "2":
                    RepairDefaultSettings(webPath, workerPath);
                    ConsoleUiHelper.Pause();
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

    private static void MenuTimeSettings(string webPath, string workerPath)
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

            var currentOpts = new TimeDisplayOptions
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
                    ConsoleUiHelper.UpdateConfig(cfgPath, doc =>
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
                    ConsoleUiHelper.Pause();
                    break;

                case "2":
                    SaveTimeConfig(t => t["Mode"] = "System");
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"\n[OK] Режим времени установлен на: System ({TimeZoneInfo.Local.Id}).");
                    Console.ResetColor();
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

                            if (OperatingSystem.IsLinux() && ConsoleUiHelper.RunProcessCapture("id", ["-u"]).StdOut.Trim() == "0")
                            {
                                Console.Write($"Применить '{tzInfo.Id}' также на уровне ОС (timedatectl), чтобы логи Serilog и systemd тоже шли в этом времени? (y/n) [y]: ");
                                var osAns = Console.ReadLine()?.Trim().ToLowerInvariant();
                                if (string.IsNullOrEmpty(osAns) || osAns == "y" || osAns == "д" || osAns == "yes")
                                {
                                    var tdRes = ConsoleUiHelper.RunProcessCapture("timedatectl", ["set-timezone", tzInfo.Id]);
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
                    ConsoleUiHelper.Pause();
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
                    ConsoleUiHelper.Pause();
                    break;
            }
        }
    }

    private static string ResolveMasterTimeZoneId(string ianaId, string windowsId)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(ianaId).Id; }
        catch
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(windowsId).Id; }
            catch { return OperatingSystem.IsWindows() ? windowsId : ianaId; }
        }
    }

    private static string? PromptMasterCustomTimeZoneId()
    {
        Console.Write("Введите ID часового пояса (например, Europe/Moscow или Russian Standard Time): ");
        return Console.ReadLine()?.Trim();
    }

    private static bool TryParseMasterManualOffsetMinutes(string? input, out int offsetMinutes)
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

    private static void ConfigureLogLevel(string webPath, string workerPath)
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

        void SetLevel(string path) => ConsoleUiHelper.UpdateConfig(path, doc =>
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

    private static void RepairDefaultSettings(string webPath, string workerPath)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.Write("\nВНИМАНИЕ: Все настройки appsettings.json будут сброшены к эталонным значениям по умолчанию. Продолжить? (y/n) [n]: ");
        Console.ResetColor();
        var confirm = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (confirm != "y" && confirm != "д" && confirm != "yes")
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
                    ? new[] { "C:\\DocControl\\Data" }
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
            UserActionsLog = new
            {
                IsEnabled = true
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
        byte[] bytes = new UTF8Encoding(false).GetBytes(serialized);
        ConsoleUiHelper.WriteConfigFilePreservingOwnership(webPath, bytes);

        if (!string.IsNullOrWhiteSpace(workerPath))
            ConsoleUiHelper.WriteConfigFilePreservingOwnership(workerPath, bytes);

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[OK] Конфигурация успешно сброшена на эталонную: {webPath}");
        Console.ResetColor();
    }

    private static void ConfigureUserActionsLog(string webPath, string workerPath)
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
            bool isEnabled = true;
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
                        isEnabled = auditObj["IsEnabled"]?.GetValue<bool>() ?? true;
                        logAdmin = auditObj["LogAdminActions"]?.GetValue<bool>() ?? true;
                        interval = auditObj["RollingInterval"]?.GetValue<string>() ?? "Day";
                        retained = auditObj["RetainedFileCountLimit"]?.GetValue<int>() ?? 30;
                        maxMb = auditObj["FileSizeLimitMb"]?.GetValue<int>() ?? 50;
                    }
                }
                catch { }
            }

            Console.WriteLine($"  Ведение журнала (IsEnabled):                   {(isEnabled ? "ВКЛЮЧЕНО (по умолчанию)" : "ОТКЛЮЧЕНО")}");
            Console.WriteLine($"  Логировать действия Администратора (LogAdmin): {(logAdmin ? "ДА (пишутся все)" : "НЕТ (исключать Администратора)")}");
            Console.WriteLine($"  Интервал ротации (RollingInterval):             {interval}");
            Console.WriteLine($"  Хранить файлов ротации (RetainedCount):         {retained}");
            Console.WriteLine($"  Лимит размера файла (FileSizeLimitMb):          {(maxMb > 0 ? $"{maxMb} МБ" : "без ограничений")}");
            Console.WriteLine("  Файл:                                           user_actions.log (в папке logs/)");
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

    private static void SaveUserActionsAuditSettings(
        string webPath,
        string workerPath,
        bool isEnabled,
        bool logAdmin,
        string interval,
        int retained,
        int maxMb)
    {
        var paths = new List<string> { webPath, workerPath };
        string repoRoot = FindRepoRoot(AppDomain.CurrentDomain.BaseDirectory) ?? Directory.GetCurrentDirectory();
        paths.Add(Path.Combine(repoRoot, "src", "DocumentControl.Web", "bin", "Debug", "net8.0", "appsettings.json"));
        paths.Add(Path.Combine(repoRoot, "src", "DocumentControl.Worker", "bin", "Debug", "net8.0", "appsettings.json"));

        foreach (string path in paths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ConsoleUiHelper.UpdateConfig(path, doc =>
            {
                var auditObj = doc["UserActionsLog"]?.AsObject() ?? new JsonObject();
                auditObj["IsEnabled"] = isEnabled;
                auditObj["LogAdminActions"] = logAdmin;
                auditObj["RollingInterval"] = interval;
                auditObj["RetainedFileCountLimit"] = retained;
                auditObj["FileSizeLimitMb"] = maxMb;
                auditObj["FileName"] = "user_actions.log";
                doc["UserActionsLog"] = auditObj;
            });
        }
    }
}
