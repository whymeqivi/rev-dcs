using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace DocumentControl.Configurator.Modules;

/// <summary>
/// Модуль генерации и защиты TLS/HTTPS-сертификатов веб-панели ЦУ без привязки к DPAPI (L-5, M-11).
/// </summary>
internal static class TlsCertificateModule
{
    public static void GenerateSelfSignedKestrelCert(string webPath, string repoRoot)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── Генерация криптостойкого TLS/SSL-сертификата для веб-панели (Kestrel) ───");
        Console.ResetColor();

        var activeIps = DiagnosticsModule.GetActiveIpAddresses();
        string currentHost = activeIps.Count > 0 ? activeIps[0].Ip : "localhost";
        int currentPort = 5001;

        try
        {
            if (File.Exists(webPath))
            {
                var doc = JsonNode.Parse(File.ReadAllText(webPath));
                string uStr = doc?["Urls"]?.ToString() ?? "";
                var firstUrl = uStr.Split(';', ',').FirstOrDefault();
                if (Uri.TryCreate(firstUrl?.Replace("://*:", "://0.0.0.0:"), UriKind.Absolute, out var uri))
                {
                    if (uri.Host != "*" && uri.Host != "0.0.0.0")
                        currentHost = uri.Host;
                    if (uri.Port > 0)
                        currentPort = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? uri.Port : (uri.Port == 80 ? 443 : uri.Port);
                }
            }
        }
        catch { }

        Console.WriteLine("Выберите криптографический алгоритм ключа сертификата:");
        Console.WriteLine("  1. ECDSA P-256 (256 бит, NIST secp256r1 + SHA-256, TLS 1.3 AES-256-GCM) [По умолчанию — современный стандарт 256 бит]");
        Console.WriteLine("  2. ECDSA P-384 (384 бит, NIST secp384r1 + SHA-384, повышенная стойкость 384 бит)");
        Console.WriteLine("  3. RSA-4096    (4096 бит + SHA-384, классическая криптостойкость >128 бит, макс. совместимость)");
        Console.Write("Ваш выбор [1-3, по умолчанию 1]: ");
        var algChoice = Console.ReadLine()?.Trim();

        Console.Write($"\nВведите основной домен или IP веб-панели (CN сертификата) [по умолчанию: {currentHost}]: ");
        var hostInput = Console.ReadLine()?.Trim();
        string primaryHost = string.IsNullOrWhiteSpace(hostInput) ? currentHost : hostInput
            .Replace("http://", "", StringComparison.OrdinalIgnoreCase)
            .Replace("https://", "", StringComparison.OrdinalIgnoreCase)
            .TrimEnd('/');

        Console.WriteLine("\nВыберите режим сетевой привязки HTTPS:");
        Console.WriteLine($"  1. Только выбранный адрес/интерфейс ({primaryHost}) — БЕЗ прослушивания лишнего localhost");
        Console.WriteLine("  2. Все сетевые интерфейсы (0.0.0.0 / *)");
        Console.WriteLine("  3. Только локальный компьютер (localhost / 127.0.0.1)");
        Console.Write("Ваш выбор [1-3, по умолчанию 1]: ");
        var bindMode = Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(bindMode)) bindMode = "1";

        Console.Write($"Введите порт HTTPS для веб-панели (1-65535) [по умолчанию: {currentPort}]: ");
        var portInput = Console.ReadLine()?.Trim();
        int httpsPort = int.TryParse(portInput, out var p) && p > 0 && p <= 65535 ? p : currentPort;

        Console.Write("Срок действия сертификата в годах [по умолчанию: 5]: ");
        var yearsInput = Console.ReadLine()?.Trim();
        int years = int.TryParse(yearsInput, out var y) && y > 0 && y <= 30 ? y : 5;

        try
        {
            // На Linux-сервере сертификат кладём в каталог данных службы (/var/lib/doccontrol/data/certs),
            // доступный пользователю doccontrol внутри песочницы systemd (ProtectHome=true, ProtectSystem=strict).
            bool linuxServiceLayout = OperatingSystem.IsLinux() && Directory.Exists("/var/lib/doccontrol");
            var certsDir = linuxServiceLayout
                ? "/var/lib/doccontrol/data/certs"
                : Path.Combine(repoRoot, "data", "certs");
            Directory.CreateDirectory(certsDir);
            if (linuxServiceLayout)
                ConsoleUiHelper.TryChownToServiceUser(certsDir);

            string pfxPath = Path.Combine(certsDir, "dcs_panel.pfx");
            string crtPath = Path.Combine(certsDir, "dcs_panel.crt");

            var sanBuilder = new SubjectAlternativeNameBuilder();
            var dnsList = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost", Environment.MachineName };
            if (IPAddress.TryParse(primaryHost, out var primaryIp))
            {
                sanBuilder.AddIpAddress(primaryIp);
            }
            else
            {
                dnsList.Add(primaryHost);
            }

            foreach (var dns in dnsList)
            {
                if (!IPAddress.TryParse(dns, out _))
                    sanBuilder.AddDnsName(dns);
            }

            sanBuilder.AddIpAddress(IPAddress.Loopback);
            sanBuilder.AddIpAddress(IPAddress.IPv6Loopback);

            foreach (var (_, ipStr) in activeIps)
            {
                if (IPAddress.TryParse(ipStr, out var ip) && !ip.Equals(primaryIp))
                    sanBuilder.AddIpAddress(ip);
            }

            var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
            var notAfter = notBefore.AddYears(years);
            string algDescription;
            X509Certificate2 cert;

            if (algChoice == "3")
            {
                algDescription = "RSA-4096 / SHA-384 (ключ 4096 бит, TLS AES-256-GCM)";
                using var rsa = RSA.Create(4096);
                var req = new CertificateRequest($"CN={primaryHost}", rsa, HashAlgorithmName.SHA384, RSASignaturePadding.Pkcs1);
                AddStandardTlsExtensions(req, sanBuilder, isEcdsa: false);
                cert = req.CreateSelfSigned(notBefore, notAfter);
            }
            else if (algChoice == "2")
            {
                algDescription = "ECDSA P-384 / SHA-384 (ключ 384 бит, TLS AES-256-GCM)";
                using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP384);
                var req = new CertificateRequest($"CN={primaryHost}", ecdsa, HashAlgorithmName.SHA384);
                AddStandardTlsExtensions(req, sanBuilder, isEcdsa: true);
                cert = req.CreateSelfSigned(notBefore, notAfter);
            }
            else
            {
                algDescription = "ECDSA P-256 / SHA-256 (ключ 256 бит, TLS AES-256-GCM)";
                using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var req = new CertificateRequest($"CN={primaryHost}", ecdsa, HashAlgorithmName.SHA256);
                AddStandardTlsExtensions(req, sanBuilder, isEcdsa: true);
                cert = req.CreateSelfSigned(notBefore, notAfter);
            }

            using (cert)
            {
                // 256-битный криптографический ключ защиты контейнера PKCS#12 (32 байта = 256 бит энтропии) без DPAPI
                string pfxPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                byte[] pfxBytes = cert.Export(X509ContentType.Pfx, pfxPassword);
                try
                {
                    ConsoleUiHelper.WriteSensitiveFile(pfxPath, pfxBytes);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(pfxBytes);
                }

                string crtPem = cert.ExportCertificatePem();
                File.WriteAllText(crtPath, crtPem, new UTF8Encoding(false));
                if (linuxServiceLayout)
                    ConsoleUiHelper.TryChownToServiceUser(crtPath);

                string newUrls;
                string newAllowedHosts;

                if (bindMode == "2")
                {
                    newUrls = $"https://*:{httpsPort}";
                    newAllowedHosts = "*";
                }
                else if (bindMode == "3" || primaryHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) || primaryHost == "127.0.0.1")
                {
                    newUrls = $"https://localhost:{httpsPort}";
                    newAllowedHosts = "localhost;127.0.0.1";
                }
                else
                {
                    if (IPAddress.TryParse(primaryHost, out _))
                    {
                        newUrls = $"https://{primaryHost}:{httpsPort}";
                        newAllowedHosts = primaryHost;
                    }
                    else
                    {
                        string bindTarget = activeIps.Count == 1 ? activeIps[0].Ip : primaryHost;
                        if (activeIps.Count > 1)
                        {
                            Console.WriteLine($"\nВыберите IP-интерфейс, на котором будет слушать домен '{primaryHost}':");
                            Console.WriteLine("  0. Все интерфейсы (0.0.0.0)");
                            for (int i = 0; i < activeIps.Count; i++)
                                Console.WriteLine($"  {i + 1}. {activeIps[i].Ip,-16} ({activeIps[i].AdapterName})");
                            Console.Write($"Ваш выбор [0-{activeIps.Count}, по умолчанию 1]: ");
                            var ipPick = Console.ReadLine()?.Trim();
                            int idx = string.IsNullOrWhiteSpace(ipPick) ? 1 : (int.TryParse(ipPick, out var parsedIdx) ? parsedIdx : 0);
                            bindTarget = (idx >= 1 && idx <= activeIps.Count) ? activeIps[idx - 1].Ip : "*";
                        }

                        newUrls = $"https://{bindTarget}:{httpsPort}";
                        newAllowedHosts = bindTarget == "*" ? primaryHost : $"{primaryHost};{bindTarget}";
                    }
                }

                string relPfxPath = linuxServiceLayout ? pfxPath : "data/certs/dcs_panel.pfx";

                ConsoleUiHelper.UpdateConfig(webPath, doc =>
                {
                    doc["Urls"] = newUrls;
                    doc["AllowedHosts"] = newAllowedHosts;

                    if (doc is JsonObject rootObj && rootObj["Kestrel"] is JsonObject kestrel)
                    {
                        kestrel.Remove("Certificates");
                        if (kestrel.Count == 0)
                            rootObj.Remove("Kestrel");
                    }

                    doc["Tls"] = new JsonObject
                    {
                        ["Enabled"] = true,
                        ["CertPath"] = relPfxPath,
                        ["CertPassword"] = pfxPassword,
                        ["KeyAlgorithm"] = algDescription
                    };
                }, protectFile: true);

                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("\n[OK] Криптостойкий TLS/SSL-сертификат успешно сгенерирован и подключен!");
                Console.ResetColor();
                Console.WriteLine($"  Алгоритм ключа : {algDescription}");
                Console.WriteLine("  Пароль PFX     : сгенерирован (256 бит) и сохранён в защищённый конфиг appsettings.json -> Tls:CertPassword (права 0600 / закрытый ACL)");
                Console.WriteLine($"  PFX контейнер  : {pfxPath}");
                Console.WriteLine($"  Публичный CRT  : {crtPath}");
                Console.WriteLine($"  URL веб-панели : {newUrls}");
                Console.WriteLine($"  AllowedHosts   : {newAllowedHosts}");

                Console.Write("\nУстановить сертификат в системное хранилище доверенных корневых ЦС на этом компьютере (чтобы браузер не выдавал предупреждение)? (y/n) [y]: ");
                var trustAns = Console.ReadLine()?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(trustAns) || trustAns == "y" || trustAns == "д" || trustAns == "yes")
                {
                    TryInstallCertToCurrentUserRoot(crtPath);
                }

                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine("\n─── Как добавить сертификат в доверенные на других клиентских ПК (Windows / Linux) ───");
                Console.ResetColor();
                Console.WriteLine($"  • Windows (CMD/PowerShell от Администратора): certutil -addstore -f \"ROOT\" \"{crtPath}\"");
                Console.WriteLine($"  • Linux (Ubuntu/Debian/Astra)               : sudo cp \"{crtPath.Replace('\\', '/')}\" /usr/local/share/ca-certificates/dcs_panel.crt && sudo update-ca-certificates");
                Console.WriteLine($"  • Linux (RHEL/Alma/ALT/RED OS)              : sudo cp \"{crtPath.Replace('\\', '/')}\" /etc/pki/ca-trust/source/anchors/dcs_panel.crt && sudo update-ca-trust");
                Console.WriteLine("\n[!] Перезапустите веб-панель для применения изменений.");
                ConsoleUiHelper.Pause();
            }
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[ОШИБКА] Не удалось сгенерировать сертификат: {ex.Message}");
            Console.ResetColor();
            ConsoleUiHelper.Pause();
        }
    }

    private static void AddStandardTlsExtensions(CertificateRequest req, SubjectAlternativeNameBuilder sanBuilder, bool isEcdsa)
    {
        req.CertificateExtensions.Add(sanBuilder.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));

        var keyUsage = isEcdsa
            ? X509KeyUsageFlags.DigitalSignature
            : (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment);
        req.CertificateExtensions.Add(new X509KeyUsageExtension(keyUsage, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
    }

    private static void TryInstallCertToCurrentUserRoot(string crtPath)
    {
        try
        {
            using var publicCert = new X509Certificate2(crtPath);
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            store.Add(publicCert);
            store.Close();

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("  [OK] Сертификат успешно добавлен в Доверенные корневые центры сертификации (CurrentUser\\Root)!");
            Console.ResetColor();
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"  [!] Не удалось автоматически импортировать в хранилище ОС: {ex.Message}");
            Console.WriteLine("      Вы можете импортировать файл dcs_panel.crt вручную двойным кликом или через certutil / update-ca-certificates.");
            Console.ResetColor();
        }
    }

    public static void DisableKestrelHttps(string webPath)
    {
        Console.Write("\nОтключить HTTPS и перевести текущие адреса на обычный HTTP? (y/n) [n]: ");
        var ans = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (ans != "y" && ans != "д" && ans != "yes") return;

        string newUrls = "http://localhost:5000";
        ConsoleUiHelper.UpdateConfig(webPath, node =>
        {
            if (node is JsonObject obj)
            {
                string existingUrls = obj["Urls"]?.ToString() ?? "http://localhost:5000";
                newUrls = existingUrls
                    .Replace("https://", "http://", StringComparison.OrdinalIgnoreCase)
                    .Replace(":5001", ":5000", StringComparison.OrdinalIgnoreCase)
                    .Replace(":443", ":80", StringComparison.OrdinalIgnoreCase);
                obj["Urls"] = newUrls;

                obj.Remove("Tls");
                if (obj["Kestrel"] is JsonObject kestrel)
                {
                    kestrel.Remove("Certificates");
                    if (kestrel.Count == 0)
                        obj.Remove("Kestrel");
                }
            }
        });

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[OK] HTTPS отключен. Панель переведена на: {newUrls}");
        Console.WriteLine("[!] Перезапустите веб-панель для применения изменений.");
        Console.ResetColor();
        ConsoleUiHelper.Pause();
    }
}
