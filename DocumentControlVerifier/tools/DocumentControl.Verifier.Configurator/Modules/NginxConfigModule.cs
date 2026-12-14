using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace DocumentControl.Verifier.Configurator.Modules;

/// <summary>
/// Модуль генерации, валидации, экспорта и проверки конфигурации Nginx (M-8, L-4).
/// </summary>
internal static partial class NginxConfigModule
{
    private static readonly char[] ForbiddenNginxChars = [';', '{', '}', '\r', '\n', '"', '\'', '`', '$', '#'];

    [GeneratedRegex(@"^(\*\.)?[A-Za-z0-9_]([A-Za-z0-9_-]*[A-Za-z0-9_])?(\.[A-Za-z0-9_]([A-Za-z0-9_-]*[A-Za-z0-9_])?)*$")]
    private static partial Regex HostnameRegex();

    [GeneratedRegex(@"^(\[[0-9a-fA-F:]+\]|[A-Za-z0-9._-]+):([0-9]{1,5})$")]
    private static partial Regex HostPortRegex();

    [GeneratedRegex(@"^[A-Za-z0-9/._-]+$")]
    private static partial Regex UnixSocketPathRegex();

    public static void MenuNginx(string path, string repoRoot)
    {
        while (true)
        {
            try { Console.Clear(); } catch { }
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("===============================================================");
            Console.WriteLine("       ВЕБ-СЕРВЕР NGINX: ИНТЕГРАЦИЯ, SSL И IP-ПЕРИМЕТР         ");
            Console.WriteLine("===============================================================");
            Console.ResetColor();

            string? nginxCliPath = FindNginxExecutable();
            bool nginxFound = !string.IsNullOrEmpty(nginxCliPath);
            var (upstream, _) = GetNginxParamsFromConfig(path);
            var cfg = GetNginxConfigSettings(path, repoRoot);

            Console.WriteLine($"  Исполняемый файл Nginx : {(nginxFound ? $"{nginxCliPath} (найден)" : "Не найден в PATH (можно экспортировать конфиг)")}");
            Console.WriteLine($"  Домен узла (server_name): {cfg.DomainName}");
            Console.WriteLine($"  Порт Nginx (listen)    : {cfg.ListenPort} ({(cfg.EnableSsl ? "HTTPS/SSL" : "HTTP")})");
            Console.WriteLine($"  Бэкенд Kestrel upstream: {upstream}");
            Console.WriteLine($"  Файл конфига Nginx     : {cfg.ExportPath}");

            var (portInUse, portListeners, portOwners) = InspectPortUsage(cfg.ListenPort);
            if (portInUse)
            {
                bool onlyNginx = portOwners.Count > 0 && portOwners.All(o => o.Contains("nginx", StringComparison.OrdinalIgnoreCase));
                Console.ForegroundColor = onlyNginx ? ConsoleColor.Green : ConsoleColor.Yellow;
                string ownersText = portOwners.Count > 0 ? $" [Процессы: {string.Join(", ", portOwners)}]" : "";
                Console.WriteLine($"  Статус порта {cfg.ListenPort,-5}     : ЗАНЯТ ({string.Join(", ", portListeners)}){ownersText}");
                if (!onlyNginx)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine($"  ⚠️  ПРЕДУПРЕЖДЕНИЕ: На порту {cfg.ListenPort} уже слушает другой сервис!");
                    Console.WriteLine($"      В Windows сокет на конкретном IP (127.0.0.1:{cfg.ListenPort}) перехватывает трафик раньше Nginx (0.0.0.0:{cfg.ListenPort}).");
                    Console.WriteLine($"      Рекомендуется сменить порт прослушивания Nginx (напр. 8080).");
                }
                Console.ResetColor();
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"  Статус порта {cfg.ListenPort,-5}     : СВОБОДЕН (готов к запуску Nginx)");
                Console.ResetColor();
            }

            Console.WriteLine();
            Console.WriteLine("  1. 📄 Сгенерировать и просмотреть конфигурацию Nginx для этого узла");
            Console.WriteLine("  2. 💾 Экспортировать конфигурацию Nginx в файл (deploy/nginx или /etc/nginx)");
            Console.WriteLine("  3. 🌐 Изменить домен (server_name) и порт прослушивания Nginx (listen)");
            Console.WriteLine("  4. 🛡️ Настроить белый список IP в Nginx для Sync API (location /api/v1/)");
            Console.WriteLine("  5. 🔒 Настроить SSL/TLS терминацию (HTTPS сертификаты)");
            Console.WriteLine("  6. 🧪 Проверить синтаксис Nginx конфигурации (nginx -t)");
            Console.WriteLine("  7. 🔄 Перезагрузить Nginx (nginx -s reload)");
            Console.WriteLine("  8. 🔐 Сгенерировать самоподписанный SSL-сертификат (.crt + .key) для Nginx");
            Console.WriteLine("  0. Назад в главное меню");
            Console.WriteLine();
            Console.Write("Выберите действие [0-8]: ");

            var choice = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(choice) || choice == "0") return;

            switch (choice)
            {
                case "1":
                    PreviewNginxConfig(path, repoRoot);
                    ConsoleUiHelper.Pause();
                    break;

                case "2":
                    ExportNginxConfig(path, repoRoot);
                    ConsoleUiHelper.Pause();
                    break;

                case "3":
                    ConfigureNginxDomainAndPort(path, repoRoot);
                    ConsoleUiHelper.Pause();
                    break;

                case "4":
                    ConfigureNginxIpWhitelist(path);
                    ConsoleUiHelper.Pause();
                    break;

                case "5":
                    ConfigureNginxSsl(path, repoRoot);
                    ConsoleUiHelper.Pause();
                    break;

                case "6":
                    TestNginxSyntax(nginxCliPath);
                    ConsoleUiHelper.Pause();
                    break;

                case "7":
                    ReloadNginx(nginxCliPath);
                    ConsoleUiHelper.Pause();
                    break;

                case "8":
                    TlsCertificateModule.GenerateSelfSignedNginxCert(path, repoRoot);
                    ConsoleUiHelper.Pause();
                    break;

                default:
                    break;
            }
        }
    }

    public static bool HasForbiddenNginxChars(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return false;

        foreach (char c in value)
        {
            if (char.IsControl(c) || ForbiddenNginxChars.Contains(c))
                return true;
        }
        return false;
    }

    public static bool TryValidateDomainName(string? domain, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(domain))
        {
            error = "Доменное имя не может быть пустым.";
            return false;
        }

        if (domain.Length > 253 || domain.Any(char.IsWhiteSpace) || HasForbiddenNginxChars(domain))
        {
            error = "Доменное имя содержит недопустимые символы (пробелы, ';', '{', '}', кавычки, переводы строк или спецсимволы).";
            return false;
        }

        if (IPAddress.TryParse(domain, out _))
            return true;

        if (!HostnameRegex().IsMatch(domain))
        {
            error = "Некорректный формат доменного имени (разрешены латиница, цифры, '-', '_', '.' и ведущий wildcard '*.').";
            return false;
        }

        return true;
    }

    public static bool TryValidateUpstreamTarget(string? upstream, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(upstream))
        {
            error = "Upstream Kestrel не может быть пустым.";
            return false;
        }

        if (upstream.Any(char.IsWhiteSpace) || HasForbiddenNginxChars(upstream))
        {
            error = "Адрес upstream содержит недопустимые символы или пробелы.";
            return false;
        }

        if (upstream.StartsWith("unix:", StringComparison.OrdinalIgnoreCase))
        {
            string sockPath = upstream[5..];
            if (string.IsNullOrEmpty(sockPath) || sockPath.Contains("..", StringComparison.Ordinal) || !UnixSocketPathRegex().IsMatch(sockPath))
            {
                error = "Некорректный путь UNIX-сокета в upstream.";
                return false;
            }
            return true;
        }

        var match = HostPortRegex().Match(upstream);
        if (!match.Success ||
            !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
            port < 1 || port > 65535)
        {
            error = "Некорректный upstream Kestrel (ожидается host:port с портом 1-65535 или unix:/path).";
            return false;
        }

        return true;
    }

    public static bool TryValidateAllowIpOrCidr(string? entry, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(entry))
        {
            error = "IP-адрес/подсеть не может быть пустым.";
            return false;
        }

        if (entry.Any(char.IsWhiteSpace) || HasForbiddenNginxChars(entry))
        {
            error = "Запись IP/CIDR содержит недопустимые символы или пробелы.";
            return false;
        }

        if (entry.Equals("all", StringComparison.OrdinalIgnoreCase))
            return true;

        if (entry.StartsWith("unix:", StringComparison.OrdinalIgnoreCase))
        {
            string sock = entry[5..];
            if (sock.Length == 0 || (!sock.Contains("..", StringComparison.Ordinal) && UnixSocketPathRegex().IsMatch(sock)))
                return true;

            error = "Некорректный путь unix: для директивы allow в Nginx.";
            return false;
        }

        if (entry.Contains('/'))
        {
            var parts = entry.Split('/');
            if (parts.Length == 2 &&
                IPAddress.TryParse(parts[0], out var netIp) &&
                int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int prefix))
            {
                int maxPrefix = netIp.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
                if (prefix >= 0 && prefix <= maxPrefix)
                    return true;
            }

            error = $"Некорректная CIDR-подсеть: '{entry}'.";
            return false;
        }

        if (IPAddress.TryParse(entry, out _))
            return true;

        error = $"Некорректный IP-адрес для директивы allow: '{entry}'.";
        return false;
    }

    public static bool TryValidateApiAllowedHostEntry(string? entry, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(entry))
        {
            error = "Запись не может быть пустой.";
            return false;
        }

        if (entry.Any(char.IsWhiteSpace) || HasForbiddenNginxChars(entry) || entry.Contains(','))
        {
            error = "Запись содержит недопустимые символы (пробелы, ';', ',', '{', '}', кавычки или спецсимволы).";
            return false;
        }

        if (TryValidateAllowIpOrCidr(entry, out _) || TryValidateDomainName(entry, out _))
            return true;

        error = $"Некорректный IP, CIDR-подсеть или имя хоста: '{entry}'.";
        return false;
    }

    public static bool TryValidateNginxFilePath(string? filePath, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            error = "Путь к файлу SSL не может быть пустым.";
            return false;
        }

        if (!string.Equals(filePath, filePath.Trim(), StringComparison.Ordinal) || HasForbiddenNginxChars(filePath))
        {
            error = "Путь к файлу SSL содержит недопустимые символы (';', '{', '}', кавычки, переводы строк или спецсимволы).";
            return false;
        }

        if (filePath.EndsWith('\\') || filePath.EndsWith('/'))
        {
            error = "Путь к файлу SSL должен указывать на файл, а не оканчиваться на '/' или '\\'.";
            return false;
        }

        foreach (char c in filePath)
        {
            if (!(char.IsLetterOrDigit(c) || c is '/' or '\\' or ':' or '.' or '_' or '-' or ' '))
            {
                error = $"Путь к файлу SSL содержит недопустимый символ '{c}'.";
                return false;
            }
        }

        return true;
    }

    public static string GenerateNginxConfigText(
        string domainName,
        int listenPort,
        bool enableSsl,
        string? sslCertPath,
        string? sslKeyPath,
        string upstreamTarget,
        List<string> allowedApiIps)
    {
        if (!TryValidateDomainName(domainName, out string domainError))
            throw new ArgumentException(domainError, nameof(domainName));
        if (listenPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(listenPort), "Порт Nginx должен быть в диапазоне 1-65535.");
        if (!TryValidateUpstreamTarget(upstreamTarget, out string upstreamError))
            throw new ArgumentException(upstreamError, nameof(upstreamTarget));

        foreach (var ip in allowedApiIps)
        {
            if (!TryValidateAllowIpOrCidr(ip, out string ipError))
                throw new ArgumentException(ipError, nameof(allowedApiIps));
        }

        string effectiveCertPath = (string.IsNullOrWhiteSpace(sslCertPath) ? "/etc/ssl/certs/verifier.crt" : sslCertPath).Replace('\\', '/');
        string effectiveKeyPath = (string.IsNullOrWhiteSpace(sslKeyPath) ? "/etc/ssl/private/verifier.key" : sslKeyPath).Replace('\\', '/');
        if (enableSsl)
        {
            if (!TryValidateNginxFilePath(effectiveCertPath, out string certError))
                throw new ArgumentException(certError, nameof(sslCertPath));
            if (!TryValidateNginxFilePath(effectiveKeyPath, out string keyError))
                throw new ArgumentException(keyError, nameof(sslKeyPath));
        }

        var sb = new StringBuilder();
        sb.AppendLine("# ==============================================================================");
        sb.AppendLine("# DocumentControlVerifier — конфигурация Nginx");
        sb.AppendLine($"# Сгенерировано: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("# ПАСПОРТ БЕЗОПАСНОСТИ:");
        sb.AppendLine("#  - Kestrel изолирован: внешние клиенты взаимодействуют ТОЛЬКО через Nginx");
        sb.AppendLine("#  - Защита от L7 DoS / Brute-Force: rate limiting 30 r/s с буфером 50");
        sb.AppendLine("#  - Защита заголовков: скрытие версии, запрет iframe, nosniff");
        sb.AppendLine("#  - Изоляция Sync API: доступ к /api/v1/ разрешен только авторизованным IP");
        sb.AppendLine("# ==============================================================================");
        sb.AppendLine();
        sb.AppendLine("limit_req_zone $binary_remote_addr zone=verifier_ip_limit:10m rate=30r/s;");
        sb.AppendLine("limit_req_status 429;");
        sb.AppendLine();
        sb.AppendLine("upstream dcs_verifier_backend {");
        sb.AppendLine($"    server {upstreamTarget} fail_timeout=0;");
        sb.AppendLine("    keepalive 32;");
        sb.AppendLine("}");
        sb.AppendLine();
        if (enableSsl)
        {
            sb.AppendLine("server {");
            sb.AppendLine("    listen 80;");
            sb.AppendLine($"    server_name {domainName};");
            sb.AppendLine("    server_tokens off;");
            sb.AppendLine("    return 301 https://$host$request_uri;");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("server {");
            sb.AppendLine($"    listen {listenPort} ssl;");
            sb.AppendLine($"    server_name {domainName};");
            sb.AppendLine();
            sb.AppendLine($"    ssl_certificate \"{effectiveCertPath}\";");
            sb.AppendLine($"    ssl_certificate_key \"{effectiveKeyPath}\";");
            sb.AppendLine("    ssl_protocols TLSv1.2 TLSv1.3;");
            sb.AppendLine("    ssl_ciphers ECDHE-ECDSA-AES256-GCM-SHA384:ECDHE-RSA-AES256-GCM-SHA384:ECDHE-ECDSA-CHACHA20-POLY1305:ECDHE-RSA-CHACHA20-POLY1305:ECDHE-ECDSA-AES128-GCM-SHA256:ECDHE-RSA-AES128-GCM-SHA256;");
            sb.AppendLine("    ssl_prefer_server_ciphers on;");
            sb.AppendLine("    ssl_session_cache shared:SSL:10m;");
            sb.AppendLine("    ssl_session_timeout 1d;");
        }
        else
        {
            sb.AppendLine("server {");
            sb.AppendLine($"    listen {listenPort};");
            sb.AppendLine($"    server_name {domainName};");
        }

        sb.AppendLine();
        sb.AppendLine("    server_tokens off;");
        sb.AppendLine("    client_max_body_size 10M;");
        sb.AppendLine("    client_header_timeout 5s;");
        sb.AppendLine("    client_body_timeout 10s;");
        sb.AppendLine("    send_timeout 10s;");
        sb.AppendLine();
        sb.AppendLine("    # Защитные HTTP-заголовки");
        sb.AppendLine("    add_header X-Frame-Options \"DENY\" always;");
        sb.AppendLine("    add_header X-Content-Type-Options \"nosniff\" always;");
        sb.AppendLine("    add_header Referrer-Policy \"no-referrer\" always;");
        sb.AppendLine("    add_header X-XSS-Protection \"0\" always;");
        sb.AppendLine();
        sb.AppendLine("    # ─── Публичный интерфейс (Верификация чертежей по QR) ───");
        sb.AppendLine("    location / {");
        sb.AppendLine("        limit_req zone=verifier_ip_limit burst=50 nodelay;");
        sb.AppendLine();
        sb.AppendLine("        proxy_pass http://dcs_verifier_backend;");
        sb.AppendLine("        proxy_http_version 1.1;");
        sb.AppendLine("        proxy_set_header Host $http_host;");
        sb.AppendLine("        proxy_set_header X-Real-IP $remote_addr;");
        sb.AppendLine("        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;");
        sb.AppendLine("        proxy_set_header X-Forwarded-Proto $scheme;");
        sb.AppendLine("        proxy_set_header Connection \"\";");
        sb.AppendLine();
        sb.AppendLine("        proxy_connect_timeout 5s;");
        sb.AppendLine("        proxy_send_timeout 10s;");
        sb.AppendLine("        proxy_read_timeout 10s;");
        sb.AppendLine("        proxy_buffering on;");
        sb.AppendLine("        proxy_buffer_size 8k;");
        sb.AppendLine("        proxy_buffers 8 8k;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    # ─── Изолированный периметр Sync & Health API (Мастер -> Верификатор) ───");
        sb.AppendLine("    location ~* ^/api/v1/ {");
        sb.AppendLine("        # IP-фильтрация на уровне Nginx (Defense-in-Depth)");

        if (allowedApiIps.Count > 0)
        {
            foreach (var ip in allowedApiIps)
            {
                sb.AppendLine($"        allow {ip};");
            }
        }
        else
        {
            sb.AppendLine("        allow 127.0.0.1;");
        }

        sb.AppendLine("        deny all;");
        sb.AppendLine();
        sb.AppendLine("        error_page 403 401 405 =404 /api_stealth_404;");
        sb.AppendLine();
        sb.AppendLine("        proxy_pass http://dcs_verifier_backend;");
        sb.AppendLine("        proxy_http_version 1.1;");
        sb.AppendLine("        proxy_set_header Host $http_host;");
        sb.AppendLine("        proxy_set_header X-Real-IP $remote_addr;");
        sb.AppendLine("        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;");
        sb.AppendLine("        proxy_set_header X-Forwarded-Proto $scheme;");
        sb.AppendLine("        proxy_set_header Connection \"\";");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    location = /api_stealth_404 {");
        sb.AppendLine("        internal;");
        sb.AppendLine("        return 404;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    # ─── Кэширование статических ресурсов ───");
        sb.AppendLine("    location /css/ {");
        sb.AppendLine("        proxy_pass http://dcs_verifier_backend;");
        sb.AppendLine("        proxy_http_version 1.1;");
        sb.AppendLine("        proxy_set_header Host $http_host;");
        sb.AppendLine("        expires 1d;");
        sb.AppendLine("        add_header Cache-Control \"public, no-transform\";");
        sb.AppendLine("    }");
        sb.AppendLine("}");

        return sb.ToString();
    }

    private static void PreviewNginxConfig(string path, string repoRoot)
    {
        var (upstream, ips) = GetNginxParamsFromConfig(path);
        var cfg = GetNginxConfigSettings(path, repoRoot);

        try
        {
            string conf = GenerateNginxConfigText(
                domainName: cfg.DomainName,
                listenPort: cfg.ListenPort,
                enableSsl: cfg.EnableSsl,
                sslCertPath: cfg.SslCertPath,
                sslKeyPath: cfg.SslKeyPath,
                upstreamTarget: upstream,
                allowedApiIps: ips);

            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine($"\n─── Предварительный просмотр Nginx конфигурации (домен: {cfg.DomainName}, порт: {cfg.ListenPort}) ───");
            Console.ResetColor();
            Console.WriteLine(conf);
        }
        catch (ArgumentException ex)
        {
            ConsoleUiHelper.PrintError($"Ошибка валидации параметров Nginx: {ex.Message}");
        }
    }

    private static void ExportNginxConfig(string path, string repoRoot)
    {
        var (upstream, ips) = GetNginxParamsFromConfig(path);
        var cfg = GetNginxConfigSettings(path, repoRoot);

        Console.Write($"\nВведите доменное имя узла [текущее: {cfg.DomainName}]: ");
        var domain = Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(domain)) domain = cfg.DomainName;
        if (!TryValidateDomainName(domain, out string domainError))
        {
            ConsoleUiHelper.PrintError(domainError);
            return;
        }

        string defaultSslPrompt = cfg.EnableSsl ? "y" : "n";
        Console.Write($"Включить SSL/TLS (HTTPS)? (y/n) [{defaultSslPrompt}]: ");
        var sslChoice = Console.ReadLine()?.Trim().ToLowerInvariant();
        bool enableSsl = string.IsNullOrEmpty(sslChoice)
            ? cfg.EnableSsl
            : (sslChoice == "y" || sslChoice == "д" || sslChoice == "yes");

        int defaultPort = enableSsl != cfg.EnableSsl ? (enableSsl ? 443 : 80) : cfg.ListenPort;
        Console.Write($"Введите порт прослушивания Nginx (listen) [текущий: {defaultPort}]: ");
        var portStr = Console.ReadLine()?.Trim();
        int port = int.TryParse(portStr, out int parsedPort) && parsedPort > 0 && parsedPort <= 65535
            ? parsedPort
            : defaultPort;

        CheckAndWarnPortConflict(port);

        string? certPath = cfg.SslCertPath;
        string? keyPath = cfg.SslKeyPath;

        if (enableSsl)
        {
            Console.Write($"Путь к SSL сертификату (.crt) [{certPath}]: ");
            var certIn = Console.ReadLine()?.Trim();
            if (!string.IsNullOrWhiteSpace(certIn)) certPath = certIn;
            if (!TryValidateNginxFilePath(certPath, out string certError))
            {
                ConsoleUiHelper.PrintError(certError);
                return;
            }

            Console.Write($"Путь к закрытому ключу SSL (.key) [{keyPath}]: ");
            var keyIn = Console.ReadLine()?.Trim();
            if (!string.IsNullOrWhiteSpace(keyIn)) keyPath = keyIn;
            if (!TryValidateNginxFilePath(keyPath, out string keyError))
            {
                ConsoleUiHelper.PrintError(keyError);
                return;
            }
        }

        Console.Write($"\nУкажите путь для сохранения файла [по умолчанию: {cfg.ExportPath}]: ");
        var exportPath = Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(exportPath)) exportPath = cfg.ExportPath;

        string confText;
        try
        {
            confText = GenerateNginxConfigText(domain, port, enableSsl, certPath, keyPath, upstream, ips);
        }
        catch (ArgumentException ex)
        {
            ConsoleUiHelper.PrintError($"Ошибка валидации конфигурации Nginx: {ex.Message}");
            return;
        }

        SaveNginxConfigSettings(path, domain, port, enableSsl, certPath, keyPath, exportPath);

        try
        {
            string? dir = Path.GetDirectoryName(exportPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(exportPath, confText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            ConsoleUiHelper.PrintSuccess($"Настройки сохранены в appsettings.json, а конфигурация Nginx записана в: {exportPath}");
            string nginxIncludePath = Path.GetFullPath(exportPath).Replace('\\', '/');
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("\n  Для подключения в основной nginx.conf (внутри блока http { ... }) добавьте строку");
            Console.WriteLine("  (ВАЖНО: в Nginx на Windows используйте только прямые слэши '/'):");
            Console.ForegroundColor = ConsoleColor.White;
            Console.WriteLine($"  include \"{nginxIncludePath}\";");
            Console.ResetColor();
        }
        catch (Exception ex)
        {
            ConsoleUiHelper.PrintError($"Ошибка сохранения конфигурации: {ex.Message}");
        }
    }

    private static void ConfigureNginxDomainAndPort(string path, string repoRoot)
    {
        var cfg = GetNginxConfigSettings(path, repoRoot);
        var (upstream, ips) = GetNginxParamsFromConfig(path);

        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── Настройка доменного имени (server_name) и порта прослушивания Nginx (listen) ───");
        Console.ResetColor();
        Console.WriteLine($"  Текущий домен (server_name) : {cfg.DomainName}");
        Console.WriteLine($"  Текущий порт Nginx (listen) : {cfg.ListenPort}");
        Console.WriteLine("  Примечание: Для локального тестирования можно задать 'verify.company.local' или 'localhost'.");
        Console.WriteLine("  Если порт 80 на этом ПК уже занят Веб-панелью ЦУ (DocumentControl.Web),");
        Console.WriteLine("  задайте для Nginx свободный порт (например, 8080) или перенесите ЦУ на другой порт.");
        Console.WriteLine();

        Console.Write($"Введите доменное имя узла [текущее: {cfg.DomainName}]: ");
        var domainInput = Console.ReadLine()?.Trim();
        string newDomain = string.IsNullOrWhiteSpace(domainInput) ? cfg.DomainName : domainInput;
        if (!TryValidateDomainName(newDomain, out string domainError))
        {
            ConsoleUiHelper.PrintError(domainError);
            return;
        }

        Console.Write($"Введите порт прослушивания Nginx (1-65535) [текущий: {cfg.ListenPort}]: ");
        var portInput = Console.ReadLine()?.Trim();
        int newPort = cfg.ListenPort;
        if (!string.IsNullOrWhiteSpace(portInput))
        {
            if (!int.TryParse(portInput, out newPort) || newPort < 1 || newPort > 65535)
            {
                ConsoleUiHelper.PrintError("Некорректный номер порта (допустимо: 1-65535).");
                return;
            }
        }

        CheckAndWarnPortConflict(newPort);

        string confText;
        try
        {
            confText = GenerateNginxConfigText(newDomain, newPort, cfg.EnableSsl, cfg.SslCertPath, cfg.SslKeyPath, upstream, ips);
        }
        catch (ArgumentException ex)
        {
            ConsoleUiHelper.PrintError($"Ошибка валидации конфигурации Nginx: {ex.Message}");
            return;
        }

        SaveNginxConfigSettings(path, newDomain, newPort, cfg.EnableSsl, cfg.SslCertPath, cfg.SslKeyPath, cfg.ExportPath);
        ConsoleUiHelper.PrintSuccess($"Настройки Nginx сохранены в appsettings.json: домен='{newDomain}', порт={newPort}.");

        try
        {
            string? dir = Path.GetDirectoryName(cfg.ExportPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(cfg.ExportPath, confText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            ConsoleUiHelper.PrintSuccess($"Файл конфигурации Nginx автоматически обновлен: {cfg.ExportPath}");
            Console.WriteLine("  Используйте пункт 7 ('Перезагрузить Nginx'), чтобы применить изменения на лету.");
        }
        catch (Exception ex)
        {
            ConsoleUiHelper.PrintError($"Не удалось автоматически обновить файл {cfg.ExportPath}: {ex.Message}");
        }
    }

    private static void ConfigureNginxIpWhitelist(string path)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── Настройка белого списка IP в Nginx для Sync API (/api/v1/) ───");
        Console.ResetColor();
        Console.WriteLine("Разрешает доступ к api-эндпоинтам ТОЛЬКО серверам DCS Master.");
        Console.WriteLine("Все остальные входящие подключения получат скрытый ответ HTTP 404 Not Found (Stealth-режим) от Nginx.");
        Console.WriteLine();

        string current = ConsoleUiHelper.TryReadConfig(path)?["Sync"]?["ApiAllowedHosts"]?.ToString() ?? "127.0.0.1;localhost";

        Console.WriteLine($"  Текущие разрешенные IP в appsettings.json: {current}");
        Console.Write("Введите IP-адрес или подсеть для добавления (напр. 192.0.2.10 или 192.0.2.0/24): ");
        var newIp = Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(newIp)) return;

        if (!TryValidateApiAllowedHostEntry(newIp, out string ipError))
        {
            ConsoleUiHelper.PrintError(ipError);
            return;
        }

        ConsoleUiHelper.UpdateConfig(path, doc =>
        {
            string existing = doc?["Sync"]?["ApiAllowedHosts"]?.ToString() ?? "127.0.0.1";
            var list = existing.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (!list.Contains(newIp, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(newIp);
                ConsoleUiHelper.EnsureSection(doc, "Sync")["ApiAllowedHosts"] = string.Join(";", list);
            }
        });

        ConsoleUiHelper.PrintSuccess($"IP '{newIp}' добавлен в белый список API. Следует перегенерировать конфиг и перезагрузить Nginx.");
    }

    private static void ConfigureNginxSsl(string path, string repoRoot)
    {
        var cfg = GetNginxConfigSettings(path, repoRoot);

        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── Настройка SSL/TLS терминации в Nginx ───");
        Console.ResetColor();
        Console.WriteLine("Для развертывания рекомендуется Let's Encrypt / Certbot:");
        Console.WriteLine("  Linux  : certbot --nginx -d verify.company.ru");
        Console.WriteLine("  Windows: win-acme (WACS) или самоподписанный PFX/CRT.");
        Console.WriteLine();
        Console.WriteLine($"  Текущий режим SSL : {(cfg.EnableSsl ? "Включен (HTTPS)" : "Выключен (HTTP)")}");
        Console.WriteLine($"  Путь к сертификату: {cfg.SslCertPath}");
        Console.WriteLine($"  Путь к ключу      : {cfg.SslKeyPath}");
        Console.WriteLine();

        Console.Write($"Включить SSL/TLS? (y/n) [{(cfg.EnableSsl ? "y" : "n")}]: ");
        var sslChoice = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(sslChoice)) return;

        bool enableSsl = sslChoice == "y" || sslChoice == "д" || sslChoice == "yes";
        string certPath = cfg.SslCertPath;
        string keyPath = cfg.SslKeyPath;
        int port = cfg.ListenPort;

        if (enableSsl)
        {
            if (port == 80) port = 443;
            Console.Write($"Путь к SSL сертификату (.crt) [{certPath}]: ");
            var cIn = Console.ReadLine()?.Trim();
            if (!string.IsNullOrWhiteSpace(cIn)) certPath = cIn;
            if (!TryValidateNginxFilePath(certPath, out string certError))
            {
                ConsoleUiHelper.PrintError(certError);
                return;
            }

            Console.Write($"Путь к закрытому ключу SSL (.key) [{keyPath}]: ");
            var kIn = Console.ReadLine()?.Trim();
            if (!string.IsNullOrWhiteSpace(kIn)) keyPath = kIn;
            if (!TryValidateNginxFilePath(keyPath, out string keyError))
            {
                ConsoleUiHelper.PrintError(keyError);
                return;
            }
        }
        else if (port == 443)
        {
            port = 80;
        }

        SaveNginxConfigSettings(path, cfg.DomainName, port, enableSsl, certPath, keyPath, cfg.ExportPath);
        ConsoleUiHelper.PrintSuccess($"Настройки SSL сохранены (SSL={(enableSsl ? "ON" : "OFF")}, порт={port}).");
    }

    public static void TestNginxSyntax(string? nginxCli)
    {
        if (string.IsNullOrEmpty(nginxCli))
        {
            ConsoleUiHelper.PrintError("Утилита nginx не найдена в системе. Установите Nginx или добавьте его в системный PATH.");
            return;
        }

        string defaultMainConf = GetDefaultMainNginxConfigPath(nginxCli);
        Console.Write($"Укажите путь к основному nginx.conf [по умолчанию: {defaultMainConf}]: ");
        var input = Console.ReadLine()?.Trim();
        string confPath = !string.IsNullOrWhiteSpace(input) ? input : defaultMainConf;

        if (!File.Exists(confPath))
        {
            ConsoleUiHelper.PrintError($"Файл конфигурации не найден: {confPath}.");
            return;
        }

        var (exitCode, stdout, stderr, errorMsg) = RunNginxTestCommand(nginxCli, confPath);
        if (errorMsg != null)
        {
            ConsoleUiHelper.PrintError($"Ошибка запуска проверки Nginx: {errorMsg}");
            return;
        }

        if (!string.IsNullOrWhiteSpace(stdout))
            Console.WriteLine(stdout);
        if (!string.IsNullOrWhiteSpace(stderr))
            Console.WriteLine(stderr);

        if (exitCode == 0)
            ConsoleUiHelper.PrintSuccess("Синтаксис Nginx конфигурации успешно проверен (тест пройден)!");
        else
            ConsoleUiHelper.PrintError($"Обнаружены ошибки синтаксиса (код возврата {exitCode}).");
    }

    public static (int ExitCode, string Stdout, string Stderr, string? Error) RunNginxTestCommand(string nginxCli, string? confPath)
    {
        try
        {
            string? nginxDir = Path.GetDirectoryName(nginxCli);
            var psi = new ProcessStartInfo(nginxCli)
            {
                WorkingDirectory = nginxDir ?? Directory.GetCurrentDirectory(),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            psi.ArgumentList.Add("-t");
            if (!string.IsNullOrWhiteSpace(confPath))
            {
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(confPath);
            }
            if (!string.IsNullOrEmpty(nginxDir) && OperatingSystem.IsWindows())
            {
                psi.ArgumentList.Add("-p");
                psi.ArgumentList.Add(nginxDir);
            }

            // Переменная окружения NGINX зарезервирована самим Nginx для передачи дескрипторов сокетов при hot-upgrade
            psi.Environment.Remove("NGINX");

            using var proc = Process.Start(psi);
            if (proc == null)
                return (-1, string.Empty, string.Empty, "Не удалось запустить процесс nginx.");

            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            return (proc.ExitCode, stdout, stderr, null);
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, string.Empty, ex.Message);
        }
    }

    public static string GetDefaultMainNginxConfigPath(string nginxCli)
    {
        string? nginxDir = Path.GetDirectoryName(nginxCli);
        return OperatingSystem.IsWindows() && !string.IsNullOrEmpty(nginxDir)
            ? Path.Combine(nginxDir, "conf", "nginx.conf")
            : "/etc/nginx/nginx.conf";
    }

    private static void ReloadNginx(string? nginxCli)
    {
        if (string.IsNullOrEmpty(nginxCli))
        {
            ConsoleUiHelper.PrintError("Утилита nginx не найдена в системе.");
            return;
        }

        try
        {
            string? nginxDir = Path.GetDirectoryName(nginxCli);
            var psi = new ProcessStartInfo(nginxCli)
            {
                WorkingDirectory = nginxDir ?? Directory.GetCurrentDirectory(),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            if (!string.IsNullOrEmpty(nginxDir) && OperatingSystem.IsWindows())
            {
                psi.ArgumentList.Add("-p");
                psi.ArgumentList.Add(nginxDir);
            }
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add("reload");

            psi.Environment.Remove("NGINX");

            using var proc = Process.Start(psi);
            if (proc != null)
            {
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                if (!string.IsNullOrWhiteSpace(stderr))
                    Console.WriteLine(stderr);

                if (proc.ExitCode == 0)
                    ConsoleUiHelper.PrintSuccess("Команда reload успешно отправлена в Nginx.");
                else
                    ConsoleUiHelper.PrintError("Не удалось отправить сигнал перезагрузки. Убедитесь, что Nginx запущен.");
            }
        }
        catch (Exception ex)
        {
            ConsoleUiHelper.PrintError($"Ошибка: {ex.Message}");
        }
    }

    public static (string upstream, List<string> ips) GetNginxParamsFromConfig(string path)
    {
        string upstream = "127.0.0.1:5100";
        var ips = new List<string> { "127.0.0.1" };

        var doc = ConsoleUiHelper.TryReadConfig(path);
        if (doc != null)
        {
            string mode = doc["Hosting"]?["Mode"]?.ToString() ?? "Http";
            if (mode.Equals("UnixSocket", StringComparison.OrdinalIgnoreCase))
            {
                string sock = doc["Hosting"]?["UnixSocket"]?["Path"]?.ToString() ?? "/run/dcs-verifier/dcs-verifier.sock";
                upstream = $"unix:{sock}";
            }
            else
            {
                string ip = doc["Hosting"]?["Http"]?["Ip"]?.ToString() ?? "127.0.0.1";
                string port = doc["Hosting"]?["Http"]?["Port"]?.ToString() ?? "5100";
                upstream = $"{ip}:{port}";
            }

            string rawIps = doc["Sync"]?["ApiAllowedHosts"]?.ToString() ?? "127.0.0.1;localhost";
            var parts = rawIps.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var p in parts)
            {
                if (TryValidateAllowIpOrCidr(p, out _) && !ips.Contains(p, StringComparer.OrdinalIgnoreCase))
                    ips.Add(p);
            }
        }

        return (upstream, ips);
    }

    public static (string DomainName, int ListenPort, bool EnableSsl, string SslCertPath, string SslKeyPath, string ExportPath) GetNginxConfigSettings(string path, string repoRoot)
    {
        string domain = "verify.company.local";
        int port = 80;
        bool enableSsl = false;
        string certPath = "/etc/ssl/certs/verifier.crt";
        string keyPath = "/etc/ssl/private/verifier.key";
        string exportPath = (OperatingSystem.IsLinux() && string.IsNullOrEmpty(ServiceDeploymentModule.FindRepoRoot(repoRoot)))
            ? (Directory.Exists("/etc/nginx/sites-available")
                ? "/etc/nginx/sites-available/dcs-verifier.conf"
                : "/etc/nginx/conf.d/dcs-verifier.conf")
            : Path.Combine(repoRoot, "deploy", "nginx", "dcs-verifier.conf");

        var doc = ConsoleUiHelper.TryReadConfig(path);
        var nginx = doc?["Nginx"];
        if (nginx != null)
        {
            string? d = nginx["DomainName"]?.ToString();
            if (!string.IsNullOrWhiteSpace(d)) domain = d;

            if (int.TryParse(nginx["ListenPort"]?.ToString(), out int p) && p > 0 && p <= 65535)
                port = p;

            if (bool.TryParse(nginx["EnableSsl"]?.ToString(), out bool ssl))
                enableSsl = ssl;

            string? c = nginx["SslCertPath"]?.ToString();
            if (!string.IsNullOrWhiteSpace(c)) certPath = c;

            string? k = nginx["SslKeyPath"]?.ToString();
            if (!string.IsNullOrWhiteSpace(k)) keyPath = k;

            string? e = nginx["ExportPath"]?.ToString();
            if (!string.IsNullOrWhiteSpace(e)) exportPath = e;
        }

        return (domain, port, enableSsl, certPath, keyPath, exportPath);
    }

    public static void SaveNginxConfigSettings(
        string path,
        string domainName,
        int listenPort,
        bool enableSsl,
        string? sslCertPath,
        string? sslKeyPath,
        string? exportPath)
    {
        ConsoleUiHelper.UpdateConfig(path, doc =>
        {
            var nginx = ConsoleUiHelper.EnsureSection(doc, "Nginx");
            nginx["DomainName"] = domainName;
            nginx["ListenPort"] = listenPort;
            nginx["EnableSsl"] = enableSsl;
            if (!string.IsNullOrWhiteSpace(sslCertPath))
                nginx["SslCertPath"] = sslCertPath;
            if (!string.IsNullOrWhiteSpace(sslKeyPath))
                nginx["SslKeyPath"] = sslKeyPath;
            if (!string.IsNullOrWhiteSpace(exportPath))
                nginx["ExportPath"] = exportPath;

            // Если в корневом AllowedHosts задан конкретный список (не '*'), добавляем туда новый домен
            string currentAllowedHosts = doc["AllowedHosts"]?.ToString() ?? "*";
            if (!string.IsNullOrWhiteSpace(currentAllowedHosts) && currentAllowedHosts != "*")
            {
                var hostList = currentAllowedHosts
                    .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();
                if (!hostList.Contains(domainName, StringComparer.OrdinalIgnoreCase) && !hostList.Contains("*"))
                {
                    hostList.Add(domainName);
                    doc["AllowedHosts"] = string.Join(";", hostList);
                }
            }
        });
    }

    public static string? FindNginxExecutable()
    {
        string exeName = OperatingSystem.IsWindows() ? "nginx.exe" : "nginx";

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            var dirs = pathEnv.Split(Path.PathSeparator);
            foreach (var dir in dirs)
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), exeName);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var nginxEnv = Environment.GetEnvironmentVariable("NGINX")?.Trim('"', '\'');
            if (!string.IsNullOrEmpty(nginxEnv) && File.Exists(nginxEnv))
                return nginxEnv;

            string[] candidates =
            [
                @"C:\nginx\nginx.exe",
                @"C:\tools\nginx\nginx.exe",
                @"C:\Program Files\nginx\nginx.exe"
            ];
            foreach (var c in candidates)
            {
                if (File.Exists(c)) return c;
            }

            try
            {
                string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                if (Directory.Exists(downloads))
                {
                    var found = Directory.EnumerateFiles(downloads, "nginx.exe", SearchOption.AllDirectories).FirstOrDefault();
                    if (!string.IsNullOrEmpty(found)) return found;
                }
            }
            catch { }
        }
        else
        {
            string[] candidates =
            [
                "/usr/sbin/nginx",
                "/usr/bin/nginx",
                "/usr/local/bin/nginx"
            ];
            foreach (var c in candidates)
            {
                if (File.Exists(c)) return c;
            }
        }

        return null;
    }

    public static (bool IsInUse, List<string> Endpoints, List<string> ProcessDescriptions) InspectPortUsage(int port)
    {
        var endpoints = new List<string>();
        var processes = new List<string>();
        try
        {
            var activeListeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
            foreach (var ep in activeListeners.Where(e => e.Port == port))
            {
                string epStr = $"{ep.Address}:{ep.Port}";
                if (!endpoints.Contains(epStr))
                    endpoints.Add(epStr);
            }

            if (endpoints.Count > 0 && OperatingSystem.IsWindows())
            {
                try
                {
                    var psi = new ProcessStartInfo("netstat")
                    {
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    psi.ArgumentList.Add("-ano");
                    psi.ArgumentList.Add("-p");
                    psi.ArgumentList.Add("tcp");

                    using var proc = Process.Start(psi);
                    if (proc != null)
                    {
                        string output = proc.StandardOutput.ReadToEnd();
                        proc.WaitForExit(1500);
                        var pids = new HashSet<int>();
                        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (!line.Contains("LISTENING", StringComparison.OrdinalIgnoreCase)) continue;
                            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length >= 5 && parts[1].EndsWith($":{port}", StringComparison.Ordinal))
                            {
                                if (int.TryParse(parts[^1], out int pid) && pid > 0)
                                    pids.Add(pid);
                            }
                        }

                        foreach (int pid in pids)
                        {
                            try
                            {
                                using var p = Process.GetProcessById(pid);
                                processes.Add($"{p.ProcessName} (PID {pid})");
                            }
                            catch
                            {
                                processes.Add($"PID {pid}");
                            }
                        }
                    }
                }
                catch { }
            }
        }
        catch { }

        return (endpoints.Count > 0, endpoints, processes);
    }

    private static void CheckAndWarnPortConflict(int port)
    {
        var (inUse, endpoints, owners) = InspectPortUsage(port);
        if (!inUse) return;

        bool onlyNginx = owners.Count > 0 && owners.All(o => o.Contains("nginx", StringComparison.OrdinalIgnoreCase));
        if (onlyNginx)
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($"\n  [i] Порт {port} сейчас прослушивается запущенным процессом Nginx ({string.Join(", ", owners)}).");
            Console.ResetColor();
            return;
        }

        string ownersText = owners.Count > 0 ? $" Процессы: {string.Join(", ", owners)}." : "";
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"\n  ⚠️  [ПРЕДУПРЕЖДЕНИЕ О КОНФЛИКТЕ ПОРТА {port}]");
        Console.WriteLine($"      На порту {port} уже слушает другой сервис ({string.Join(", ", endpoints)}).{ownersText}");
        Console.WriteLine($"      Если на этом порту запущена Веб-панель ЦУ (127.0.0.1:{port}), ОС Windows будет отдавать");
        Console.WriteLine($"      весь локальный трафик (localhost:{port}) в ЦУ в обход Nginx (0.0.0.0:{port}), либо Nginx");
        Console.WriteLine($"      не сможет занять порт при запуске (bind failed).");
        Console.ResetColor();
    }
}
