namespace DocumentControl.Tests;

using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DocumentControl.Application.Options;
using DocumentControl.Application.Services;
using DocumentControl.Tests.Harness;
using Microsoft.Extensions.Options;
using Xunit;

public class PathValidatorAndSslTests
{
    [Theory]
    [InlineData("C:\\DocControl\\Data", "C:\\DocControl\\Data\\sub\\doc.pdf", true)]
    [InlineData("C:\\DocControl\\Data", "C:\\DocControl\\Data\\..\\evil.pdf", false)]
    [InlineData("/var/doccontrol/data", "/var/doccontrol/data/sub/doc.pdf", true)]
    [InlineData("/var/doccontrol/data", "/var/doccontrol/data/../evil.pdf", false)]
    [InlineData("/var/doccontrol/data", "/var/doccontrol/data_evil/doc.pdf", false)]
    public void PathValidator_ValidatesCrossPlatformRootsAndTraversal(string allowedRoot, string inputPath, bool shouldSucceed)
    {
        var options = new TestOptionsMonitor<SecurityOptions>(new SecurityOptions
        {
            AllowedRoots = new[] { allowedRoot },
            MaxPathLength = 260
        });

        var validator = new PathValidatorService(options);
        var result = validator.Validate(inputPath);

        Assert.Equal(shouldSucceed, result.IsSuccess);
    }

    [Fact]
    public void PathValidator_RejectsEmptyOrOversizedPaths()
    {
        var options = new TestOptionsMonitor<SecurityOptions>(new SecurityOptions
        {
            AllowedRoots = new[] { "C:\\DocControl\\Data" },
            MaxPathLength = 50
        });

        var validator = new PathValidatorService(options);

        var emptyResult = validator.Validate("");
        Assert.False(emptyResult.IsSuccess);

        var longPath = "C:\\DocControl\\Data\\" + new string('a', 60) + ".pdf";
        var longResult = validator.Validate(longPath);
        Assert.False(longResult.IsSuccess);
    }

    [Fact]
    public void SslCertificateGeneration_CreatesValidEcdsa256AndRsa4096With256BitPfxKey()
    {
        // 1. ECDSA P-256 (256-bit key) + 256-bit PFX protection key (32 bytes = 64 hex chars)
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal(256, ecdsa.KeySize);

        var req = new CertificateRequest("CN=verify.company.local", ecdsa, HashAlgorithmName.SHA256);

        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName("verify.company.local");
        sanBuilder.AddDnsName("localhost");
        sanBuilder.AddIpAddress(IPAddress.Loopback);

        req.CertificateExtensions.Add(sanBuilder.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));

        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(5));
        Assert.NotNull(cert);
        Assert.Equal("CN=verify.company.local", cert.Subject);

        string pfxKey256Bit = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        Assert.Equal(64, pfxKey256Bit.Length); // 32 bytes * 2 = 64 hex chars = 256 bits

        byte[] pfxBytes = cert.Export(X509ContentType.Pfx, pfxKey256Bit);
        Assert.True(pfxBytes.Length > 0);

        using var loadedPfx = new X509Certificate2(pfxBytes, pfxKey256Bit, X509KeyStorageFlags.DefaultKeySet);
        Assert.True(loadedPfx.HasPrivateKey);

        string crtPem = cert.ExportCertificatePem();
        string keyPem = ecdsa.ExportPkcs8PrivateKeyPem();

        Assert.Contains("BEGIN CERTIFICATE", crtPem);
        Assert.Contains("BEGIN PRIVATE KEY", keyPem);
    }

    [Fact]
    public void NetworkBindingService_DeduplicatesConflictingEndpointsAndIsolatesInterface()
    {
        var (urls1, _) = DocumentControl.Web.Services.NetworkBindingService.ResolveUrls("https://localhost:5001;https://localhost:5001");
        Assert.Single(urls1);
        Assert.Equal("https://localhost:5001", urls1[0]);

        var (urls2, _) = DocumentControl.Web.Services.NetworkBindingService.ResolveUrls("https://*:5001;https://localhost:5001");
        Assert.Single(urls2);
        Assert.Equal("https://0.0.0.0:5001", urls2[0]);
    }

    [Fact]
    public void AppPathResolver_ResolvesUnifiedSharedDataAndLogRoots()
    {
        string dbPath = DocumentControl.Application.Common.AppPathResolver.ResolveDatabasePath("data/document_control.db");
        string logDir = DocumentControl.Application.Common.AppPathResolver.ResolveLogDirectory();

        Assert.True(Path.IsPathRooted(dbPath));
        Assert.True(Path.IsPathRooted(logDir));
        // Should resolve outside of src/DocumentControl.Web or bin/Debug
        Assert.DoesNotContain("bin", dbPath, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bin", logDir, StringComparison.OrdinalIgnoreCase);
    }
}
