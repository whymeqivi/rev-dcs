using System.Text;
using DocumentControl.Verifier.Configurator.Modules;

try { Console.OutputEncoding = Encoding.UTF8; } catch { }
try { Console.Title = "DocumentControl Verifier — Консольный конфигуратор ноды"; } catch { }

if (args.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) || a.Equals("-h", StringComparison.OrdinalIgnoreCase)))
{
    ConsoleUiHelper.PrintHeader();
    Console.WriteLine("Использование: DocumentControl.Verifier.Configurator [--help | -h]");
    Console.WriteLine("Интерактивный запуск без аргументов открывает главное меню настройки узла Verifier.");
    return;
}

string baseDir = AppDomain.CurrentDomain.BaseDirectory;
var (repoRoot, settingsPath) = ServiceDeploymentModule.ResolveVerifierConfiguratorLayout(baseDir);

SyncSecurityModule.LoadDotEnvFiles(repoRoot);

while (true)
{
    try { Console.Clear(); } catch { }
    ConsoleUiHelper.PrintHeader();
    Console.WriteLine($"[Корень репозитория] : {repoRoot}");
    Console.WriteLine($"[Файл конфигурации]  : {(File.Exists(settingsPath) ? settingsPath : "ОТСУТСТВУЕТ!")}");
    Console.WriteLine($"[ОС]                 : {(OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : "Other")}");
    Console.WriteLine();

    ServiceDeploymentModule.CheckAndDisplaySecurityWarning(settingsPath);

    Console.ForegroundColor = ConsoleColor.White;
    Console.WriteLine("  1. 📊 Просмотр текущей конфигурации узла");
    Console.WriteLine("  2. 🌐 Хостинг и изоляция Kestrel (127.0.0.1 Loopback / UNIX Domain Socket)");
    Console.WriteLine("  3. 🛡️ Веб-сервер Nginx (просмотр, изменение, экспорт конфига, SSL)");
    Console.WriteLine("  4. 🔐 Токены доступа и Ed25519 (RouteToken, HealthRouteToken, DcsPublicKey)");
    Console.WriteLine("  5. 🛡️ Белый список хостов и IP (AllowedHosts, ApiAllowedHosts)");
    Console.WriteLine("  6. 🗄️ База данных SQLite (путь к БД, проверка прав)");
    Console.WriteLine("  7. 📝 Логирование Serilog (уровни, ротация)");
    Console.WriteLine("  8. 🧪 Диагностика готовности узла (Self-Check: порты, токены, база)");
    Console.WriteLine("  9. 🕒 Время, часовой пояс и подпись сайта (Branding & Time)");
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
            ServiceDeploymentModule.ShowConfig(settingsPath, repoRoot);
            break;
        case "2":
            ServiceDeploymentModule.MenuHosting(settingsPath);
            break;
        case "3":
            NginxConfigModule.MenuNginx(settingsPath, repoRoot);
            break;
        case "4":
            SyncSecurityModule.MenuSecurityTokens(settingsPath, repoRoot);
            break;
        case "5":
            SyncSecurityModule.MenuAllowedHosts(settingsPath);
            break;
        case "6":
            ServiceDeploymentModule.MenuDatabase(settingsPath, repoRoot);
            break;
        case "7":
            ServiceDeploymentModule.MenuLogging(settingsPath);
            break;
        case "8":
            DiagnosticsModule.RunDiagnostics(settingsPath, repoRoot);
            break;
        case "9":
            ServiceDeploymentModule.MenuBrandingAndTime(settingsPath);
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
