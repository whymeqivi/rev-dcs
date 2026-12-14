using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DocumentControl.Application.Common;
using DocumentControl.Infrastructure.Security;
using Org.BouncyCastle.Crypto.Parameters;

namespace DocumentControl.Configurator.Modules;

/// <summary>
/// Модуль управления мастер-ключом Ed25519 (генерация без TOCTOU, сохранение uid:gid на Linux, проверка прав и экспорт).
/// </summary>
internal static class Ed25519KeyModule
{
    public static void ShowMasterKeyManagement(string repoRoot, string webSettingsPath, string workerSettingsPath)
    {
        while (true)
        {
            try { Console.Clear(); } catch { }
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("===============================================================");
            Console.WriteLine("   🔑 УПРАВЛЕНИЕ МАСТЕР-КЛЮЧОМ DCS (Ed25519) И ЭКСПОРТ ДЛЯ НОД  ");
            Console.WriteLine("===============================================================");
            Console.ResetColor();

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
                    byte[] seed = ReadKeySeedBytes(absoluteKeyPath);
                    try
                    {
                        string fullHex = Convert.ToHexString(seed).ToLowerInvariant();
                        seedMasked = $"{fullHex[..4]}...{fullHex[^4..]} (32 байта, надежно скрыт)";

                        var privParams = new Ed25519PrivateKeyParameters(seed, 0);
                        var pubParams = privParams.GeneratePublicKey();
                        pubKeyBytes = pubParams.GetEncoded();
                        pubHex = Convert.ToHexString(pubKeyBytes).ToLowerInvariant();
                        pubB64 = Convert.ToBase64String(pubKeyBytes);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(seed);
                    }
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
                    ConsoleUiHelper.Pause();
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
                    ConsoleUiHelper.Pause();
                    break;

                case "3":
                    GenerateNewMasterKey(absoluteKeyPath, fileExists);
                    ConsoleUiHelper.Pause();
                    break;

                case "4":
                    if (fileExists)
                    {
                        FixKeyPermissions(absoluteKeyPath);
                        ConsoleUiHelper.Pause();
                    }
                    break;

                case "5":
                    ChangeKeyPathInConfig(webSettingsPath, workerSettingsPath, configuredRelPath);
                    ConsoleUiHelper.Pause();
                    break;

                default:
                    break;
            }
        }
    }

    public static string ResolveMasterKeyPath(string repoRoot, string webSettingsPath, string workerSettingsPath)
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

    public static byte[] ReadKeySeedBytes(string absoluteKeyPath)
    {
        byte[] raw = File.ReadAllBytes(absoluteKeyPath);
        if (raw.Length == 32)
            return raw;

        string txt = Encoding.UTF8.GetString(raw).Trim('\uFEFF', ' ', '\r', '\n', '\t');
        byte[] seed;
        if (txt.Length == 64)
            seed = Convert.FromHexString(txt);
        else if (txt.Length == 44)
            seed = Convert.FromBase64String(txt);
        else
            throw new FormatException($"Длина содержимого файла ({txt.Length}) не соответствует 64 hex или 44 base64.");

        if (seed.Length != 32)
            throw new FormatException($"Размер seed не равен 32 байтам ({seed.Length}).");

        return seed;
    }

    private static void GenerateNewMasterKey(string keyPath, bool alreadyExists)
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
            if (confirm != "y" && confirm != "д" && confirm != "yes") return;
        }

        byte[] seed = new byte[32];
        byte[] hexBytes = Array.Empty<byte>();
        try
        {
            string? dir = Path.GetDirectoryName(keyPath);
            if (!string.IsNullOrEmpty(dir))
            {
                if (!Directory.Exists(dir))
                {
                    KeyPermissionValidator.EnsureSecureDirectory(dir);
                    if (OperatingSystem.IsLinux() && Directory.Exists("/var/lib/doccontrol"))
                        ConsoleUiHelper.TryChownToServiceUser(dir);
                }
            }

            RandomNumberGenerator.Fill(seed);
            string hex = Convert.ToHexString(seed).ToLowerInvariant();
            hexBytes = Encoding.UTF8.GetBytes(hex);

            // Атомарная запись без TOCTOU; на Linux при перезаписи сохраняет uid:gid (doccontrol:doccontrol)
            ConsoleUiHelper.WriteSensitiveFile(keyPath, hexBytes);

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"\n[OK] Новый мастер-ключ успешно создан: {keyPath}");
            Console.WriteLine("[OK] На файл установлены строгие права доступа (chmod 600 / закрытый NTFS ACL без DPAPI).");
            Console.ResetColor();
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"\n[-] Ошибка создания ключа: {ex.Message}");
            Console.ResetColor();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            if (hexBytes.Length > 0)
                CryptographicOperations.ZeroMemory(hexBytes);
        }
    }

    private static void FixKeyPermissions(string keyPath)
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

    private static void ExportPublicKeyToFile(string repoRoot, string pubHex)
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

    private static void ChangeKeyPathInConfig(string webPath, string workerPath, string currentRelPath)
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
                ConsoleUiHelper.UpdateConfig(p, root =>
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

    private static void CopyToClipboard(string text)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var psi = new ProcessStartInfo("clip.exe")
                {
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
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
                    var psi = new ProcessStartInfo("wl-copy")
                    {
                        RedirectStandardInput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using var p = Process.Start(psi);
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
                    var psi = new ProcessStartInfo("xclip", "-selection clipboard")
                    {
                        RedirectStandardInput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using var p = Process.Start(psi);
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
}
