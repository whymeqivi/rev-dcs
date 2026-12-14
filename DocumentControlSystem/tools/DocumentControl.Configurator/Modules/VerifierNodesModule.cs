using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DocumentControl.Application.Configuration;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.Persistence;
using DocumentControl.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace DocumentControl.Configurator.Modules;

/// <summary>
/// Модуль управления edge-узлами Верификатора (nodes.json): SSRF-валидация (M-10),
/// Health Check и Full Resync по протоколу Ed25519 Sync v2 (M-7).
/// </summary>
internal static class VerifierNodesModule
{
    public static void MenuVerifierNodes(string repoRoot, string webSettingsPath, string workerSettingsPath)
    {
        var targetPaths = ResolveAllConfiguratorNodesPaths(repoRoot, webSettingsPath, workerSettingsPath);
        string primaryPath = targetPaths.FirstOrDefault(File.Exists) ?? targetPaths.First();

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
                    AddNewNode(targetPaths, primaryPath, webSettingsPath, workerSettingsPath);
                    ConsoleUiHelper.Pause();
                    break;

                case "2":
                    EditNode(targetPaths, primaryPath, webSettingsPath, workerSettingsPath);
                    ConsoleUiHelper.Pause();
                    break;

                case "3":
                    ToggleNodeEnabled(targetPaths, primaryPath);
                    ConsoleUiHelper.Pause();
                    break;

                case "4":
                    DeleteNode(targetPaths, primaryPath);
                    ConsoleUiHelper.Pause();
                    break;

                case "5":
                    TestNodeHealth(primaryPath, webSettingsPath, workerSettingsPath);
                    ConsoleUiHelper.Pause();
                    break;

                case "6":
                    PerformFullResyncToNode(repoRoot, primaryPath, webSettingsPath, workerSettingsPath);
                    ConsoleUiHelper.Pause();
                    break;

                case "7":
                    Ed25519KeyModule.ShowMasterKeyManagement(repoRoot, webSettingsPath, workerSettingsPath);
                    break;

                default:
                    break;
            }
        }
    }

    public static List<string> ResolveAllConfiguratorNodesPaths(string repoRoot, string webSettingsPath, string workerSettingsPath)
    {
        var paths = new List<string>();

        string? webDir = Path.GetDirectoryName(webSettingsPath);
        string? workerDir = Path.GetDirectoryName(workerSettingsPath);
        if (!string.IsNullOrEmpty(webDir))
            paths.Add(Path.Combine(webDir, "nodes.json"));
        if (!string.IsNullOrEmpty(workerDir))
            paths.Add(Path.Combine(workerDir, "nodes.json"));

        if (OperatingSystem.IsLinux() && File.Exists("/etc/doccontrol/nodes.json") && string.IsNullOrEmpty(ServiceDeploymentModule.FindRepoRoot(repoRoot)))
            paths.Insert(0, "/etc/doccontrol/nodes.json");

        string webBinNodes = Path.Combine(repoRoot, "src", "DocumentControl.Web", "bin", "Debug", "net8.0", "nodes.json");
        if (File.Exists(webBinNodes)) paths.Add(webBinNodes);

        string workerBinNodes = Path.Combine(repoRoot, "src", "DocumentControl.Worker", "bin", "Debug", "net8.0", "nodes.json");
        if (File.Exists(workerBinNodes)) paths.Add(workerBinNodes);

        string rootNodes = Path.Combine(repoRoot, "nodes.json");
        if (File.Exists(rootNodes)) paths.Add(rootNodes);

        string baseNodes = Path.Combine(AppContext.BaseDirectory, "nodes.json");
        if (File.Exists(baseNodes)) paths.Add(baseNodes);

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

    private static JsonArray LoadVerifierNodes(string path)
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

    private static bool IsAllowLoopbackConfigured(string primaryPath, string webSettingsPath, string workerSettingsPath)
    {
        foreach (var cfgPath in new[] { primaryPath, webSettingsPath, workerSettingsPath })
        {
            if (!File.Exists(cfgPath)) continue;
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(cfgPath));
                if (doc?["AllowLoopbackNodes"]?.GetValue<bool>() == true ||
                    doc?["VerifierNodes"]?["AllowLoopbackNodes"]?.GetValue<bool>() == true)
                {
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    private static void EnableAllowLoopbackInConfig(List<string> nodePaths, string webSettingsPath, string workerSettingsPath)
    {
        foreach (var p in nodePaths.Where(File.Exists))
        {
            ConsoleUiHelper.UpdateConfig(p, doc =>
            {
                doc["AllowLoopbackNodes"] = true;
            });
        }

        foreach (var cfgPath in new[] { webSettingsPath, workerSettingsPath }.Where(File.Exists))
        {
            ConsoleUiHelper.UpdateConfig(cfgPath, doc =>
            {
                var vn = ConsoleUiHelper.EnsureSection(doc as JsonObject, "VerifierNodes");
                vn["AllowLoopbackNodes"] = true;
            });
        }
    }

    private static void SaveVerifierNodes(List<string> paths, string primaryPath, JsonArray nodes, bool? allowLoopbackOverride = null)
    {
        bool? existingAllowLoopback = allowLoopbackOverride;
        if (!existingAllowLoopback.HasValue && File.Exists(primaryPath))
        {
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(primaryPath));
                if (doc?["AllowLoopbackNodes"] is JsonValue val && val.TryGetValue<bool>(out bool b))
                    existingAllowLoopback = b;
            }
            catch { }
        }

        var clonedNodes = JsonNode.Parse(nodes.ToJsonString())?.AsArray() ?? new JsonArray();
        var root = new JsonObject
        {
            ["VerifierNodes"] = clonedNodes
        };
        if (existingAllowLoopback == true)
            root["AllowLoopbackNodes"] = true;

        var opts = new JsonSerializerOptions { WriteIndented = true };
        string json = root.ToJsonString(opts);
        byte[] jsonBytes = Encoding.UTF8.GetBytes(json);

        foreach (var p in paths)
        {
            try
            {
                ConsoleUiHelper.WriteConfigFilePreservingOwnership(p, jsonBytes);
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

    private static bool ValidateBaseUrlWithLoopbackPrompt(
        string url,
        List<string> targetPaths,
        string primaryPath,
        string webSettingsPath,
        string workerSettingsPath,
        out bool enabledLoopbackFlag)
    {
        enabledLoopbackFlag = IsAllowLoopbackConfigured(primaryPath, webSettingsPath, workerSettingsPath);

        var strictCheck = VerifierNodeUrlValidator.ValidateBaseUrlAsync(url, allowLoopback: false, resolveDns: true)
            .GetAwaiter().GetResult();
        if (strictCheck.IsValid)
            return true;

        var loopbackPermittedCheck = VerifierNodeUrlValidator.ValidateBaseUrlAsync(url, allowLoopback: true, resolveDns: true)
            .GetAwaiter().GetResult();
        if (!loopbackPermittedCheck.IsValid)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Ошибка валидации BaseUrl (SSRF M-10): {loopbackPermittedCheck.ErrorMessage}");
            Console.ResetColor();
            return false;
        }

        if (enabledLoopbackFlag)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("[i] Loopback-адрес разрешён действующим флагом AllowLoopbackNodes = true.");
            Console.ResetColor();
            return true;
        }

        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"\n[!] Предупреждение безопасности (M-10 SSRF): {strictCheck.ErrorMessage}");
        Console.WriteLine("    Loopback-адреса (127.0.0.1 / localhost / ::1) по умолчанию запрещены в Production.");
        Console.ResetColor();
        Console.Write("Разрешить loopback-узлы (включить AllowLoopbackNodes = true) и продолжить? (y/n) [n]: ");
        var ans = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (ans == "y" || ans == "д" || ans == "yes")
        {
            enabledLoopbackFlag = true;
            EnableAllowLoopbackInConfig(targetPaths, webSettingsPath, workerSettingsPath);
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("[OK] Флаг VerifierNodes:AllowLoopbackNodes = true включён.");
            Console.ResetColor();
            return true;
        }

        Console.WriteLine("Операция отменена политикой SSRF.");
        return false;
    }

    private static void AddNewNode(
        List<string> targetPaths,
        string primaryPath,
        string webSettingsPath,
        string workerSettingsPath)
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

        Console.Write("Базовый URL узла (напр. https://verify.company.local или http://192.0.2.10:5100): ");
        var url = Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("[-] Ошибка: URL не может быть пустым.");
            Console.ResetColor();
            return;
        }

        if (!ValidateBaseUrlWithLoopbackPrompt(url, targetPaths, primaryPath, webSettingsPath, workerSettingsPath, out bool allowLoopback))
            return;

        Console.Write("Сгенерировать безопасные случайные токены автоматически? (y/n) [y]: ");
        var genChoice = Console.ReadLine()?.Trim().ToLowerInvariant();
        bool autoGen = string.IsNullOrEmpty(genChoice) || genChoice == "y" || genChoice == "д" || genChoice == "yes";

        string syncToken;
        string healthToken;

        if (autoGen)
        {
            syncToken = "sec-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            healthToken = "hlt-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            Console.WriteLine($"  Сгенерирован Sync RouteToken   : {syncToken}");
            Console.WriteLine($"  Сгенерирован Health RouteToken : {healthToken}");
        }
        else
        {
            Console.Write("Введите Sync RouteToken узла (16..128 символов A-Z, a-z, 0-9, '_', '-'): ");
            syncToken = Console.ReadLine()?.Trim() ?? "";
            if (!VerifierNodeUrlValidator.IsValidRouteTokenSegment(syncToken, requireMinimumLength16: true))
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("[-] Ошибка валидации RouteToken (M-10): требуется 16..128 символов [A-Za-z0-9_-] без слешей и спецсимволов.");
                Console.ResetColor();
                return;
            }

            Console.Write("Введите Health RouteToken узла (16..128 символов A-Z, a-z, 0-9, '_', '-'): ");
            healthToken = Console.ReadLine()?.Trim() ?? "";
            if (!VerifierNodeUrlValidator.IsValidRouteTokenSegment(healthToken, requireMinimumLength16: true))
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("[-] Ошибка валидации HealthRouteToken (M-10): требуется 16..128 символов [A-Za-z0-9_-] без слешей и спецсимволов.");
                Console.ResetColor();
                return;
            }
        }

        var nodes = LoadVerifierNodes(primaryPath);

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
        SaveVerifierNodes(targetPaths, primaryPath, nodes, allowLoopback ? true : null);

        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("[ВАЖНО] Убедитесь, что на целевом узле в appsettings.json заданы ТЕ ЖЕ токены:");
        Console.WriteLine($"  Sync:RouteToken       = {syncToken}");
        Console.WriteLine($"  Sync:HealthRouteToken = {healthToken}");
        Console.ResetColor();
    }

    private static void EditNode(
        List<string> targetPaths,
        string primaryPath,
        string webSettingsPath,
        string workerSettingsPath)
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

        bool? allowLoopbackOverride = null;
        Console.Write($"BaseUrl [{currentUrl}]: ");
        var url = Console.ReadLine()?.Trim();
        if (!string.IsNullOrWhiteSpace(url))
        {
            if (!ValidateBaseUrlWithLoopbackPrompt(url, targetPaths, primaryPath, webSettingsPath, workerSettingsPath, out bool allowLoopback))
                return;
            if (allowLoopback)
                allowLoopbackOverride = true;
            node["BaseUrl"] = url.TrimEnd('/');
        }

        Console.Write($"Sync RouteToken [{currentSync}]: ");
        var syncTok = Console.ReadLine()?.Trim();
        if (!string.IsNullOrWhiteSpace(syncTok))
        {
            if (!VerifierNodeUrlValidator.IsValidRouteTokenSegment(syncTok, requireMinimumLength16: true))
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("[-] Ошибка валидации RouteToken (M-10): требуется 16..128 символов [A-Za-z0-9_-].");
                Console.ResetColor();
                return;
            }
            node["RouteToken"] = syncTok;
        }

        Console.Write($"Health RouteToken [{currentHealth}]: ");
        var hltTok = Console.ReadLine()?.Trim();
        if (!string.IsNullOrWhiteSpace(hltTok))
        {
            if (!VerifierNodeUrlValidator.IsValidRouteTokenSegment(hltTok, requireMinimumLength16: true))
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("[-] Ошибка валидации HealthRouteToken (M-10): требуется 16..128 символов [A-Za-z0-9_-].");
                Console.ResetColor();
                return;
            }
            node["HealthRouteToken"] = hltTok;
        }

        Console.Write($"Таймаут (сек) [{currentTimeout}]: ");
        if (int.TryParse(Console.ReadLine()?.Trim(), out int newTo) && newTo > 0)
            node["TimeoutSeconds"] = newTo;

        SaveVerifierNodes(targetPaths, primaryPath, nodes, allowLoopbackOverride);
    }

    private static void ToggleNodeEnabled(List<string> targetPaths, string primaryPath)
    {
        var nodes = LoadVerifierNodes(primaryPath);
        if (nodes.Count == 0) return;

        Console.Write($"\nВведите номер узла для переключения статуса [1-{nodes.Count}]: ");
        if (!int.TryParse(Console.ReadLine()?.Trim(), out int idx) || idx < 1 || idx > nodes.Count) return;

        var node = nodes[idx - 1] as JsonObject;
        if (node == null) return;

        bool current = node["IsEnabled"]?.GetValue<bool>() ?? true;
        node["IsEnabled"] = !current;

        SaveVerifierNodes(targetPaths, primaryPath, nodes);
        Console.WriteLine($"[OK] Статус узла '{node["Name"]}' изменен на: {(!current ? "ВКЛЮЧЕН" : "ВЫКЛЮЧЕН")}");
    }

    private static void DeleteNode(List<string> targetPaths, string primaryPath)
    {
        var nodes = LoadVerifierNodes(primaryPath);
        if (nodes.Count == 0) return;

        Console.Write($"\nВведите номер узла для удаления [1-{nodes.Count}]: ");
        if (!int.TryParse(Console.ReadLine()?.Trim(), out int idx) || idx < 1 || idx > nodes.Count) return;

        var node = nodes[idx - 1];
        string name = node?["Name"]?.ToString() ?? "узел";

        Console.Write($"Вы уверены, что хотите удалить узел '{name}'? (y/n): ");
        var confirm = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (confirm == "y" || confirm == "д" || confirm == "yes")
        {
            nodes.RemoveAt(idx - 1);
            SaveVerifierNodes(targetPaths, primaryPath, nodes);
            Console.WriteLine($"[OK] Узел '{name}' удален.");
        }
    }

    private static void TestNodeHealth(string primaryPath, string webSettingsPath, string workerSettingsPath)
    {
        var nodes = LoadVerifierNodes(primaryPath);
        if (nodes.Count == 0) return;

        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── ⚡ Тестирование доступности узлов верификатора (Health Check) ───");
        Console.ResetColor();

        bool allowLoopback = IsAllowLoopbackConfigured(primaryPath, webSettingsPath, workerSettingsPath);

        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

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

            if (!VerifierNodeUrlValidator.IsValidRouteTokenSegment(healthToken))
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"  [{i + 1}] {name} ({id}): [FAIL] Недопустимый HealthRouteToken (M-10).");
                Console.ResetColor();
                continue;
            }

            bool nodeAllowLoopback = allowLoopback || VerifierNodeUrlValidator.IsLoopbackBaseUrl(baseUrl);
            var urlCheck = VerifierNodeUrlValidator.ValidateBaseUrlAsync(baseUrl, nodeAllowLoopback, resolveDns: true)
                .GetAwaiter().GetResult();
            if (!urlCheck.IsValid)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"  [{i + 1}] {name} ({id}): [FAIL] Заблокирован SSRF-валидатором: {urlCheck.ErrorMessage}");
                Console.ResetColor();
                continue;
            }

            string url = $"{baseUrl.TrimEnd('/')}/api/v1/health-{healthToken}";
            Console.Write($"  [{i + 1}] Проверка {name} ({url})... ");

            var sw = Stopwatch.StartNew();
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

    private static void PerformFullResyncToNode(
        string repoRoot,
        string primaryPath,
        string webSettingsPath,
        string workerSettingsPath)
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
        Console.WriteLine("\n─── 🔄 Принудительная синхронизация базы данных на узел (Full Resync, Ed25519 Sync v2) ───");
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

        if (!VerifierNodeUrlValidator.IsValidRouteTokenSegment(targetRouteToken))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("[-] Ошибка валидации RouteToken узла (M-10).");
            Console.ResetColor();
            return;
        }

        bool allowLoopback = IsAllowLoopbackConfigured(primaryPath, webSettingsPath, workerSettingsPath)
            || VerifierNodeUrlValidator.IsLoopbackBaseUrl(targetUrl);
        var urlCheck = VerifierNodeUrlValidator.ValidateBaseUrlAsync(targetUrl, allowLoopback, resolveDns: true)
            .GetAwaiter().GetResult();
        if (!urlCheck.IsValid)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Ошибка валидации BaseUrl узла (SSRF M-10): {urlCheck.ErrorMessage}");
            Console.ResetColor();
            return;
        }

        // 1. Инициализация Ed25519KeyProvider и Ed25519SignerService (с проверкой прав ключа)
        string absKeyPath = Ed25519KeyModule.ResolveMasterKeyPath(repoRoot, webSettingsPath, workerSettingsPath);
        if (!File.Exists(absKeyPath))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Ошибка: файл приватного ключа не найден ({absKeyPath}).");
            Console.WriteLine("    Сначала сгенерируйте мастер-ключ в меню управления ключами.");
            Console.ResetColor();
            return;
        }

        Ed25519SignerService signerService;
        try
        {
            var keyProvider = new Ed25519KeyProvider(absKeyPath);
            signerService = new Ed25519SignerService(keyProvider);
        }
        catch (SecurityException ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Ошибка прав доступа к мастер-ключу: {ex.Message}");
            Console.WriteLine("    Исправьте права через меню: 7 -> 7 -> 4 (Установить безопасные права).");
            Console.ResetColor();
            return;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Ошибка инициализации Ed25519SignerService: {ex.Message}");
            Console.ResetColor();
            return;
        }

        // 2. Чтение БД
        string dbPath = DatabaseModule.ResolveDatabasePath(webSettingsPath, workerSettingsPath);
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
            .Where(v => v.Status == VersionStatus.Actual ||
                        v.Status == VersionStatus.Obsolete ||
                        v.Status == VersionStatus.Canceled)
            .OrderBy(v => v.Id)
            .ToList();

        var packages = db.Packages
            .AsNoTracking()
            .ToDictionary(p => p.PackageId, p => p.Name);

        Console.WriteLine($"      Найдено версий для синхронизации: {versions.Count}");
        if (versions.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("      (В БД пока нет версий со статусом Actual, Obsolete или Canceled. Нечего отправлять).");
            Console.ResetColor();
            return;
        }

        Console.WriteLine($"[2/3] Подготовка подписанных пакетов (Ed25519 Sync v2) и отправка на {targetUrl}...");

        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };

        string cleanBaseUrl = targetUrl.Trim().TrimEnd('/');
        var requestUri = new Uri($"{cleanBaseUrl}/api/v1/sync-{targetRouteToken.Trim()}", UriKind.Absolute);
        string requestPath = requestUri.AbsolutePath;
        string targetAuthority = VerifierNodeUrlValidator.FormatNormalizedAuthority(requestUri);

        int batchSize = 500;
        int sentCount = 0;
        var totalSw = Stopwatch.StartNew();
        var jsonOpts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        for (int offset = 0; offset < versions.Count; offset += batchSize)
        {
            var batch = versions.Skip(offset).Take(batchSize).ToList();
            var items = batch.Select(v =>
            {
                string pkgName = packages.TryGetValue(v.PackageId, out var name) ? name : v.PackageId.ToString();
                int edgeStatus = v.Status switch
                {
                    VersionStatus.Actual => 1,
                    VersionStatus.Canceled => 4,
                    _ => 2
                };

                int? supersededBy = null;
                if (v.Status == VersionStatus.Obsolete || v.Status == VersionStatus.Canceled)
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

            var payload = new { versions = items, forceOverwrite = true };
            string bodyJson = JsonSerializer.Serialize(payload, jsonOpts);
            string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

            string signature = signerService.SignCanonicalPayloadV2(
                HttpMethod.Post.Method,
                requestPath,
                targetAuthority,
                timestamp,
                nonce,
                bodyJson);

            using var req = new HttpRequestMessage(HttpMethod.Post, requestUri)
            {
                Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("X-DCS-Sig-Version", "2");
            req.Headers.TryAddWithoutValidation("X-DCS-Timestamp", timestamp);
            req.Headers.TryAddWithoutValidation("X-DCS-Nonce", nonce);
            req.Headers.TryAddWithoutValidation("X-DCS-Signature", signature);

            var batchSw = Stopwatch.StartNew();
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
                if ((int)resp.StatusCode == 404)
                {
                    Console.WriteLine("          Подсказка: убедитесь, что Verifier на узле обновлён до протокола Sync v2, совпадают RouteToken и DcsPublicKey.");
                }
                Console.ResetColor();
                return;
            }
        }
        totalSw.Stop();

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\n[3/3] [УСПЕХ] Синхронизация (v2) завершена! Всего отправлено версий: {sentCount} за {totalSw.ElapsedMilliseconds} мс.");
        Console.ResetColor();
    }
}
