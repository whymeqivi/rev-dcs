using System.Text;
using DocumentControl.Configurator.Modules;

try { Console.OutputEncoding = Encoding.UTF8; } catch { }
try { Console.Title = "DocumentControl System — Консольный конфигуратор"; } catch { }

if (args.Any(a =>
    a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
    a.Equals("-h", StringComparison.OrdinalIgnoreCase) ||
    a.Equals("/?", StringComparison.OrdinalIgnoreCase)))
{
    ConsoleUiHelper.PrintHeader();
    Console.WriteLine("Использование: DocumentControl.Configurator [--help | -h]");
    Console.WriteLine("Интерактивный запуск без аргументов открывает главное меню настройки ЦУ (Master).");
    return;
}

string baseDir = AppDomain.CurrentDomain.BaseDirectory;
var (repoRoot, webSettingsPath, workerSettingsPath) = ServiceDeploymentModule.ResolveMasterConfiguratorLayout(baseDir);

while (true)
{
    try { Console.Clear(); } catch { }
    ConsoleUiHelper.PrintHeader();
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
            DiagnosticsModule.ShowConfig(webSettingsPath, workerSettingsPath);
            break;
        case "2":
            ServiceDeploymentModule.MenuNetwork(webSettingsPath, repoRoot);
            break;
        case "3":
            ServiceDeploymentModule.MenuStorageAndSecurity(webSettingsPath, workerSettingsPath);
            break;
        case "4":
            ServiceDeploymentModule.MenuProcessingAndStamp(webSettingsPath, workerSettingsPath);
            break;
        case "5":
            DatabaseModule.MenuDatabase(webSettingsPath, workerSettingsPath, repoRoot);
            break;
        case "6":
            ServiceDeploymentModule.MenuSystem(webSettingsPath, workerSettingsPath);
            break;
        case "7":
            VerifierNodesModule.MenuVerifierNodes(repoRoot, webSettingsPath, workerSettingsPath);
            break;
        case "8":
            DatabaseModule.MenuBackupAndRestore(repoRoot, webSettingsPath, workerSettingsPath);
            break;
        case "9":
            UserAdminModule.MenuUsersAndRbac(repoRoot, webSettingsPath, workerSettingsPath);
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
