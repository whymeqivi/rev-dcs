using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using DocumentControl.Application.Common;
using DocumentControl.Application.Options;

namespace DocumentControl.Configurator.Modules;

/// <summary>
/// Модуль просмотра текущей конфигурации, диагностики портов, прав доступа и путей ФС.
/// </summary>
internal static class DiagnosticsModule
{
    public static void ShowConfig(string webPath, string workerPath)
    {
        try { Console.Clear(); } catch { }
        ConsoleUiHelper.PrintHeader();

        string path = File.Exists(webPath) ? webPath : workerPath;
        if (!File.Exists(path))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Файл конфигурации не найден: {webPath}");
            Console.ResetColor();
            ConsoleUiHelper.Pause();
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
            var previewOpts = new TimeDisplayOptions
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

        ConsoleUiHelper.Pause();
    }

    public static void CheckMasterPortConflictInMenu(string rawUrls)
    {
        try
        {
            var activeListeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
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
        catch
        {
            // Ignore network inspection errors
        }
    }

    public static List<(string AdapterName, string Ip)> GetActiveIpAddresses()
    {
        var list = new List<(string AdapterName, string Ip)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                foreach (var u in ni.GetIPProperties().UnicastAddresses)
                {
                    if (u.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        list.Add((ni.Name, u.Address.ToString()));
                    }
                }
            }
        }
        catch
        {
            // Ignore adapter enumeration failures
        }
        return list;
    }

    public static void TestPathPermissions()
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

        Console.WriteLine("\n[1/3] Проверка существования директории...");
        if (!Directory.Exists(path))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Директория '{path}' недоступна или не существует.");
            Console.ResetColor();
            return;
        }
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("[+] Директория доступна на чтение.");
        Console.ResetColor();

        Console.WriteLine("[2/3] Тестирование прав на запись тестового файла...");
        string testFile = Path.Combine(path, $".test_write_{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(testFile, "probe");
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("[+] Успешная запись тестового файла.");
            Console.ResetColor();

            Console.WriteLine("[3/3] Очистка тестового файла...");
            File.Delete(testFile);
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("[+] Тестовый файл удален. Права полного доступа подтверждены!");
            Console.ResetColor();
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Ошибка доступа на запись: {ex.Message}");
            Console.ResetColor();
        }
    }

    public static void WarnIfLinuxSandboxBlocked(string path)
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

    public static void TestDirectoryAccessAsServiceUser(string path, bool testWrite)
    {
        bool hasServiceUser = OperatingSystem.IsLinux() &&
                              ConsoleUiHelper.RunProcessCapture("id", ["-u", "doccontrol"]).ExitCode == 0 &&
                              ConsoleUiHelper.RunProcessCapture("id", ["-u"]).StdOut.Trim() == "0";

        string who = hasServiceUser ? "пользователя службы doccontrol" : "текущего пользователя";
        Console.WriteLine($"\nПроверка доступа к '{path}' от имени {who}...");

        if (hasServiceUser)
        {
            var readRes = ConsoleUiHelper.RunProcessCapture("runuser", ["-u", "doccontrol", "--", "test", "-r", path]);
            var execRes = ConsoleUiHelper.RunProcessCapture("runuser", ["-u", "doccontrol", "--", "test", "-x", path]);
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
                var touchRes = ConsoleUiHelper.RunProcessCapture("runuser", ["-u", "doccontrol", "--", "touch", probe]);
                if (touchRes.ExitCode == 0)
                {
                    ConsoleUiHelper.RunProcessCapture("runuser", ["-u", "doccontrol", "--", "rm", "-f", probe]);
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
                Console.WriteLine("[+] Запись и удаление тестового файла: OK.");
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
}
