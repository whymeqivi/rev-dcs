using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DocumentControl.Verifier.Configurator.Modules;

/// <summary>
/// Модуль самодиагностики узла верификатора, включая проверку и автопатч устаревших конфигов Nginx (M-8).
/// </summary>
internal static partial class DiagnosticsModule
{
    [GeneratedRegex(@"^([ \t]*)location[ \t]+/api/v1/([ \t]*\{)", RegexOptions.Multiline)]
    private static partial Regex LegacyCaseSensitiveApiLocationRegex();

    [GeneratedRegex(@"^([ \t]*)location[ \t]+~\*[ \t]+\^/api/v1/([ \t]*\{)", RegexOptions.Multiline)]
    private static partial Regex ModernCaseInsensitiveApiLocationRegex();

    public static void RunDiagnostics(string path, string repoRoot)
    {
        try { Console.Clear(); } catch { }
        ConsoleUiHelper.PrintHeader();
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("─── 🧪 ДИАГНОСТИКА ГОТОВНОСТИ EDGE-УЗЛА ВЕРИФИКАТОРА ───");
        Console.ResetColor();
        Console.WriteLine();

        if (!File.Exists(path))
        {
            ConsoleUiHelper.PrintError("[CRITICAL] Файл конфигурации appsettings.json не найден!");
            ConsoleUiHelper.Pause();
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
            ConsoleUiHelper.PrintSuccess("  [+] Kestrel работает через UNIX Domain Socket.");
        }
        else if (isLoopback)
        {
            ConsoleUiHelper.PrintSuccess($"  [+] Kestrel привязан к локальному Loopback ({ip}:{port}). Прямой доступ извне заблокирован.");
        }
        else
        {
            ConsoleUiHelper.PrintError($"  [-] ВНИМАНИЕ: Kestrel слушает '{ip}:{port}'! Верификатор в публичной сети без Nginx!");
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
            ConsoleUiHelper.PrintError("  [-] Sync RouteToken не настроен или формат неверный.");
        }
        else
        {
            ConsoleUiHelper.PrintSuccess($"  [+] Sync RouteToken корректен (длина: {syncToken.Length}).");
        }

        if (string.IsNullOrWhiteSpace(healthToken) || healthToken.Length < 8)
        {
            ConsoleUiHelper.PrintError("  [-] Health RouteToken не настроен или формат неверный.");
        }
        else if (healthToken.Equals(syncToken, StringComparison.OrdinalIgnoreCase))
        {
            ConsoleUiHelper.PrintError("  [-] ОШИБКА: HealthRouteToken совпадает с SyncRouteToken! Значения токенов должны отличаться.");
        }
        else
        {
            ConsoleUiHelper.PrintSuccess("  [+] Health RouteToken корректен и отличается от Sync токена.");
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
            ConsoleUiHelper.PrintError("  [-] Публичный ключ DCS Master отсутствует! Синхронизация версий работать не будет.");
        }
        else if (SyncSecurityModule.TryValidateEd25519PublicKey(pubKey, out string keyValidationError))
        {
            ConsoleUiHelper.PrintSuccess($"  [+] Публичный ключ Ed25519 криптографически валиден (32 байта, {pubKey.Length} симв.).");
        }
        else
        {
            ConsoleUiHelper.PrintError($"  [-] Невалидный публичный ключ Ed25519: {keyValidationError}");
        }

        // 4. Проверка базы данных SQLite
        Console.WriteLine("\n[4/5] Проверка хранилища SQLite...");
        string fullDbPath = ServiceDeploymentModule.ResolveVerifierDbPath(doc["Database"]?["Path"]?.ToString(), repoRoot);
        string? dbDir = Path.GetDirectoryName(fullDbPath);

        try
        {
            if (!string.IsNullOrEmpty(dbDir) && !Directory.Exists(dbDir))
                Directory.CreateDirectory(dbDir);

            string testFile = Path.Combine(dbDir ?? ".", $".test_perm_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(testFile, "test");
            File.Delete(testFile);
            ConsoleUiHelper.PrintSuccess($"  [+] Директория базы данных доступна на запись: {dbDir}");
        }
        catch (Exception ex)
        {
            ConsoleUiHelper.PrintError($"  [-] Ошибка доступа к директории базы данных: {ex.Message}");
        }

        // 5. Проверка Nginx и диагностика старых инсталляций (M-8)
        Console.WriteLine("\n[5/5] Проверка веб-сервера Nginx...");
        string? nginxExe = NginxConfigModule.FindNginxExecutable();
        if (!string.IsNullOrEmpty(nginxExe))
        {
            ConsoleUiHelper.PrintSuccess($"  [+] Nginx обнаружен в системе: {nginxExe}");
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("  [!] Nginx не найден в системном PATH. Убедитесь, что веб-сервер установлен и настроен.");
            Console.ResetColor();
        }

        CheckAndPatchInstalledNginxConfigs(path, repoRoot, nginxExe);

        Console.WriteLine("\nДиагностика завершена.");
        ConsoleUiHelper.Pause();
    }

    private static void CheckAndPatchInstalledNginxConfigs(string path, string repoRoot, string? nginxExe)
    {
        var nginxCfg = NginxConfigModule.GetNginxConfigSettings(path, repoRoot);
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(nginxCfg.ExportPath))
            candidates.Add(nginxCfg.ExportPath);

        candidates.Add("/etc/nginx/sites-available/dcs-verifier.conf");
        candidates.Add("/etc/nginx/conf.d/dcs-verifier.conf");

        var visited = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        bool anyFound = false;

        foreach (string rawCandidate in candidates)
        {
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(rawCandidate);
            }
            catch
            {
                continue;
            }

            if (!visited.Add(fullPath) || !File.Exists(fullPath))
                continue;

            anyFound = true;
            InspectAndOfferPatchForNginxFile(fullPath, nginxExe);
        }

        if (!anyFound)
        {
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine("  [i] Развёрнутый файл dcs-verifier.conf для проверки location /api/v1/ не найден.");
            Console.ResetColor();
        }
    }

    private static void InspectAndOfferPatchForNginxFile(string confFile, string? nginxExe)
    {
        string content;
        try
        {
            content = File.ReadAllText(confFile);
        }
        catch (Exception ex)
        {
            ConsoleUiHelper.PrintError($"  [-] Не удалось прочитать {confFile}: {ex.Message}");
            return;
        }

        if (LegacyCaseSensitiveApiLocationRegex().IsMatch(content))
        {
            ConsoleUiHelper.PrintWarning($"Обнаружен устаревший регистрозависимый 'location /api/v1/' в файле: {confFile}");
            Console.WriteLine("      Это может позволить обход фильтрации IP в Nginx запросами вида /API/V1/... (ASP.NET Core нечувствителен к регистру).");
            Console.Write("  Пропатчить автоматически на 'location ~* ^/api/v1/' с созданием .bak и проверкой nginx -t? (y/n) [y]: ");

            var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
            if (answer != null && (string.IsNullOrEmpty(answer) || answer == "y" || answer == "yes" || answer == "д"))
            {
                try
                {
                    string backupPath = $"{confFile}.bak";
                    File.Copy(confFile, backupPath, overwrite: true);

                    string patched = LegacyCaseSensitiveApiLocationRegex().Replace(content, "$1location ~* ^/api/v1/$2");
                    File.WriteAllText(confFile, patched, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                    ConsoleUiHelper.PrintSuccess($"  [+] Конфиг обновлён на 'location ~* ^/api/v1/': {confFile}");
                    Console.WriteLine($"      Резервная копия сохранена: {backupPath}");

                    if (!string.IsNullOrEmpty(nginxExe))
                    {
                        string mainConf = NginxConfigModule.GetDefaultMainNginxConfigPath(nginxExe);
                        string? confArg = File.Exists(mainConf) ? mainConf : null;
                        var (exitCode, stdout, stderr, error) = NginxConfigModule.RunNginxTestCommand(nginxExe, confArg);

                        if (error != null)
                        {
                            ConsoleUiHelper.PrintWarning($"Не удалось выполнить nginx -t: {error}");
                        }
                        else
                        {
                            if (!string.IsNullOrWhiteSpace(stdout)) Console.WriteLine(stdout);
                            if (!string.IsNullOrWhiteSpace(stderr)) Console.WriteLine(stderr);

                            if (exitCode == 0)
                                ConsoleUiHelper.PrintSuccess("  [+] Проверка 'nginx -t' пройдена успешно!");
                            else
                                ConsoleUiHelper.PrintError($"  [-] Команда 'nginx -t' завершилась с кодом {exitCode}. Проверьте конфиг (бэкап: {backupPath}).");
                        }
                    }
                    else
                    {
                        Console.ForegroundColor = ConsoleColor.Yellow;
                        Console.WriteLine("  [!] Утилита nginx не найдена — выполните 'nginx -t' вручную перед перезагрузкой.");
                        Console.ResetColor();
                    }
                }
                catch (Exception ex)
                {
                    ConsoleUiHelper.PrintError($"  [-] Ошибка при патчинге {confFile}: {ex.Message}");
                }
            }
        }
        else if (ModernCaseInsensitiveApiLocationRegex().IsMatch(content))
        {
            ConsoleUiHelper.PrintSuccess($"  [+] Конфиг Nginx ({confFile}) использует регистронезависимый 'location ~* ^/api/v1/'.");
        }
    }
}
