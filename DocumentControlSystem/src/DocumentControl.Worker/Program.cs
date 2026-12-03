using DocumentControl.Application.Common;
using DocumentControl.Infrastructure;
using DocumentControl.Worker.Services;
using Microsoft.Data.Sqlite;
using Serilog;

// =========================================================
// Worker — standalone background processing service.
// Can run as:
//   - Windows Service: sc create DocControlWorker ...
//   - Systemd on Linux
//   - Simple console process (Development)
//
// Communicates with Web via shared SQLite database.
// =========================================================

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = Host.CreateApplicationBuilder(args);

    // На Linux ЗАМЕНЯЕМ симлинк appsettings.json на реальный файл /etc/doccontrol/worker.appsettings.json,
    // чтобы работал inotify hot-reload и не было склейки массивов (AllowedRoots) между двумя источниками.
    if (OperatingSystem.IsLinux() && File.Exists("/etc/doccontrol/worker.appsettings.json"))
    {
        for (int i = builder.Configuration.Sources.Count - 1; i >= 0; i--)
        {
            if (builder.Configuration.Sources[i] is Microsoft.Extensions.Configuration.Json.JsonConfigurationSource jsonSrc &&
                string.Equals(jsonSrc.Path, "appsettings.json", StringComparison.OrdinalIgnoreCase))
            {
                var etcSource = new Microsoft.Extensions.Configuration.Json.JsonConfigurationSource
                {
                    FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider("/etc/doccontrol"),
                    Path = "worker.appsettings.json",
                    Optional = false,
                    ReloadOnChange = true
                };
                builder.Configuration.Sources[i] = etcSource;
                break;
            }
        }
    }

    // Dynamic Verifier Node Configuration
    if (OperatingSystem.IsLinux() && File.Exists("/etc/doccontrol/nodes.json"))
    {
        builder.Configuration.AddJsonFile("/etc/doccontrol/nodes.json", optional: true, reloadOnChange: true);
    }
    else
    {
        builder.Configuration.AddJsonFile("nodes.json", optional: true, reloadOnChange: true);
        string baseDirNodes = Path.Combine(AppContext.BaseDirectory, "nodes.json");
        if (File.Exists(baseDirNodes) && !File.Exists(Path.Combine(builder.Environment.ContentRootPath, "nodes.json")))
        {
            builder.Configuration.AddJsonFile(baseDirNodes, optional: true, reloadOnChange: true);
        }
    }

    // Serilog
    string workerLogDir = ResolveLogDir("DocumentControl.Worker");
    var minLevelStr = builder.Configuration["Logging:LogLevel:Default"] ?? "Information";
    var minLevel = Enum.TryParse<Serilog.Events.LogEventLevel>(minLevelStr, true, out var lvl)
        ? lvl
        : Serilog.Events.LogEventLevel.Information;

    builder.Logging.ClearProviders();
    builder.Logging.SetMinimumLevel(minLevel == Serilog.Events.LogEventLevel.Debug ? LogLevel.Debug : LogLevel.Information);

    builder.Services.AddSerilog((ctx, config) =>
    {
        config.ReadFrom.Configuration(builder.Configuration)
              .MinimumLevel.Is(minLevel)
              .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
              .MinimumLevel.Override("Microsoft.Hosting.Lifetime", Serilog.Events.LogEventLevel.Information)
              .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
              .MinimumLevel.Override("System.Net.Http.HttpClient", Serilog.Events.LogEventLevel.Warning)
              .Enrich.FromLogContext()
              .Enrich.WithProperty("MachineName", Environment.MachineName)
              .WriteTo.Console(
                  outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] [{SourceContext}] {Message:lj}{NewLine}{Exception}")
              .WriteTo.File(
                  path: Path.Combine(workerLogDir, "worker-.log"),
                  rollingInterval: RollingInterval.Day,
                  retainedFileCountLimit: 30,
                  outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{SourceContext}] {Message:lj}{NewLine}{Exception}");
    });

    // Infrastructure: DB + Application Services
    string dbPath = ResolveDbPath(builder.Configuration);
    builder.Services.AddInfrastructure(builder.Configuration, dbPath);

    // Background processors
    // WorkerHeartbeatService регистрируется первым, чтобы заявить о готовности воркера до старта тяжелых процессоров
    builder.Services.AddHostedService<WorkerHeartbeatService>();
    builder.Services.AddHostedService<SyncOutboxWorker>();
    builder.Services.AddHostedService<PackageProcessorStandaloneService>();
    builder.Services.AddHostedService<VersionProcessorStandaloneService>();
    builder.Services.AddHostedService<CleanupService>();

    // Support running as Linux systemd daemon or Windows Service
    builder.Services.AddSystemd();
    builder.Services.AddWindowsService(options =>
        options.ServiceName = "DocControl.Worker");

    var host = builder.Build();

    // Initialize DB migrations + Ed25519 security
    await host.Services.InitializeInfrastructureAsync();
    var keyProvider = host.Services.GetRequiredService<DocumentControl.Application.Security.IEd25519KeyProvider>();
    _ = keyProvider.GetPrivateKeyBytes();

    Log.Information("Worker starting. DB={DbPath}", dbPath);
    await host.RunAsync();
}
catch (DatabaseFormatException ex)
{
    Log.Error(ex, "Ошибка формата базы данных: {Message}. Работа воркера завершена штатно (без Fatal).", ex.Message);
}
catch (SqliteException ex)
{
    Log.Error(ex, "Ошибка SQLite при запуске воркера (Код {SqliteErrorCode}): {Message}. Работа воркера завершена штатно (без Fatal).", ex.SqliteErrorCode, ex.Message);
}
catch (Exception ex) when (ex is not OperationCanceledException)
{
    Log.Fatal(ex, "Worker terminated unexpectedly.");
}
finally
{
    Log.CloseAndFlush();
}

static string ResolveDbPath(IConfiguration config)
    => DocumentControl.Application.Common.AppPathResolver.ResolveDatabasePath(config["Database:Path"]);

static string ResolveLogDir(string projectName)
    => DocumentControl.Application.Common.AppPathResolver.ResolveLogDirectory();
