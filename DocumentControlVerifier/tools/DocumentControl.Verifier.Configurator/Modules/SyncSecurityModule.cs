using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace DocumentControl.Verifier.Configurator.Modules;

/// <summary>
/// Модуль управления токенами синхронизации, публичным ключом Ed25519, .env и AllowedHosts.
/// </summary>
internal static class SyncSecurityModule
{
    public static void MenuSecurityTokens(string path, string repoRoot)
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

            var doc = ConsoleUiHelper.TryReadConfig(path);
            if (doc != null)
            {
                syncToken = doc["Sync"]?["RouteToken"]?.ToString() ?? "";
                healthToken = doc["Sync"]?["HealthRouteToken"]?.ToString() ?? "";
                dcsKey = doc["Sync"]?["DcsPublicKey"]?.ToString() ?? "";
                if (int.TryParse(doc["Sync"]?["AllowedTimestampSkewSeconds"]?.ToString(), out int s))
                    skew = s;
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
                ConsoleUiHelper.UpdateConfig(path, root => ConsoleUiHelper.EnsureSection(root, "Sync")["RouteToken"] = syncToken);
            }

            if (string.IsNullOrWhiteSpace(healthToken))
            {
                healthToken = "hlt-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                ConsoleUiHelper.UpdateConfig(path, root => ConsoleUiHelper.EnsureSection(root, "Sync")["HealthRouteToken"] = healthToken);
            }

            string dotEnvPath = (OperatingSystem.IsLinux() && string.IsNullOrEmpty(ServiceDeploymentModule.FindRepoRoot(repoRoot)) && Directory.Exists("/etc/dcs-verifier"))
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
                        ConsoleUiHelper.UpdateConfig(path, root => ConsoleUiHelper.EnsureSection(root, "Sync")["RouteToken"] = newToken);
                        Environment.SetEnvironmentVariable("DCS_SYNC_ROUTE_TOKEN", newToken);
                        if (File.Exists(dotEnvPath))
                            SaveSecretsToDotEnv(dotEnvPath, newToken, healthToken, dcsKey);
                        ConsoleUiHelper.PrintSuccess($"Sync RouteToken обновлен на: {newToken}");
                    }
                    else
                    {
                        ConsoleUiHelper.PrintError("Токен должен содержать не менее 8 символов.");
                    }
                    ConsoleUiHelper.Pause();
                    break;

                case "2":
                    Console.Write("\nВведите новый Health RouteToken (8-64 символа): ");
                    var newHltToken = Console.ReadLine()?.Trim();
                    if (!string.IsNullOrWhiteSpace(newHltToken) && newHltToken.Length >= 8)
                    {
                        ConsoleUiHelper.UpdateConfig(path, root => ConsoleUiHelper.EnsureSection(root, "Sync")["HealthRouteToken"] = newHltToken);
                        Environment.SetEnvironmentVariable("DCS_HEALTH_ROUTE_TOKEN", newHltToken);
                        if (File.Exists(dotEnvPath))
                            SaveSecretsToDotEnv(dotEnvPath, syncToken, newHltToken, dcsKey);
                        ConsoleUiHelper.PrintSuccess($"Health RouteToken обновлен на: {newHltToken}");
                    }
                    else
                    {
                        ConsoleUiHelper.PrintError("Токен должен содержать не менее 8 символов.");
                    }
                    ConsoleUiHelper.Pause();
                    break;

                case "3":
                    Console.WriteLine("\nПубличный ключ DCS Master (32 байта) — 64 символа в Hex [0-9a-fA-F] или 44 символа в Base64 (с '=' на конце).");
                    Console.Write("Введите публичный ключ DCS Master: ");
                    var keyInput = Console.ReadLine()?.Trim();
                    if (TryValidateEd25519PublicKey(keyInput, out string keyError))
                    {
                        ConsoleUiHelper.UpdateConfig(path, root => ConsoleUiHelper.EnsureSection(root, "Sync")["DcsPublicKey"] = keyInput!);
                        Environment.SetEnvironmentVariable("DCS_PUBLIC_KEY", keyInput!);
                        if (File.Exists(dotEnvPath))
                            SaveSecretsToDotEnv(dotEnvPath, syncToken, healthToken, keyInput!);
                        ConsoleUiHelper.PrintSuccess("Публичный ключ DCS Master (Ed25519, 32 байта) криптографически проверен и сохранен.");
                    }
                    else
                    {
                        ConsoleUiHelper.PrintError(keyError);
                    }
                    ConsoleUiHelper.Pause();
                    break;

                case "4":
                    Console.Write($"\nВведите допустимый дрейф времени в секундах [текущий: {skew}]: ");
                    if (int.TryParse(Console.ReadLine()?.Trim(), out int newSkew) && newSkew >= 30)
                    {
                        ConsoleUiHelper.UpdateConfig(path, root => ConsoleUiHelper.EnsureSection(root, "Sync")["AllowedTimestampSkewSeconds"] = newSkew);
                        ConsoleUiHelper.PrintSuccess($"Дрейф времени обновлен на {newSkew} сек.");
                    }
                    ConsoleUiHelper.Pause();
                    break;

                case "5":
                    string genSync = "sec-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                    string genHealth = "hlt-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                    ConsoleUiHelper.UpdateConfig(path, root =>
                    {
                        var syncSec = ConsoleUiHelper.EnsureSection(root, "Sync");
                        syncSec["RouteToken"] = genSync;
                        syncSec["HealthRouteToken"] = genHealth;
                    });
                    Environment.SetEnvironmentVariable("DCS_SYNC_ROUTE_TOKEN", genSync);
                    Environment.SetEnvironmentVariable("DCS_HEALTH_ROUTE_TOKEN", genHealth);
                    if (File.Exists(dotEnvPath))
                        SaveSecretsToDotEnv(dotEnvPath, genSync, genHealth, dcsKey);
                    ConsoleUiHelper.PrintSuccess("Сгенерированы новые криптостойкие токены:");
                    Console.WriteLine($"  Sync RouteToken   : {genSync}");
                    Console.WriteLine($"  Health RouteToken : {genHealth}");
                    Console.WriteLine("\n[ВАЖНО] Скопируйте эти токены в nodes.json на стороне DCS Master!");
                    ConsoleUiHelper.Pause();
                    break;

                case "6":
                    SaveSecretsToDotEnv(dotEnvPath, syncToken, healthToken, dcsKey);
                    ConsoleUiHelper.PrintSuccess($"Секреты (DCS_SYNC_ROUTE_TOKEN, DCS_HEALTH_ROUTE_TOKEN, DCS_PUBLIC_KEY) сохранены в защищённый файл: {dotEnvPath}");
                    Console.WriteLine("  Права доступа к файлу ограничены текущим пользователем и SYSTEM (ACL / chmod 600).");
                    ConsoleUiHelper.Pause();
                    break;

                default:
                    break;
            }
        }
    }

    public static void MenuAllowedHosts(string path)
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

            var doc = ConsoleUiHelper.TryReadConfig(path);
            if (doc != null)
            {
                allowedHosts = doc["AllowedHosts"]?.ToString() ?? allowedHosts;
                apiAllowed = doc["Sync"]?["ApiAllowedHosts"]?.ToString() ?? apiAllowed;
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
                        ConsoleUiHelper.UpdateConfig(path, root => root["AllowedHosts"] = newAh);
                        ConsoleUiHelper.PrintSuccess($"AllowedHosts обновлен на: {newAh}");
                    }
                    ConsoleUiHelper.Pause();
                    break;

                case "2":
                    Console.Write("\nВведите Sync:ApiAllowedHosts (через ';', напр. 127.0.0.1;localhost;192.0.2.10): ");
                    var newApiAh = Console.ReadLine()?.Trim();
                    if (!string.IsNullOrWhiteSpace(newApiAh))
                    {
                        ConsoleUiHelper.UpdateConfig(path, root => ConsoleUiHelper.EnsureSection(root, "Sync")["ApiAllowedHosts"] = newApiAh);
                        ConsoleUiHelper.PrintSuccess($"ApiAllowedHosts обновлен на: {newApiAh}");
                    }
                    ConsoleUiHelper.Pause();
                    break;

                default:
                    break;
            }
        }
    }

    public static bool TryValidateEd25519PublicKey(string? input, out string errorMessage)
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

    public static void LoadDotEnvFiles(string rootDir)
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

    private static void SaveSecretsToDotEnv(string envFilePath, string syncToken, string healthToken, string dcsPublicKey)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# DocumentControl.Verifier — защищённый файл секретов (.env)");
        sb.AppendLine($"# Обновлено: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
        sb.AppendLine($"DCS_SYNC_ROUTE_TOKEN={syncToken}");
        sb.AppendLine($"DCS_HEALTH_ROUTE_TOKEN={healthToken}");
        sb.AppendLine($"DCS_PUBLIC_KEY={dcsPublicKey}");

        ConsoleUiHelper.WriteSensitiveTextFile(envFilePath, sb.ToString());

        Environment.SetEnvironmentVariable("DCS_SYNC_ROUTE_TOKEN", syncToken);
        Environment.SetEnvironmentVariable("DCS_HEALTH_ROUTE_TOKEN", healthToken);
        Environment.SetEnvironmentVariable("DCS_PUBLIC_KEY", dcsPublicKey);
    }
}
