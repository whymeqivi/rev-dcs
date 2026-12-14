using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using DocumentControl.Verifier.Api;
using DocumentControl.Verifier.Data;
using DocumentControl.Verifier.Security;
using DocumentControl.Verifier.Services;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.Sqlite;
using Serilog;

// =========================================================
// Bootstrap Serilog до инициализации DI — чтобы ошибки
// старта (неверный путь к БД, отсутствие секрета) попали в лог.
// =========================================================
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
    .CreateBootstrapLogger();

try
{
    LoadDotEnvFiles(GetSharedVerifierRoot());

    var builder = WebApplication.CreateBuilder(args);

    // Serilog (консоль + ротация файлов на диске в единой корневой папке logs/)
    string? rawLogPath = builder.Configuration["Serilog:WriteTo:1:Args:path"];
    if (!string.IsNullOrWhiteSpace(rawLogPath) && !Path.IsPathRooted(rawLogPath))
    {
        builder.Configuration["Serilog:WriteTo:1:Args:path"] = Path.GetFullPath(Path.Combine(GetSharedVerifierRoot(), rawLogPath));
    }

    builder.Host.UseSerilog((ctx, services, cfg) =>
    {
        cfg.ReadFrom.Configuration(ctx.Configuration)
           .ReadFrom.Services(services)
           .Enrich.FromLogContext()
           .Enrich.WithProperty("MachineName", Environment.MachineName);
    });

    // In-Memory кэш (Cache-Aside Pattern + Nonce Cache)
    builder.Services.AddMemoryCache(o =>
    {
        o.SizeLimit = 10_000;
        o.CompactionPercentage = 0.2;
    });

    // Настройки безопасности и криптографии Ed25519
    builder.Services.Configure<SyncSecurityOptions>(builder.Configuration.GetSection(SyncSecurityOptions.SectionName));
    builder.Services.AddSingleton<IEd25519SignatureVerifier, Ed25519SignatureVerifier>();
    builder.Services.AddSingleton<IReplayProtectionService, ReplayProtectionService>();
    builder.Services.AddSingleton<SyncValidationService>();
    builder.Services.AddSingleton<VerifierUiOptions>();

    // Кросс-платформенная интеграция с ОС (systemd / Windows Service)
    builder.Services.AddSystemd();
    builder.Services.AddWindowsService();

    // Поддержка обратного прокси (Nginx / X-Forwarded-For)
    // Для TCP всегда доверяем только loopback (127.0.0.1 / ::1), чтобы при Dual-режиме
    // или TCP-fallback внешние TCP-клиенты не могли подделать X-Forwarded-For.
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.KnownNetworks.Clear();
        options.KnownProxies.Clear();
        options.KnownProxies.Add(IPAddress.Loopback);
        options.KnownProxies.Add(IPAddress.IPv6Loopback);
    });

    // Конфигурация привязки Kestrel (Unix Domain Socket, TCP IP или Dual + поддержка TLS)
    string? activeUnixSocketPath = null;
    builder.WebHost.ConfigureKestrel((ctx, options) =>
    {
        var hosting = ctx.Configuration.GetSection("Hosting");
        var mode = hosting["Mode"] ?? "Http";

        // Опциональная прямая поддержка TLS в Kestrel (если включена секция Tls:Enabled)
        var tlsSection = ctx.Configuration.GetSection("Tls");
        if (tlsSection.GetValue<bool>("Enabled", false))
        {
            string? rawCertPath = tlsSection["CertPath"];
            string? certPassword = tlsSection["CertPassword"];
            string? resolvedCert = ResolveCertFilePath(rawCertPath ?? "data/certs/verifier.pfx", builder.Environment.ContentRootPath);
            if (resolvedCert != null && File.Exists(resolvedCert))
            {
                try
                {
                    var cert = new X509Certificate2(resolvedCert, certPassword, X509KeyStorageFlags.DefaultKeySet);
                    options.ConfigureHttpsDefaults(https =>
                    {
                        https.ServerCertificate = cert;
                        https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                    });
                    Log.Information("Kestrel TLS enabled with certificate: {CertPath} ({Subject})", resolvedCert, cert.Subject);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to load Kestrel TLS certificate from {CertPath}. Falling back to HTTP.", resolvedCert);
                }
            }
        }

        bool useUnix = mode.Equals("UnixSocket", StringComparison.OrdinalIgnoreCase)
            || mode.Equals("Dual", StringComparison.OrdinalIgnoreCase);
        bool useTcp = !mode.Equals("UnixSocket", StringComparison.OrdinalIgnoreCase)
            || mode.Equals("Dual", StringComparison.OrdinalIgnoreCase);

        if (useUnix)
        {
            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            {
                Log.Warning("UNIX Domain Sockets are primarily supported on Linux. Falling back to TCP IP on this OS.");
                useTcp = true;
            }
            else
            {
                string socketPath = hosting["UnixSocket:Path"] ?? "/run/dcs-verifier/dcs-verifier.sock";
                string? socketDir = Path.GetDirectoryName(socketPath);
                if (!string.IsNullOrEmpty(socketDir) && !Directory.Exists(socketDir))
                {
                    Directory.CreateDirectory(socketDir);
                }

                if (File.Exists(socketPath))
                {
                    try { File.Delete(socketPath); } catch { }
                }

                options.ListenUnixSocket(socketPath);
                activeUnixSocketPath = socketPath;
                Log.Information("Kestrel configured to listen on UNIX Domain Socket: {SocketPath}", socketPath);
            }
        }

        if (useTcp)
        {
            string ipStr = (hosting["Http:Ip"] ?? "127.0.0.1").Trim();
            int port = hosting.GetValue<int>("Http:Port", 5100);
            IPAddress bindIp = ResolveSafeBindIp(ipStr);
            options.Listen(bindIp, port);
            Log.Information("Kestrel configured to listen on TCP IP: {Ip}:{Port}", bindIp, port);
        }
    });

    // Репозиторий (ADO.NET: runtime запросы)
    builder.Services.AddSingleton<IVerificationRepository, VerificationRepository>();

    // Razor Pages
    builder.Services.AddRazorPages();

    var app = builder.Build();

    // База данных SQLite (чистый Microsoft.Data.Sqlite)
    string dbPath = ResolveDbPath(app.Configuration);
    string connectionString = DatabaseInitializer.BuildConnectionString(dbPath);

    // Инициализация схемы БД и PRAGMA SQLite (без EF Core)
    await DatabaseInitializer.InitializeAsync(connectionString);
    Log.Information("Database initialized at {DbPath} with pure Microsoft.Data.Sqlite.", dbPath);

#if DEBUG
    // Заполнение тестовыми данными (только если явно включено Database:EnableDevSeed=true)
    if (app.Environment.IsDevelopment() && app.Configuration.GetValue<bool>("Database:EnableDevSeed", false))
    {
        var repo = app.Services.GetRequiredService<IVerificationRepository>();
        var seederLogger = app.Services.GetRequiredService<ILogger<Program>>();
        await TestDataSeeder.SeedAsync(repo, app.Configuration, seederLogger);
        Log.Information("TestDataSeeder: seed completed.");
    }
#endif

    // Middleware pipeline: всегда скрываем стектрейсы от браузера (без DeveloperExceptionPage)
    app.UseExceptionHandler("/Error");
    if (!app.Environment.IsDevelopment())
    {
        app.UseHsts();
    }

    // Перенаправление и прокси-заголовки (Nginx X-Forwarded-For / X-Real-IP)
    app.UseForwardedHeaders();

    string activeHostingMode = app.Configuration["Hosting:Mode"] ?? "Http";
    bool isUnixCapableMode = activeHostingMode.Equals("UnixSocket", StringComparison.OrdinalIgnoreCase)
        || activeHostingMode.Equals("Dual", StringComparison.OrdinalIgnoreCase);
    if (isUnixCapableMode)
    {
        app.Use(async (ctx, next) =>
        {
            // Для соединений через локальный UNIX-сокет (защищённый правами 0660) RemoteIpAddress == null.
            // Обрабатываем ТОЛЬКО такие UDS-подключения, чтобы TCP-клиенты не могли подделать заголовки.
            if (ctx.Connection.RemoteIpAddress is null)
            {
                IPAddress? forwardedIp = TryExtractRightmostForwardedIp(ctx.Request.Headers["X-Forwarded-For"])
                    ?? TryParseIpHeader(ctx.Request.Headers["X-Real-IP"]);
                if (forwardedIp is not null)
                {
                    ctx.Connection.RemoteIpAddress = forwardedIp;
                }

                string? proto = ctx.Request.Headers["X-Forwarded-Proto"].ToString().Split(',').LastOrDefault()?.Trim();
                if (string.Equals(proto, "https", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Request.Scheme = "https";
                }
                else if (string.Equals(proto, "http", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Request.Scheme = "http";
                }
            }
            await next();
        });
    }

    // Security Headers
    // Применяются ко ВСЕМ ответам (статика + страницы).
    // CSP: только self — нет CDN, нет внешних ресурсов.
    // X-Frame-Options: DENY — защита от Clickjacking (CWE-1021).
    // X-Content-Type-Options: nosniff — защита от MIME sniffing (CWE-430).
    // Referrer-Policy: no-referrer — не раскрываем URL при переходе.
    app.Use(async (ctx, next) =>
    {
        ctx.Response.Headers["X-Frame-Options"] = "DENY";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        ctx.Response.Headers["Content-Security-Policy"] =
            "default-src 'self'; style-src 'self'; script-src 'none'; object-src 'none'; frame-ancestors 'none';";
        await next();
    });

    // Изоляция сетевого периметра API (Dual AllowedHosts)
    app.UseMiddleware<DualAllowedHostsMiddleware>();

    // Stealth Invariant: никогда не раскрывать наличие эндпоинтов через 405 Method Not Allowed
    app.Use(async (ctx, next) =>
    {
        await next();
        if (ctx.Response.StatusCode == StatusCodes.Status405MethodNotAllowed)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        }
    });

    app.UseStaticFiles();
    app.UseRouting();

    app.MapRazorPages();
    app.MapGet("/{id:regex(^\\d+$)}", (string id) => Results.Redirect($"/v/{id}"));
    app.MapSyncEndpoints(app.Configuration);

    if (!string.IsNullOrEmpty(activeUnixSocketPath) && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
    {
        string sockToChmod = activeUnixSocketPath;
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
                return;
            try
            {
                if (File.Exists(sockToChmod))
                {
                    File.SetUnixFileMode(
                        sockToChmod,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite |
                        UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
                    Log.Information("UNIX Domain Socket permissions set to 0660 for group access (Nginx): {SocketPath}", sockToChmod);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Не удалось выставить права 0660 на UNIX-сокет {SocketPath}", sockToChmod);
            }
        });
    }

    Log.Information("DocumentControl.Verifier starting successfully. DB={DbPath}", dbPath);
    await app.RunAsync();
}
catch (DatabaseFormatException ex)
{
    Log.Error(ex, "Ошибка формата базы данных: {Message}. Работа Verifier завершена штатно (без Fatal).", ex.Message);
}
catch (SqliteException ex)
{
    Log.Error(ex, "Ошибка SQLite при запуске Verifier (Код {SqliteErrorCode}): {Message}. Работа Verifier завершена штатно (без Fatal).", ex.SqliteErrorCode, ex.Message);
}
catch (Exception ex) when (ex is not OperationCanceledException && ex.GetType().Name != "HostAbortedException")
{
    Log.Fatal(ex, "Verifier terminated unexpectedly.");
    throw;
}
finally
{
    Log.CloseAndFlush();
}


static void LoadDotEnvFiles(string rootDir)
{
    string[] candidateFiles =
    [
        Path.Combine(rootDir, ".env"),
        Path.Combine(rootDir, "src", "DocumentControl.Verifier", ".env"),
        Path.Combine(Directory.GetCurrentDirectory(), ".env"),
        Path.Combine(AppContext.BaseDirectory, ".env")
    ];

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
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to load .env file from {EnvFile}", file);
        }
    }

    // Кросс-платформенный маппинг переменных окружения DCS_* в иерархию IConfiguration (Sync:*)
    MapEnvToConfig("DCS_SYNC_ROUTE_TOKEN", "Sync__RouteToken");
    MapEnvToConfig("DCS_HEALTH_ROUTE_TOKEN", "Sync__HealthRouteToken");
    MapEnvToConfig("DCS_PUBLIC_KEY", "Sync__DcsPublicKey");
}

static void MapEnvToConfig(string dcsEnvVar, string configEnvVar)
{
    string? val = Environment.GetEnvironmentVariable(dcsEnvVar);
    if (!string.IsNullOrWhiteSpace(val) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(configEnvVar)))
    {
        Environment.SetEnvironmentVariable(configEnvVar, val.Trim());
    }
}

static string GetSharedVerifierRoot()
{
    string?[] startDirs = [AppContext.BaseDirectory, Directory.GetCurrentDirectory()];
    foreach (var start in startDirs)
    {
        string? dir = start;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, "DocumentControlVerifier.slnx")) ||
                Directory.Exists(Path.Combine(dir, "src", "DocumentControl.Verifier")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }
    }
    return AppContext.BaseDirectory;
}

static string ResolveDbPath(IConfiguration config)
{
    string raw = config["Database:Path"] ?? "data/public_registry.db";
    string fullPath = Path.IsPathRooted(raw)
        ? raw
        : Path.GetFullPath(Path.Combine(GetSharedVerifierRoot(), raw));
    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
    return fullPath;
}

static IPAddress ResolveSafeBindIp(string ipStr)
{
    if (string.IsNullOrWhiteSpace(ipStr) || ipStr.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        return IPAddress.Loopback;

    if (ipStr == "*" || ipStr == "+" || ipStr == "0.0.0.0")
        return IPAddress.Any;

    if (ipStr == "::" || ipStr == "[::]")
        return IPAddress.IPv6Any;

    if (IPAddress.TryParse(ipStr, out var parsed))
    {
        if (IPAddress.IsLoopback(parsed) || parsed.Equals(IPAddress.Any) || parsed.Equals(IPAddress.IPv6Any))
            return parsed;

        try
        {
            var activeIps = NetworkInterface.GetAllNetworkInterfaces()
                .Where(ni => ni.OperationalStatus == OperationalStatus.Up)
                .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
                .Select(u => u.Address)
                .ToList();

            if (activeIps.Contains(parsed))
                return parsed;

            Log.Warning("Configured Hosting:Http:Ip '{ConfiguredIp}' is not assigned to any active adapter on this machine. Falling back to 127.0.0.1.", ipStr);
            return IPAddress.Loopback;
        }
        catch
        {
            return parsed;
        }
    }

    try
    {
        var resolved = Dns.GetHostAddresses(ipStr)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        if (resolved != null)
            return resolved;
    }
    catch { }

    Log.Warning("Could not parse or resolve Hosting:Http:Ip '{ConfiguredIp}'. Falling back to 127.0.0.1.", ipStr);
    return IPAddress.Loopback;
}

static string? ResolveCertFilePath(string rawPath, string contentRootPath)
{
    string normalized = rawPath.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
    if (Path.IsPathRooted(normalized) && File.Exists(normalized))
        return normalized;

    string[] baseDirs =
    [
        contentRootPath,
        Path.GetFullPath(Path.Combine(contentRootPath, "..", "..")),
        AppContext.BaseDirectory,
        "/etc/dcs-verifier",
        "/var/lib/dcs-verifier"
    ];

    foreach (var baseDir in baseDirs)
    {
        try
        {
            string candidate = Path.GetFullPath(Path.Combine(baseDir, normalized));
            if (File.Exists(candidate))
                return candidate;
        }
        catch { }
    }

    return null;
}

static IPAddress? TryExtractRightmostForwardedIp(Microsoft.Extensions.Primitives.StringValues headerValues)
{
    if (Microsoft.Extensions.Primitives.StringValues.IsNullOrEmpty(headerValues))
        return null;

    string raw = headerValues.ToString();
    string? rightmost = raw
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .LastOrDefault();

    return TryParseSingleIp(rightmost);
}

static IPAddress? TryParseIpHeader(Microsoft.Extensions.Primitives.StringValues headerValues)
{
    if (Microsoft.Extensions.Primitives.StringValues.IsNullOrEmpty(headerValues))
        return null;

    return TryParseSingleIp(headerValues.ToString().Trim());
}

static IPAddress? TryParseSingleIp(string? value)
{
    if (string.IsNullOrWhiteSpace(value))
        return null;

    if (IPAddress.TryParse(value, out var ip))
        return ip;

    if (IPEndPoint.TryParse(value, out var endpoint))
        return endpoint.Address;

    return null;
}

public partial class Program { }
