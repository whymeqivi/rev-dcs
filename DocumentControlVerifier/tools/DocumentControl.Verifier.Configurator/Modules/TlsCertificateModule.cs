using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace DocumentControl.Verifier.Configurator.Modules;

/// <summary>
/// Модуль генерации и защиты TLS-сертификатов и контейнера PFX без привязки к DPAPI (L-5).
/// </summary>
internal static class TlsCertificateModule
{
    public static void GenerateSelfSignedNginxCert(string path, string repoRoot)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── Генерация криптостойкого TLS/SSL-сертификата (.crt + .key) для Nginx и Kestrel ───");
        Console.ResetColor();

        var cfg = NginxConfigModule.GetNginxConfigSettings(path, repoRoot);
        var (upstream, ips) = NginxConfigModule.GetNginxParamsFromConfig(path);

        Console.WriteLine("Выберите криптографический алгоритм ключа сертификата:");
        Console.WriteLine("  1. ECDSA P-256 (256 бит, NIST secp256r1 + SHA-256, TLS 1.3 AES-256-GCM) [По умолчанию — современный стандарт 256 бит]");
        Console.WriteLine("  2. ECDSA P-384 (384 бит, NIST secp384r1 + SHA-384, повышенная стойкость 384 бит)");
        Console.WriteLine("  3. RSA-4096    (4096 бит + SHA-384, классическая криптостойкость >128 бит)");
        Console.Write("Ваш выбор [1-3, по умолчанию 1]: ");
        var algChoice = Console.ReadLine()?.Trim();

        string defaultDomain = string.IsNullOrWhiteSpace(cfg.DomainName) ? "verify.company.local" : cfg.DomainName;
        Console.Write($"\nВведите домен или IP узла для SSL-сертификата [по умолчанию: {defaultDomain}]: ");
        var domInput = Console.ReadLine()?.Trim();
        string domain = string.IsNullOrWhiteSpace(domInput) ? defaultDomain : domInput
            .Replace("http://", "", StringComparison.OrdinalIgnoreCase)
            .Replace("https://", "", StringComparison.OrdinalIgnoreCase)
            .TrimEnd('/');

        if (!NginxConfigModule.TryValidateDomainName(domain, out string domainError))
        {
            ConsoleUiHelper.PrintError(domainError);
            return;
        }

        Console.Write("Срок действия сертификата в годах [по умолчанию: 5]: ");
        var yearsInput = Console.ReadLine()?.Trim();
        int years = int.TryParse(yearsInput, out var y) && y > 0 && y <= 30 ? y : 5;

        try
        {
            string certsDir = (OperatingSystem.IsLinux() && string.IsNullOrEmpty(ServiceDeploymentModule.FindRepoRoot(repoRoot)) && Directory.Exists("/etc/dcs-verifier"))
                ? "/etc/dcs-verifier/certs"
                : Path.Combine(repoRoot, "deploy", "nginx", "certs");
            Directory.CreateDirectory(certsDir);

            string crtPath = Path.Combine(certsDir, "verifier.crt");
            string keyPath = Path.Combine(certsDir, "verifier.key");
            string pfxPath = Path.Combine(certsDir, "verifier.pfx");

            var sanBuilder = new SubjectAlternativeNameBuilder();
            var dnsList = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost", Environment.MachineName };
            if (IPAddress.TryParse(domain, out var domIp))
                sanBuilder.AddIpAddress(domIp);
            else
                dnsList.Add(domain);

            foreach (var dns in dnsList)
            {
                if (!IPAddress.TryParse(dns, out _))
                    sanBuilder.AddDnsName(dns);
            }

            sanBuilder.AddIpAddress(IPAddress.Loopback);
            sanBuilder.AddIpAddress(IPAddress.IPv6Loopback);

            foreach (var (_, ipStr) in ServiceDeploymentModule.GetActiveLocalAdapterIps())
            {
                if (IPAddress.TryParse(ipStr, out var ip) && !ip.Equals(domIp))
                    sanBuilder.AddIpAddress(ip);
            }

            var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
            var notAfter = notBefore.AddYears(years);
            string algDescription;
            string crtPem;
            string keyPem;
            byte[] pfxBytes;
            // 256-битный ключ защиты PFX (32 байта = 256 бит энтропии) без DPAPI для переносимости бэкапов
            string pfxPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

            if (algChoice == "3")
            {
                algDescription = "RSA-4096 / SHA-384 (ключ 4096 бит, TLS AES-256-GCM)";
                using var rsa = RSA.Create(4096);
                var req = new CertificateRequest($"CN={domain}", rsa, HashAlgorithmName.SHA384, RSASignaturePadding.Pkcs1);
                AddStandardVerifierTlsExtensions(req, sanBuilder, isEcdsa: false);
                using var cert = req.CreateSelfSigned(notBefore, notAfter);
                crtPem = cert.ExportCertificatePem();
                keyPem = rsa.ExportPkcs8PrivateKeyPem();
                pfxBytes = cert.Export(X509ContentType.Pfx, pfxPassword);
            }
            else if (algChoice == "2")
            {
                algDescription = "ECDSA P-384 / SHA-384 (ключ 384 бит, TLS AES-256-GCM)";
                using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP384);
                var req = new CertificateRequest($"CN={domain}", ecdsa, HashAlgorithmName.SHA384);
                AddStandardVerifierTlsExtensions(req, sanBuilder, isEcdsa: true);
                using var cert = req.CreateSelfSigned(notBefore, notAfter);
                crtPem = cert.ExportCertificatePem();
                keyPem = ecdsa.ExportPkcs8PrivateKeyPem();
                pfxBytes = cert.Export(X509ContentType.Pfx, pfxPassword);
            }
            else
            {
                algDescription = "ECDSA P-256 / SHA-256 (ключ 256 бит, TLS AES-256-GCM)";
                using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var req = new CertificateRequest($"CN={domain}", ecdsa, HashAlgorithmName.SHA256);
                AddStandardVerifierTlsExtensions(req, sanBuilder, isEcdsa: true);
                using var cert = req.CreateSelfSigned(notBefore, notAfter);
                crtPem = cert.ExportCertificatePem();
                keyPem = ecdsa.ExportPkcs8PrivateKeyPem();
                pfxBytes = cert.Export(X509ContentType.Pfx, pfxPassword);
            }

            File.WriteAllText(crtPath, crtPem, new UTF8Encoding(false));
            ConsoleUiHelper.WriteSensitiveTextFile(keyPath, keyPem);
            ConsoleUiHelper.WriteSensitiveFile(pfxPath, pfxBytes);

            string configCertPath = crtPath.Replace('\\', '/');
            string configKeyPath = keyPath.Replace('\\', '/');
            string configPfxPath = pfxPath.Replace('\\', '/');

            int sslPort = 443;
            ConsoleUiHelper.SetSecureFilePermissions(path);
            ConsoleUiHelper.UpdateConfig(path, doc =>
            {
                var tlsSec = ConsoleUiHelper.EnsureSection(doc, "Tls");
                tlsSec["CertPath"] = configPfxPath;
                tlsSec["CertPassword"] = pfxPassword;
            }, protectFile: true);
            NginxConfigModule.SaveNginxConfigSettings(path, domain, sslPort, true, configCertPath, configKeyPath, cfg.ExportPath);

            string confText = NginxConfigModule.GenerateNginxConfigText(domain, sslPort, true, configCertPath, configKeyPath, upstream, ips);
            string? confDir = Path.GetDirectoryName(cfg.ExportPath);
            if (!string.IsNullOrEmpty(confDir) && !Directory.Exists(confDir))
                Directory.CreateDirectory(confDir);
            File.WriteAllText(cfg.ExportPath, confText, new UTF8Encoding(false));

            ConsoleUiHelper.PrintSuccess("TLS/SSL-сертификат и закрытый ключ успешно созданы!");
            Console.WriteLine($"  Алгоритм ключа : {algDescription}");
            Console.WriteLine($"  Сертификат PEM : {crtPath}");
            Console.WriteLine($"  Ключ PEM (600) : {keyPath}");
            Console.WriteLine($"  Контейнер PFX  : {pfxPath} (пароль PFX сохранён в защищённый конфиг appsettings.json -> Tls:CertPassword, права 0600 / закрытый ACL)");
            Console.WriteLine($"  Конфиг Nginx   : {cfg.ExportPath} (порт 443 ssl + HTTP->HTTPS 301 редирект)");

            Console.Write("\nУстановить сертификат в системное хранилище доверенных корневых ЦС на этом компьютере? (y/n) [y]: ");
            var trustAns = Console.ReadLine()?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(trustAns) || trustAns == "y" || trustAns == "д" || trustAns == "yes")
            {
                TryInstallVerifierCertToRoot(crtPath);
            }

            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("\n─── Команды установки сертификата на клиентских ПК (Windows / Linux) ───");
            Console.ResetColor();
            Console.WriteLine($"  • Windows (CMD/PowerShell от Админа): certutil -addstore -f \"ROOT\" \"{crtPath}\"");
            Console.WriteLine($"  • Linux (Ubuntu/Debian/Astra)       : sudo cp \"{configCertPath}\" /usr/local/share/ca-certificates/dcs_verifier.crt && sudo update-ca-certificates");
            Console.WriteLine($"  • Linux (RHEL/Alma/ALT/RED OS)      : sudo cp \"{configCertPath}\" /etc/pki/ca-trust/source/anchors/dcs_verifier.crt && sudo update-ca-trust");
            Console.WriteLine("  Используйте пункт 7 ('Перезагрузить Nginx') для применения.");
        }
        catch (Exception ex)
        {
            ConsoleUiHelper.PrintError($"Не удалось сгенерировать сертификат: {ex.Message}");
        }
    }

    private static void AddStandardVerifierTlsExtensions(CertificateRequest req, SubjectAlternativeNameBuilder sanBuilder, bool isEcdsa)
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

    private static void TryInstallVerifierCertToRoot(string crtPath)
    {
        try
        {
            using var publicCert = new X509Certificate2(crtPath);
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            store.Add(publicCert);
            store.Close();
            ConsoleUiHelper.PrintSuccess("  [OK] Сертификат добавлен в Доверенные корневые центры сертификации (CurrentUser\\Root)!");
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"  [!] Не удалось автоматически импортировать сертификат: {ex.Message}");
            Console.ResetColor();
        }
    }
}
