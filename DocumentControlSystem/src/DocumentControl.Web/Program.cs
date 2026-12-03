using System.Security.Authentication;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using DocumentControl.Application.Common;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Security;
using DocumentControl.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Serilog;

// =========================================================
// Bootstrap Serilog before anything else so startup errors
// are captured in the log file.
// =========================================================
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    // Cross-platform OS service integration (Linux systemd & Windows Service)
    builder.Host.UseSystemd();
    builder.Host.UseWindowsService(options =>
        options.ServiceName = "DocControl.Web");

    // На Linux симлинк /opt/doccontrol/web/appsettings.json -> /etc/doccontrol/web.appsettings.json
    // не триггерит inotify на целевом файле, а добавление второго источника поверх симлинка вызывает
    // склейку массивов (AllowedRoots) по индексам. Поэтому ЗАМЕНЯЕМ источник appsettings.json на реальный файл.
    if (OperatingSystem.IsLinux() && File.Exists("/etc/doccontrol/web.appsettings.json"))
    {
        for (int i = builder.Configuration.Sources.Count - 1; i >= 0; i--)
        {
            if (builder.Configuration.Sources[i] is Microsoft.Extensions.Configuration.Json.JsonConfigurationSource jsonSrc &&
                string.Equals(jsonSrc.Path, "appsettings.json", StringComparison.OrdinalIgnoreCase))
            {
                var etcSource = new Microsoft.Extensions.Configuration.Json.JsonConfigurationSource
                {
                    FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider("/etc/doccontrol"),
                    Path = "web.appsettings.json",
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

    // Network / Listening URLs & Domains + TLS Certificate Resolution
    string? configuredUrls = ReadConfiguredUrlsFromAppSettings(builder.Environment.ContentRootPath)
        ?? builder.Configuration["Urls"]
        ?? builder.Configuration["Web:Urls"];
    var (usableUrls, bindingState) = DocumentControl.Web.Services.NetworkBindingService.ResolveUrls(configuredUrls);
    usableUrls = ConfigureKestrelTlsAndResolveUrls(builder, usableUrls, bindingState);
    builder.WebHost.UseUrls(usableUrls);
    builder.Services.AddSingleton(bindingState);

    // Serilog
    string webLogDir = ResolveLogDir("DocumentControl.Web");
    var minLevelStr = builder.Configuration["Logging:LogLevel:Default"] ?? "Information";
    var minLevel = Enum.TryParse<Serilog.Events.LogEventLevel>(minLevelStr, true, out var lvl)
        ? lvl
        : Serilog.Events.LogEventLevel.Information;

    builder.Logging.ClearProviders();
    builder.Logging.SetMinimumLevel(minLevel == Serilog.Events.LogEventLevel.Debug ? LogLevel.Debug : LogLevel.Information);

    builder.Host.UseSerilog((ctx, services, config) =>
    {
        config.ReadFrom.Configuration(ctx.Configuration)
              .ReadFrom.Services(services)
              .MinimumLevel.Is(minLevel)
              .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
              .MinimumLevel.Override("Microsoft.Hosting.Lifetime", Serilog.Events.LogEventLevel.Information)
              .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
              .MinimumLevel.Override("System.Net.Http.HttpClient", Serilog.Events.LogEventLevel.Warning)
              .Enrich.FromLogContext()
              .Enrich.WithProperty("MachineName", Environment.MachineName)
              .WriteTo.Console(
                  outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
              .WriteTo.File(
                  path: Path.Combine(webLogDir, "web-.log"),
                  rollingInterval: RollingInterval.Day,
                  retainedFileCountLimit: 30,
                  outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}");
    });

    // DataProtection: сохраняем ключи шифрования cookie в защищённый каталог (поддержка Linux ProtectHome=true)
    try
    {
        string dpKeysDir = OperatingSystem.IsLinux() && Directory.Exists("/var/lib/doccontrol/keys")
            ? "/var/lib/doccontrol/keys/dataprotection"
            : Path.Combine(AppPathResolver.GetSharedBaseRoot(), "data", "keys", "dataprotection");
        Directory.CreateDirectory(dpKeysDir);
        builder.Services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(dpKeysDir))
            .SetApplicationName("rev-dcs-master");
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "Не удалось настроить постоянное хранилище ключей DataProtection.");
    }

    // Cookie Authentication & RBAC Authorization
    builder.Services
        .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie(options =>
        {
            options.Cookie.Name = "doccontrol_auth";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.LoginPath = "/login";
            options.AccessDeniedPath = "/access-denied";
            options.ExpireTimeSpan = TimeSpan.FromHours(12);
            options.SlidingExpiration = true;

            options.Events.OnValidatePrincipal = async context =>
            {
                var idClaim = context.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(idClaim) || !int.TryParse(idClaim, out int userId))
                {
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    return;
                }

                var authService = context.HttpContext.RequestServices.GetRequiredService<IUserAuthService>();
                var dbUser = await authService.GetUserByIdAsync(userId, context.HttpContext.RequestAborted);
                if (dbUser is null || !dbUser.IsActive)
                {
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    return;
                }

                // Мгновенная синхронизация роли и имени при изменении Администратором
                string currentRole = context.Principal?.FindFirst(ClaimTypes.Role)?.Value ?? string.Empty;
                if (!string.Equals(currentRole, dbUser.RoleClaimName, StringComparison.Ordinal))
                {
                    var claims = new List<Claim>
                    {
                        new(ClaimTypes.NameIdentifier, dbUser.Id.ToString()),
                        new(ClaimTypes.Name, dbUser.Username),
                        new("DisplayName", dbUser.DisplayName),
                        new(ClaimTypes.Role, dbUser.RoleClaimName)
                    };
                    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
                    context.ReplacePrincipal(new ClaimsPrincipal(identity));
                    context.ShouldRenew = true;
                }
            };
        });

    builder.Services.AddAuthorization(options =>
    {
        options.AddPolicy(RbacPolicies.CanViewRegistry, policy =>
            policy.RequireRole(RbacPolicies.RoleGuest, RbacPolicies.RoleEditor, RbacPolicies.RoleAdministrator));

        options.AddPolicy(RbacPolicies.CanManageDocuments, policy =>
            policy.RequireRole(RbacPolicies.RoleEditor, RbacPolicies.RoleAdministrator));

        options.AddPolicy(RbacPolicies.CanViewSettings, policy =>
            policy.RequireRole(RbacPolicies.RoleEditor, RbacPolicies.RoleAdministrator));

        options.AddPolicy(RbacPolicies.CanAdministerSystem, policy =>
            policy.RequireRole(RbacPolicies.RoleAdministrator));
    });

    // Razor Pages
    builder.Services.AddRazorPages(options =>
    {
        options.Conventions.AuthorizeFolder("/");
        options.Conventions.AllowAnonymousToPage("/Account/Login");
        options.Conventions.AllowAnonymousToPage("/Account/AccessDenied");
        options.Conventions.AllowAnonymousToPage("/Error");
    });

    // SignalR (real-time Worker → Browser)
    builder.Services.AddSignalR();

    // Infrastructure (DB, services, file monitor)
    string dbPath = ResolveDbPath(builder.Configuration);
    builder.Services.AddInfrastructure(builder.Configuration, dbPath);

    // Health Watchdog & Real-Time Alerting Services
    builder.Services.AddSingleton<DocumentControl.Web.Services.WorkerWatchdogService>();
    builder.Services.AddSingleton<DocumentControl.Application.Interfaces.IWorkerStatusService>(sp =>
        sp.GetRequiredService<DocumentControl.Web.Services.WorkerWatchdogService>());
    builder.Services.AddHostedService(sp =>
        sp.GetRequiredService<DocumentControl.Web.Services.WorkerWatchdogService>());
    builder.Services.AddHostedService<DocumentControl.Web.Services.StorageHealthNotifierService>();

    // Verifier Nodes Health Watchdog (Master-Initiated Polling)
    builder.Services.AddSingleton<DocumentControl.Web.Services.NodeHealthWatchdogService>();
    builder.Services.AddSingleton<DocumentControl.Application.Interfaces.INodeHealthMonitorService>(sp =>
        sp.GetRequiredService<DocumentControl.Web.Services.NodeHealthWatchdogService>());
    builder.Services.AddHostedService(sp =>
        sp.GetRequiredService<DocumentControl.Web.Services.NodeHealthWatchdogService>());

    // Background Full Resync Service (runs outside HTTP request lifetime)
    builder.Services.AddSingleton<DocumentControl.Web.Services.BackgroundResyncService>();
    builder.Services.AddSingleton<DocumentControl.Web.Services.IBackgroundResyncService>(sp =>
        sp.GetRequiredService<DocumentControl.Web.Services.BackgroundResyncService>());
    builder.Services.AddHostedService(sp =>
        sp.GetRequiredService<DocumentControl.Web.Services.BackgroundResyncService>());

    // Build
    var app = builder.Build();

    // Initialize DB + start file monitor + Ed25519 security
    await app.Services.InitializeInfrastructureAsync();
    var keyProvider = app.Services.GetRequiredService<DocumentControl.Application.Security.IEd25519KeyProvider>();
    _ = keyProvider.GetPrivateKeyBytes();

    // Middleware pipeline
    if (!app.Environment.IsDevelopment())
    {
        app.UseExceptionHandler("/Error");
        app.UseHsts();
    }

    app.UseSerilogRequestLogging(options =>
    {
        // Подробная информация об отдельных HTTP-запросах и метриках ответов относится в Debug [DBG]
        options.GetLevel = (ctx, elapsed, ex) =>
        {
            if (ex != null || ctx.Response.StatusCode >= 500)
                return Serilog.Events.LogEventLevel.Error;

            if (ctx.Response.StatusCode >= 400)
                return Serilog.Events.LogEventLevel.Warning;

            if (ctx.Request.Path.StartsWithSegments("/css") ||
                ctx.Request.Path.StartsWithSegments("/js") ||
                ctx.Request.Path.StartsWithSegments("/lib") ||
                ctx.Request.Path.StartsWithSegments("/favicon.ico") ||
                ctx.Request.Path.StartsWithSegments("/favicon.svg") ||
                ctx.Request.Path.StartsWithSegments("/favicon-32x32.png"))
            {
                return Serilog.Events.LogEventLevel.Verbose;
            }

            return Serilog.Events.LogEventLevel.Debug;
        };
    });

    app.Use(async (ctx, next) =>
    {
        ctx.Response.Headers["X-Frame-Options"] = "DENY";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        ctx.Response.Headers["X-XSS-Protection"] = "1; mode=block";
        ctx.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        ctx.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'; object-src 'none'; base-uri 'self';";
        await next();
    });

    app.UseStaticFiles();
    app.UseRouting();
    app.UseAuthentication();
    app.UseAuthorization();

    // Отслеживание установления соединения с панелью: в [INF] логируется только факт подключения клиента с IP
    var panelConnectedClients = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>();
    app.Use(async (ctx, next) =>
    {
        var path = ctx.Request.Path.Value ?? string.Empty;
        if (!path.StartsWith("/css", StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith("/js", StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith("/lib", StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith("/favicon", StringComparison.OrdinalIgnoreCase))
        {
            string clientIp = GetClientIpAddress(ctx);
            var now = DateTime.UtcNow;
            if (!panelConnectedClients.TryGetValue(clientIp, out var lastSeen) || (now - lastSeen) > TimeSpan.FromMinutes(2))
            {
                panelConnectedClients[clientIp] = now;
                var user = ctx.User?.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(ctx.User.Identity.Name)
                    ? ctx.User.Identity.Name
                    : "гость";
                Log.Information("Установлено соединение с панелью управления (IP: {ClientIp}, Пользователь: {User})", clientIp, user);
            }
            else
            {
                panelConnectedClients[clientIp] = now;
            }
        }
        await next();
    });

    app.MapRazorPages();
    app.MapHub<DocumentControl.Web.Hubs.NotificationHub>("/hubs/notifications");

    string activeUrlsStr = string.Join("; ", usableUrls);
    if (bindingState.IsFallbackActive)
    {
        Log.Warning(
            "ВНИМАНИЕ: Сетевой адрес ({ConfiguredUrls}) недоступен. Веб-панель запущена в аварийном резервном режиме на {ActiveUrls}.",
            bindingState.ConfiguredUrls,
            bindingState.ActiveUrls);
    }
    if (bindingState.HasPortConflict && !string.IsNullOrWhiteSpace(bindingState.PortConflictWarningMessage))
    {
        Log.Warning("ПРЕДУПРЕЖДЕНИЕ О КОНФЛИКТЕ ПОРТОВ: {ConflictMessage}", bindingState.PortConflictWarningMessage);
    }
    Log.Information("DocumentControl Web starting on {Urls}. DB={DbPath}", activeUrlsStr, dbPath);
    await app.RunAsync();
}
catch (DatabaseFormatException ex)
{
    Log.Error(ex, "Ошибка формата базы данных: {Message}. Работа веб-приложения завершена штатно (без Fatal).", ex.Message);
}
catch (SqliteException ex)
{
    Log.Error(ex, "Ошибка SQLite при запуске веб-приложения (Код {SqliteErrorCode}): {Message}. Работа приложения завершена штатно (без Fatal).", ex.SqliteErrorCode, ex.Message);
}
catch (Exception ex) when (IsNetworkOrSocketException(ex))
{
    Log.Error(ex, "Критическая ошибка сетевого сокета при запуске веб-сервера. Работа приложения завершена штатно (без Fatal).");
}
catch (Exception ex) when (ex is not OperationCanceledException)
{
    Log.Fatal(ex, "Application terminated unexpectedly.");
}
finally
{
    Log.CloseAndFlush();
}

static bool IsNetworkOrSocketException(Exception? ex)
{
    while (ex != null)
    {
        if (ex is System.Net.Sockets.SocketException) return true;
        if (ex is System.IO.IOException ioEx && ioEx.InnerException is System.Net.Sockets.SocketException) return true;
        if (ex.GetType().FullName?.Contains("Kestrel", StringComparison.OrdinalIgnoreCase) == true &&
            ex.Message.Contains("address", StringComparison.OrdinalIgnoreCase)) return true;
        ex = ex.InnerException;
    }
    return false;
}
static string ResolveDbPath(IConfiguration config)
    => DocumentControl.Application.Common.AppPathResolver.ResolveDatabasePath(config["Database:Path"]);

static string ResolveLogDir(string projectName)
    => DocumentControl.Application.Common.AppPathResolver.ResolveLogDirectory();

static string GetClientIpAddress(HttpContext ctx)
{
    string? forwarded = ctx.Request.Headers["X-Forwarded-For"].FirstOrDefault();
    if (!string.IsNullOrWhiteSpace(forwarded))
    {
        var firstIp = forwarded.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(firstIp)) return firstIp;
    }
    return ctx.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";
}

static string? ReadConfiguredUrlsFromAppSettings(string contentRootPath)
{
    try
    {
        string appSettingsPath = Path.Combine(contentRootPath, "appsettings.json");
        if (!File.Exists(appSettingsPath))
            appSettingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");

        if (File.Exists(appSettingsPath))
        {
            var doc = JsonNode.Parse(File.ReadAllText(appSettingsPath));
            string? urls = doc?["Urls"]?.ToString();
            if (!string.IsNullOrWhiteSpace(urls))
                return urls;
        }
    }
    catch { }
    return null;
}

static string? ResolveCertFilePath(string? rawPath, string contentRootPath)
{
    if (string.IsNullOrWhiteSpace(rawPath))
        return null;

    string normalized = rawPath.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
    if (Path.IsPathRooted(normalized) && File.Exists(normalized))
        return normalized;

    string[] baseDirs =
    [
        contentRootPath,
        Path.GetFullPath(Path.Combine(contentRootPath, "..")),
        Path.GetFullPath(Path.Combine(contentRootPath, "..", "..")),
        AppContext.BaseDirectory,
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..")),
        "/var/lib/doccontrol",
        "/var/lib/doccontrol/data",
        "/etc/doccontrol"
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

static string[] ConfigureKestrelTlsAndResolveUrls(
    WebApplicationBuilder builder,
    string[] usableUrls,
    DocumentControl.Web.Services.NetworkBindingState bindingState)
{
    string? rawCertPath = builder.Configuration["Tls:CertPath"]
        ?? builder.Configuration["Kestrel:Certificates:Default:Path"];
    string? certPassword = builder.Configuration["Tls:CertPassword"]
        ?? builder.Configuration["Kestrel:Certificates:Default:Password"];

    bool hasHttpsUrl = usableUrls.Any(u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
    bool tlsEnabled = builder.Configuration.GetValue<bool>("Tls:Enabled", false)
        || !string.IsNullOrWhiteSpace(rawCertPath)
        || hasHttpsUrl;

    // Очищаем секцию Kestrel:Certificates:Default в памяти, чтобы встроенный загрузчик Kestrel
    // не падал с FileNotFoundException на относительных путях при несовпадении рабочей директории.
    builder.Configuration["Kestrel:Certificates:Default:Path"] = null;
    builder.Configuration["Kestrel:Certificates:Default:Password"] = null;

    if (!tlsEnabled && !hasHttpsUrl)
        return usableUrls;

    string? resolvedCertPath = ResolveCertFilePath(rawCertPath ?? "data/certs/dcs_panel.pfx", builder.Environment.ContentRootPath);
    if (resolvedCertPath != null && File.Exists(resolvedCertPath))
    {
        try
        {
            var cert = X509CertificateLoader_LoadPkcs12(resolvedCertPath, certPassword);
            builder.WebHost.ConfigureKestrel(serverOptions =>
            {
                serverOptions.ConfigureHttpsDefaults(httpsOptions =>
                {
                    httpsOptions.ServerCertificate = cert;
                    httpsOptions.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                });
            });

            Log.Information(
                "TLS/HTTPS сертификат успешно загружен: {CertPath} (Subject: {Subject}, Алгоритм ключа: {KeyAlg}, До: {NotAfter:yyyy-MM-dd})",
                resolvedCertPath, cert.Subject, cert.PublicKey.Oid.FriendlyName ?? cert.GetKeyAlgorithm(), cert.NotAfter);
            return usableUrls;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка загрузки SSL/TLS сертификата из '{CertPath}' (проверьте, что файл принадлежит пользователю службы doccontrol и пароль PFX верен). Выполняется аварийный откат на HTTP.", resolvedCertPath);
            bindingState.IsFallbackActive = true;
            bindingState.BindingErrorMessage = $"Ошибка загрузки SSL-сертификата ({ex.Message}). Выполнен откат на HTTP.";
        }
    }
    else if (hasHttpsUrl)
    {
        Log.Error("Файл SSL/TLS сертификата не найден (искали: '{RawPath}'). Выполняется аварийный откат на HTTP.", rawCertPath ?? "data/certs/dcs_panel.pfx");
        bindingState.IsFallbackActive = true;
        bindingState.BindingErrorMessage = $"Файл SSL-сертификата '{rawCertPath ?? "data/certs/dcs_panel.pfx"}' не найден. Выполнен откат на HTTP.";
    }

    if (hasHttpsUrl)
    {
        var downgraded = usableUrls
            .Select(u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? "http://" + u.Substring("https://".Length)
                : u)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        bindingState.ActiveUrls = string.Join(";", downgraded);
        return downgraded;
    }

    return usableUrls;
}

static X509Certificate2 X509CertificateLoader_LoadPkcs12(string path, string? password)
{
    // На Windows Schannel требует UserKeySet или DefaultKeySet (не EphemeralKeySet!)
    try
    {
        return new X509Certificate2(path, password, X509KeyStorageFlags.DefaultKeySet);
    }
    catch
    {
        return new X509Certificate2(path, password, X509KeyStorageFlags.UserKeySet);
    }
}
