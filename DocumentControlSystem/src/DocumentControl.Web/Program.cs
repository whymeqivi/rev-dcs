using System.Collections.Concurrent;
using System.Net;
using System.Security.Authentication;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using DocumentControl.Application.Common;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Security;
using DocumentControl.Infrastructure;
using DocumentControl.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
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

    // Гарантируем reloadOnChange: true для appsettings.json (A-5)
    for (int i = 0; i < builder.Configuration.Sources.Count; i++)
    {
        if (builder.Configuration.Sources[i] is Microsoft.Extensions.Configuration.Json.JsonConfigurationSource jsonSrc &&
            string.Equals(jsonSrc.Path, "appsettings.json", StringComparison.OrdinalIgnoreCase))
        {
            jsonSrc.ReloadOnChange = true;
        }
    }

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

    // Dynamic Verifier Node Configuration (reloadOnChange: true)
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

    // Network / Listening URLs & Domains + TLS Certificate Resolution (Fail-Fast in non-Development unless AllowInsecureHttp)
    bool allowInsecureHttp = builder.Configuration.GetValue<bool>("Security:AllowInsecureHttp", false);
    string? configuredUrls = ReadConfiguredUrlsFromAppSettings(builder.Environment.ContentRootPath)
        ?? builder.Configuration["Urls"]
        ?? builder.Configuration["Web:Urls"];
    var (usableUrls, bindingState) = DocumentControl.Web.Services.NetworkBindingService.ResolveUrls(configuredUrls);
    usableUrls = DocumentControl.Web.WebSecurityStartup.ConfigureKestrelTlsAndResolveUrls(builder, usableUrls, bindingState, allowInsecureHttp);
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

    // Кэш с SizeLimit для быстрой проверки SecurityStamp / IsActive / MustChangePassword (M-1)
    builder.Services.AddMemoryCache(options =>
    {
        options.SizeLimit = 10_000;
    });

    // DataProtection: сохраняем ключи шифрования cookie в защищённый каталог с закрытыми ACL / 0700 (без Windows DPAPI для переносимости бэкапов M-11)
    try
    {
        string dpKeysDir = OperatingSystem.IsLinux() && Directory.Exists("/var/lib/doccontrol/keys")
            ? "/var/lib/doccontrol/keys/dataprotection"
            : Path.Combine(AppPathResolver.GetSharedBaseRoot(), "data", "keys", "dataprotection");
        KeyPermissionValidator.EnsureSecureDirectory(dpKeysDir);
        builder.Services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(dpKeysDir))
            .SetApplicationName("rev-dcs-master");
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "Не удалось настроить постоянное хранилище ключей DataProtection.");
    }

    // Cookie Authentication & Antiforgery & RBAC Authorization
    bool hasTrustedProxies = builder.Configuration.GetSection("Security:TrustedProxies")
        .Get<string[]>()?.Any(p => !string.IsNullOrWhiteSpace(p)) == true;
    CookieSecurePolicy cookieSecurePolicy = DocumentControl.Web.WebSecurityStartup.ResolveCookieSecurePolicy(
        usableUrls, allowInsecureHttp, hasTrustedProxies);
    if (cookieSecurePolicy != CookieSecurePolicy.Always)
    {
        Log.Warning(
            "Панель работает без активного HTTPS/TrustedProxies (Urls: {Urls}). Cookie SecurePolicy установлен в SameAsRequest; для продакшена настройте TLS-сертификат через Конфигуратор.",
            string.Join("; ", usableUrls));
    }

    builder.Services.AddAntiforgery(options =>
    {
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = cookieSecurePolicy;
    });

    builder.Services
        .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie(options =>
        {
            options.Cookie.Name = "doccontrol_auth";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = cookieSecurePolicy;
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

                var cache = context.HttpContext.RequestServices.GetRequiredService<IMemoryCache>();
                string cacheKey = UserAuthService.GetValidationCacheKey(userId);
                if (!cache.TryGetValue(cacheKey, out AppUser? dbUser))
                {
                    var authService = context.HttpContext.RequestServices.GetRequiredService<IUserAuthService>();
                    dbUser = await authService.GetUserByIdAsync(userId, context.HttpContext.RequestAborted);
                    if (dbUser is not null)
                    {
                        cache.Set(cacheKey, dbUser, new MemoryCacheEntryOptions
                        {
                            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(8),
                            Size = 1
                        });
                    }
                }

                if (dbUser is null || !dbUser.IsActive)
                {
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    return;
                }

                // Мгновенный отзыв сессии при несовпадении SecurityStamp (M-1)
                string currentStamp = context.Principal?.FindFirst("SecurityStamp")?.Value ?? string.Empty;
                if (!string.Equals(currentStamp, dbUser.SecurityStamp, StringComparison.Ordinal))
                {
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    return;
                }

                // Синхронизация роли, отображаемого имени и флага MustChangePassword
                string currentRole = context.Principal?.FindFirst(ClaimTypes.Role)?.Value ?? string.Empty;
                string currentMustChange = context.Principal?.FindFirst("MustChangePassword")?.Value ?? string.Empty;
                string expectedMustChange = dbUser.MustChangePassword ? "true" : "false";
                if (!string.Equals(currentRole, dbUser.RoleClaimName, StringComparison.Ordinal) ||
                    !string.Equals(currentMustChange, expectedMustChange, StringComparison.Ordinal))
                {
                    var claims = new List<Claim>
                    {
                        new(ClaimTypes.NameIdentifier, dbUser.Id.ToString()),
                        new(ClaimTypes.Name, dbUser.Username),
                        new("DisplayName", dbUser.DisplayName),
                        new(ClaimTypes.Role, dbUser.RoleClaimName),
                        new("SecurityStamp", dbUser.SecurityStamp),
                        new("MustChangePassword", expectedMustChange)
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

    // One-time post-upgrade notice for Administrators
    builder.Services.AddSingleton<DocumentControl.Web.Services.AdminReleaseNoticeService>();

    // Build
    var app = builder.Build();

    // Initialize DB + start file monitor + Ed25519 security
    await app.Services.InitializeInfrastructureAsync();
    var keyProvider = app.Services.GetRequiredService<DocumentControl.Application.Security.IEd25519KeyProvider>();
    _ = keyProvider.GetPrivateKeyBytes();

    // Доверенные reverse-proxy (M-2, L-8)
    app.UseForwardedHeaders(DocumentControl.Web.WebSecurityStartup.BuildForwardedHeadersOptions(builder.Configuration));

    // Middleware pipeline: всегда скрываем стектрейсы от браузера (без DeveloperExceptionPage)
    app.UseExceptionHandler("/Error");
    if (!app.Environment.IsDevelopment())
    {
        app.UseHsts();
    }

    if (usableUrls.Any(u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
    {
        app.UseHttpsRedirection();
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
        ctx.Response.Headers["X-XSS-Protection"] = "0";
        ctx.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        ctx.Response.Headers["Content-Security-Policy"] =
            "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'self' ws: wss:; frame-ancestors 'none'; object-src 'none'; base-uri 'self'; form-action 'self';";
        await next();
    });

    app.UseStaticFiles();
    app.UseRouting();
    app.UseAuthentication();
    app.UseAuthorization();

    // Принудительный редирект залогиненного пользователя с MustChangePassword == true на /Account/ChangePassword (H-2)
    app.Use(async (ctx, next) =>
    {
        if (ctx.User?.Identity?.IsAuthenticated == true &&
            ctx.User.HasClaim("MustChangePassword", "true"))
        {
            string path = ctx.Request.Path.Value ?? string.Empty;
            bool isAllowedPath =
                path.StartsWith("/Account/ChangePassword", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/Account/Logout", StringComparison.OrdinalIgnoreCase) ||
                (path.Equals("/login", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(ctx.Request.Query["handler"], "Logout", StringComparison.OrdinalIgnoreCase)) ||
                path.StartsWith("/access-denied", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/Error", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/css", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/js", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/lib", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/favicon", StringComparison.OrdinalIgnoreCase);

            if (!isAllowedPath)
            {
                ctx.Response.Redirect("/Account/ChangePassword");
                return;
            }
        }

        await next();
    });

    // Отслеживание установления соединения с панелью (ограниченный словарь до 5 000 записей, TTL 10 минут)
    var panelConnectedClients = new ConcurrentDictionary<string, DateTime>();
    long lastPanelCleanupTicks = DateTime.UtcNow.Ticks;
    app.Use(async (ctx, next) =>
    {
        var path = ctx.Request.Path.Value ?? string.Empty;
        if (!path.StartsWith("/css", StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith("/js", StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith("/lib", StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith("/favicon", StringComparison.OrdinalIgnoreCase))
        {
            string clientIp = DocumentControl.Web.WebSecurityStartup.GetClientIpAddress(ctx);
            var now = DateTime.UtcNow;
            bool shouldLog = DocumentControl.Web.WebSecurityStartup.TrackPanelClientConnection(panelConnectedClients, clientIp, now, ref lastPanelCleanupTicks);
            if (shouldLog)
            {
                var user = ctx.User?.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(ctx.User.Identity.Name)
                    ? ctx.User.Identity.Name
                    : "гость";
                Log.Information("Установлено соединение с панелью управления (IP: {ClientIp}, Пользователь: {User})", clientIp, user);
            }
        }
        await next();
    });

    app.MapRazorPages();
    app.MapHub<DocumentControl.Web.Hubs.NotificationHub>("/hubs/notifications");
    app.MapPost("/api/admin/release-notice/acknowledge", async (
        HttpContext ctx,
        Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery,
        DocumentControl.Web.Services.AdminReleaseNoticeService noticeService) =>
    {
        try
        {
            await antiforgery.ValidateRequestAsync(ctx);
        }
        catch (Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException)
        {
            return Results.BadRequest(new { error = "Invalid antiforgery token." });
        }

        await noticeService.AcknowledgeAsync(
            ctx.User?.Identity?.Name ?? "Administrator",
            ctx.RequestAborted);

        string accept = ctx.Request.Headers.Accept.ToString();
        if (accept.Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Ok(new
            {
                acknowledged = true,
                version = noticeService.ActiveReleaseVersion
            });
        }

        string? referer = ctx.Request.Headers.Referer.ToString();
        if (!string.IsNullOrWhiteSpace(referer) &&
            Uri.TryCreate(referer, UriKind.Absolute, out var refUri) &&
            string.Equals(refUri.Host, ctx.Request.Host.Host, StringComparison.OrdinalIgnoreCase) &&
            refUri.PathAndQuery.StartsWith('/') &&
            !refUri.PathAndQuery.StartsWith("//", StringComparison.Ordinal) &&
            !refUri.PathAndQuery.StartsWith("/\\", StringComparison.Ordinal))
        {
            return Results.LocalRedirect(refUri.PathAndQuery);
        }

        return Results.LocalRedirect("/dashboard");
    }).RequireAuthorization(RbacPolicies.CanAdministerSystem);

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
    Environment.ExitCode = 1;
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
    => AppPathResolver.ResolveDatabasePath(config["Database:Path"]);

static string ResolveLogDir(string projectName)
    => AppPathResolver.ResolveLogDirectory();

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

namespace DocumentControl.Web
{
    public static class WebSecurityStartup
    {
        public const int MaxPanelConnectedClients = 5_000;
        public static readonly TimeSpan PanelClientTtl = TimeSpan.FromMinutes(10);

    public static string? ResolveCertFilePath(string? rawPath, string contentRootPath)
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

    public static string[] ConfigureKestrelTlsAndResolveUrls(
        WebApplicationBuilder builder,
        string[] usableUrls,
        DocumentControl.Web.Services.NetworkBindingState bindingState,
        bool allowInsecureHttp)
    {
        string? rawCertPath = builder.Configuration["Tls:CertPath"]
            ?? builder.Configuration["Kestrel:Certificates:Default:Path"];
        string? certPassword = builder.Configuration["Tls:CertPassword"]
            ?? builder.Configuration["Kestrel:Certificates:Default:Password"];

        bool hasHttpsUrl = usableUrls.Any(u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        bool explicitTlsRequested = builder.Configuration.GetValue<bool>("Tls:Enabled", false)
            || !string.IsNullOrWhiteSpace(rawCertPath);
        bool tlsEnabled = explicitTlsRequested || hasHttpsUrl;

        // Очищаем секцию Kestrel:Certificates:Default в памяти, чтобы встроенный загрузчик Kestrel
        // не падал с FileNotFoundException на относительных путях при несовпадении рабочей директории.
        builder.Configuration["Kestrel:Certificates:Default:Path"] = null;
        builder.Configuration["Kestrel:Certificates:Default:Password"] = null;

        bool isDevelopment = builder.Environment.IsDevelopment();

        if (!tlsEnabled)
        {
            if (!isDevelopment && allowInsecureHttp)
            {
                Log.Warning("ВНИМАНИЕ: Включён небезопасный режим HTTP (Security:AllowInsecureHttp=true). Трафик и cookie передаются без TLS.");
            }
            return usableUrls;
        }

        string targetRawPath = rawCertPath ?? "data/certs/dcs_panel.pfx";
        string? resolvedCertPath = ResolveCertFilePath(targetRawPath, builder.Environment.ContentRootPath);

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
                if (!isDevelopment && !allowInsecureHttp && hasHttpsUrl)
                {
                    Log.Fatal(
                        ex,
                        "КРИТИЧЕСКАЯ ОШИБКА TLS: Ошибка загрузки SSL/TLS сертификата '{CertPath}' в non-Development окружении (Security:AllowInsecureHttp=false). Старт прерван (Fail-Fast).",
                        resolvedCertPath);
                    throw new InvalidOperationException(
                        $"Fail-Fast TLS: не удалось загрузить сертификат '{resolvedCertPath}': {ex.Message}",
                        ex);
                }

                Log.Warning(
                    ex,
                    "Ошибка загрузки SSL/TLS сертификата из '{CertPath}' (проверьте права и пароль PFX). Выполняется откат на HTTP (Development={IsDev}, AllowInsecureHttp={AllowInsecureHttp}).",
                    resolvedCertPath, isDevelopment, allowInsecureHttp);
                bindingState.IsFallbackActive = true;
                bindingState.BindingErrorMessage = $"Ошибка загрузки SSL-сертификата ({ex.Message}). Выполнен откат на HTTP.";
            }
        }
        else if (hasHttpsUrl)
        {
            if (!isDevelopment && !allowInsecureHttp)
            {
                Log.Fatal(
                    "КРИТИЧЕСКАЯ ОШИБКА TLS: Файл SSL/TLS сертификата '{CertPath}' не найден в non-Development окружении (Security:AllowInsecureHttp=false). Старт прерван (Fail-Fast).",
                    targetRawPath);
                throw new FileNotFoundException(
                    $"Fail-Fast TLS: файл SSL/TLS сертификата '{targetRawPath}' не найден.",
                    targetRawPath);
            }

            Log.Warning(
                "Файл SSL/TLS сертификата не найден (искали: '{RawPath}'). Выполняется откат на HTTP (Development={IsDev}, AllowInsecureHttp={AllowInsecureHttp}).",
                targetRawPath, isDevelopment, allowInsecureHttp);
            bindingState.IsFallbackActive = true;
            bindingState.BindingErrorMessage = $"Файл SSL-сертификата '{targetRawPath}' не найден. Выполнен откат на HTTP.";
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

    private static X509Certificate2 X509CertificateLoader_LoadPkcs12(string path, string? password)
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

    public static CookieSecurePolicy ResolveCookieSecurePolicy(
        string[] activeUrls,
        bool allowInsecureHttp,
        bool hasTrustedProxies)
    {
        bool hasActiveHttps = activeUrls.Any(u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        bool requireSecureCookies = !allowInsecureHttp && (hasActiveHttps || hasTrustedProxies);
        return requireSecureCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    }

    public static string GetClientIpAddress(HttpContext ctx)
        => ctx.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";

    public static ForwardedHeadersOptions BuildForwardedHeadersOptions(IConfiguration configuration)
    {
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1
        };

        string[] trustedProxies = configuration.GetSection("Security:TrustedProxies").Get<string[]>() ?? [];
        foreach (string entry in trustedProxies)
        {
            if (string.IsNullOrWhiteSpace(entry))
                continue;

            string trimmed = entry.Trim();
            int slashIdx = trimmed.IndexOf('/');
            if (slashIdx > 0)
            {
                if (IPAddress.TryParse(trimmed[..slashIdx], out var netIp) &&
                    int.TryParse(trimmed[(slashIdx + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int prefixLen))
                {
                    int maxPrefix = netIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
                    if (prefixLen >= 0 && prefixLen <= maxPrefix)
                    {
                        options.KnownNetworks.Add(new Microsoft.AspNetCore.HttpOverrides.IPNetwork(netIp, prefixLen));
                        continue;
                    }
                }

                Log.Warning("Игнорируется некорректная запись Security:TrustedProxies: '{Entry}'.", entry);
            }
            else if (IPAddress.TryParse(trimmed, out var proxyIp))
            {
                options.KnownProxies.Add(proxyIp);
            }
            else
            {
                Log.Warning("Игнорируется некорректная запись Security:TrustedProxies: '{Entry}'.", entry);
            }
        }

        return options;
    }

    public static bool TrackPanelClientConnection(
        ConcurrentDictionary<string, DateTime> clients,
        string clientIp,
        DateTime utcNow,
        ref long lastCleanupTicks)
    {
        long lastTicks = Interlocked.Read(ref lastCleanupTicks);
        if (clients.Count >= MaxPanelConnectedClients ||
            (utcNow.Ticks - lastTicks) > TimeSpan.FromMinutes(1).Ticks)
        {
            if (Interlocked.CompareExchange(ref lastCleanupTicks, utcNow.Ticks, lastTicks) == lastTicks ||
                clients.Count >= MaxPanelConnectedClients)
            {
                PrunePanelClients(clients, utcNow);
            }
        }

        bool shouldLog = !clients.TryGetValue(clientIp, out var lastSeen) ||
                         (utcNow - lastSeen) > TimeSpan.FromMinutes(2);
        clients[clientIp] = utcNow;
        return shouldLog;
    }

    private static void PrunePanelClients(ConcurrentDictionary<string, DateTime> clients, DateTime utcNow)
    {
        foreach (var kvp in clients)
        {
            if ((utcNow - kvp.Value) > PanelClientTtl)
            {
                clients.TryRemove(kvp.Key, out _);
            }
        }

        if (clients.Count >= MaxPanelConnectedClients)
        {
            int toEvict = clients.Count - MaxPanelConnectedClients + 100;
            foreach (var oldest in clients.OrderBy(k => k.Value).Take(toEvict))
            {
                clients.TryRemove(oldest.Key, out _);
            }
        }
    }
    }
}
