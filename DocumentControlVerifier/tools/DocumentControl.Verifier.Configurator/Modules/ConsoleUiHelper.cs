using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DocumentControl.Verifier.Configurator.Modules;

/// <summary>
/// Общие UI-утилиты консоли, безопасная работа с конфигурацией JSON и файловыми правами.
/// </summary>
internal static class ConsoleUiHelper
{
    public static void PrintHeader()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("    DOCUMENT CONTROL VERIFIER — КОНСОЛЬНЫЙ КОНФИГУРАТОР        ");
        Console.WriteLine("          Настройка, изоляция и интеграция с Nginx             ");
        Console.WriteLine("===============================================================");
        Console.ResetColor();
    }

    public static void PrintSuccess(string message)
    {
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\n[OK] {message}");
        Console.ResetColor();
    }

    public static void PrintError(string message)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"\n[-] {message}");
        Console.ResetColor();
    }

    public static void PrintWarning(string message)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"\n[!] {message}");
        Console.ResetColor();
    }

    public static void Pause()
    {
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine("\nНажмите Enter для продолжения...");
        Console.ResetColor();
        Console.ReadLine();
    }

    public static JsonObject EnsureSection(JsonObject? root, string sectionName)
    {
        root ??= new JsonObject();
        if (root[sectionName] is not JsonObject obj)
        {
            obj = new JsonObject();
            root[sectionName] = obj;
        }
        return obj;
    }

    public static JsonNode? TryReadConfig(string path)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            return JsonNode.Parse(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    public static void UpdateConfig(string path, Action<JsonObject> mutator, bool protectFile = false)
    {
        try
        {
            JsonObject root;
            if (File.Exists(path))
            {
                if (protectFile)
                    SetSecureFilePermissions(path);

                var text = File.ReadAllText(path);
                root = JsonNode.Parse(text) as JsonObject ?? new JsonObject();
            }
            else
            {
                root = new JsonObject();
            }

            mutator(root);

            var options = new JsonSerializerOptions { WriteIndented = true };
            string json = root.ToJsonString(options);
            bool hasTlsSecret = root["Tls"]?["CertPassword"] is not null;
            if (protectFile || hasTlsSecret)
            {
                WriteSensitiveTextFile(path, json);
            }
            else
            {
                File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
        }
        catch (Exception ex)
        {
            PrintError($"Ошибка сохранения конфигурации: {ex.Message}");
        }
    }

    /// <summary>
    /// Записывает чувствительный файл атомарно с закрытыми правами (0600 на Linux / закрытый NTFS ACL на Windows).
    /// </summary>
    public static void WriteSensitiveTextFile(string filePath, string content)
    {
        WriteSensitiveFile(filePath, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content));
    }

    /// <summary>
    /// Записывает бинарный файл секрета (ключ/PFX) атомарно без TOCTOU-окна.
    /// </summary>
    public static void WriteSensitiveFile(string filePath, byte[] bytes)
    {
        string fullPath = Path.GetFullPath(filePath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        string tempPath = Path.Combine(dir ?? ".", $".tmp_{Guid.NewGuid():N}");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using (File.Create(tempPath)) { }
                SetSecureFilePermissions(tempPath);
                using (var fs = new FileStream(tempPath, FileMode.Truncate, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush();
                }
                File.Move(tempPath, fullPath, overwrite: true);
                SetSecureFilePermissions(fullPath);
            }
            else if (!OperatingSystem.IsWindows())
            {
                var mode = GetExpectedUnixMode(fullPath);
                if (File.Exists(fullPath))
                {
                    // Обновляем существующий файл in-place после выставления прав, чтобы сохранить исходный uid:gid (напр. dcs-verifier)
                    File.SetUnixFileMode(fullPath, mode);
                    using var fs = new FileStream(fullPath, FileMode.Truncate, FileAccess.Write, FileShare.None);
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush();
                }
                else
                {
                    var opts = new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        UnixCreateMode = mode
                    };
                    using (var fs = new FileStream(tempPath, opts))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush();
                    }
                    File.Move(tempPath, fullPath, overwrite: true);
                    File.SetUnixFileMode(fullPath, mode);
                }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch { }
        }
    }

    public static void SetSecureFilePermissions(string keyFilePath)
    {
        if (string.IsNullOrWhiteSpace(keyFilePath) || !File.Exists(keyFilePath))
            return;

        try
        {
            if (OperatingSystem.IsWindows())
            {
                var fileInfo = new FileInfo(keyFilePath);
                var fileSecurity = new FileSecurity();
                fileSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

                var currentUser = WindowsIdentity.GetCurrent().User;
                if (currentUser != null)
                {
                    fileSecurity.AddAccessRule(new FileSystemAccessRule(
                        currentUser,
                        FileSystemRights.FullControl,
                        AccessControlType.Allow));
                }

                var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                fileSecurity.AddAccessRule(new FileSystemAccessRule(
                    systemSid,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));

                var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                fileSecurity.AddAccessRule(new FileSystemAccessRule(
                    adminsSid,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));

                fileInfo.SetAccessControl(fileSecurity);
            }
            else if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(keyFilePath, GetExpectedUnixMode(keyFilePath));
            }
        }
        catch { }
    }

    private static UnixFileMode GetExpectedUnixMode(string filePath)
    {
        return string.Equals(Path.GetFullPath(filePath), "/etc/dcs-verifier/dcs-verifier.env", StringComparison.Ordinal)
            ? (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead)
            : (UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
