using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DocumentControl.Infrastructure.Security;

namespace DocumentControl.Configurator.Modules;

/// <summary>
/// Общие UI-утилиты консоли, безопасная работа с конфигурацией JSON и файловыми правами без DPAPI (L-5, M-11).
/// </summary>
internal static class ConsoleUiHelper
{
    public static void PrintHeader()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("===============================================================");
        Console.WriteLine("       DOCUMENT CONTROL SYSTEM — КОНСОЛЬНЫЙ КОНФИГУРАТОР       ");
        Console.WriteLine("              Диагностика, безопасность и настройка            ");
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
        Console.WriteLine();
        Console.WriteLine("Нажмите Enter для продолжения...");
        Console.ReadLine();
    }

    public static string ReadSecretLine()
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

    public static (int ExitCode, string StdOut, string StdErr) RunProcessCapture(
        string fileName,
        IEnumerable<string> args,
        int timeoutMs = 60_000)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var a in args)
                psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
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

    public static string ResolveRealFilePath(string path)
    {
        string realPath = path;
        try
        {
            if (File.Exists(path))
            {
                var linkTarget = new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true);
                if (linkTarget != null && File.Exists(linkTarget.FullName))
                    realPath = linkTarget.FullName;
            }
        }
        catch
        {
            // Ignore link resolution failures and fall back to original path
        }

        return Path.GetFullPath(realPath);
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

    public static void UpdateConfig(string path, Action<JsonNode> updater, bool protectFile = false)
    {
        if (!File.Exists(path)) return;
        try
        {
            string realPath = ResolveRealFilePath(path);
            var node = JsonNode.Parse(File.ReadAllText(realPath));
            if (node == null) return;

            updater(node);

            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                node.WriteTo(writer);
                writer.Flush();
            }
            byte[] jsonBytes = ms.ToArray();

            bool hasTlsSecret = node["Tls"]?["CertPassword"] is not null;
            try
            {
                if (protectFile || hasTlsSecret)
                {
                    WriteSensitiveFile(realPath, jsonBytes);
                }
                else
                {
                    WriteConfigFilePreservingOwnership(realPath, jsonBytes);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(jsonBytes);
            }
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Ошибка обновления конфига: {ex.Message}");
            Console.ResetColor();
        }
    }

    /// <summary>
    /// Записывает обычный конфиг-файл: на Linux для существующего файла использует FileMode.Truncate
    /// in-place, чтобы не сбить владельца doccontrol:doccontrol при запуске под sudo.
    /// </summary>
    public static void WriteConfigFilePreservingOwnership(string filePath, byte[] bytes)
    {
        string realPath = ResolveRealFilePath(filePath);
        string? dir = Path.GetDirectoryName(realPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        if (!OperatingSystem.IsWindows() && File.Exists(realPath))
        {
            using var fs = new FileStream(realPath, FileMode.Truncate, FileAccess.Write, FileShare.None);
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
            return;
        }

        using (var fs = File.Create(realPath))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }

        if (OperatingSystem.IsLinux() && Directory.Exists("/var/lib/doccontrol"))
        {
            TryChownToServiceUser(realPath);
        }
    }

    /// <summary>
    /// Записывает текстовый файл секрета с закрытыми правами (0600 на Linux / закрытый NTFS ACL на Windows).
    /// </summary>
    public static void WriteSensitiveTextFile(string filePath, string content)
    {
        byte[] bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        try
        {
            WriteSensitiveFile(filePath, bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>
    /// Записывает чувствительный файл (appsettings.json с CertPassword, PFX, dcs_master.key) с правами 0600 / NTFS ACL без TOCTOU:
    /// - На Linux для существующего файла сначала выставляет 0600, затем перезаписывает in-place (FileMode.Truncate),
    ///   чтобы при запуске через sudo сохранить владельца doccontrol:doccontrol.
    /// - На Linux для нового файла создаёт сразу с UnixCreateMode = 0600 (без TOCTOU) и передаёт владельца doccontrol.
    /// - На Windows использует KeyPermissionValidator.CreateSecureFileStream / SetSecureFilePermissions (без DPAPI).
    /// </summary>
    public static void WriteSensitiveFile(string filePath, byte[] bytes)
    {
        string realPath = ResolveRealFilePath(filePath);
        string? dir = Path.GetDirectoryName(realPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        string tempPath = Path.Combine(dir ?? ".", $".tmp_{Guid.NewGuid():N}");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using (var fs = KeyPermissionValidator.CreateSecureFileStream(tempPath, FileMode.CreateNew))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }

                File.Move(tempPath, realPath, overwrite: true);
                KeyPermissionValidator.SetSecureFilePermissions(realPath);
            }
            else
            {
                const UnixFileMode mode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                if (File.Exists(realPath))
                {
                    File.SetUnixFileMode(realPath, mode0600);
                    using var fs = new FileStream(realPath, FileMode.Truncate, FileAccess.Write, FileShare.None);
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }
                else
                {
                    var opts = new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        UnixCreateMode = mode0600
                    };
                    using (var fs = new FileStream(tempPath, opts))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush(flushToDisk: true);
                    }

                    File.Move(tempPath, realPath, overwrite: false);
                    if (Directory.Exists("/var/lib/doccontrol"))
                        TryChownToServiceUser(realPath);
                    File.SetUnixFileMode(realPath, mode0600);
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
            catch
            {
                // Ignore cleanup error
            }
        }
    }

    public static void UpdateOutputRoot(string path, string outputRoot)
    {
        UpdateConfig(path, doc =>
        {
            if (doc["Storage"] == null)
                doc["Storage"] = new JsonObject();

            doc["Storage"]!["OutputRoot"] = outputRoot;
        });
    }

    public static void AddAllowedRootDirect(string path, string newRoot)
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

    public static JsonObject? GetStampConfig(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var doc = JsonNode.Parse(File.ReadAllText(path));
            return doc?["StampOptions"]?.AsObject();
        }
        catch
        {
            return null;
        }
    }

    public static void UpdateStampConfig(string webPath, string workerPath, Action<JsonObject> updater)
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

    public static void TryChownToServiceUser(string path)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            var psi = new ProcessStartInfo("chown")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("doccontrol:doccontrol");
            psi.ArgumentList.Add(path);
            using var p = Process.Start(psi);
            p?.WaitForExit(5000);
        }
        catch
        {
            // Ignore when chown or doccontrol user is unavailable
        }
    }
}
