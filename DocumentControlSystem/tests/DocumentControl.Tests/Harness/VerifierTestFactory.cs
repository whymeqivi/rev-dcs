using System.Net;
using System.Net.Http.Headers;
using System.Text;
using DocumentControl.Verifier.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace DocumentControl.Tests.Harness;

public class VerifierTestFactory : WebApplicationFactory<global::Program>
{
    private readonly string _tempDbPath;
    private readonly bool _deleteDbOnDispose;
    private readonly Ed25519PrivateKeyParameters _privateKey;
    private readonly Ed25519PublicKeyParameters _publicKey;
    private readonly string _pubKeyHex;

    public string RouteToken { get; set; } = "sec-test-sync-123";
    public string HealthRouteToken { get; set; } = "hlt-test-health-456";
    public string ApiAllowedHosts { get; set; } = "127.0.0.1;localhost;sync.internal";
    public string? AllowedSubnets { get; set; }
    public int TimestampToleranceSeconds { get; set; } = 300;
    public IPAddress? RemoteIp { get; set; }
    public string? CustomDcsPublicKey { get; set; }

    public VerifierTestFactory(string? customDbPath = null, bool deleteDbOnDispose = true)
    {
        _tempDbPath = string.IsNullOrWhiteSpace(customDbPath)
            ? Path.Combine(Path.GetTempPath(), $"verifier_e2e_{Guid.NewGuid():N}.db")
            : customDbPath;
        _deleteDbOnDispose = deleteDbOnDispose;

        string? dir = Path.GetDirectoryName(_tempDbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var random = new SecureRandom();
        var keyGen = new Ed25519KeyPairGenerator();
        keyGen.Init(new Ed25519KeyGenerationParameters(random));
        var pair = keyGen.GenerateKeyPair();

        _privateKey = (Ed25519PrivateKeyParameters)pair.Private;
        _publicKey = (Ed25519PublicKeyParameters)pair.Public;
        _pubKeyHex = Convert.ToHexString(_publicKey.GetEncoded());
    }

    public string TempDbPath => _tempDbPath;
    public string PublicKeyHex => _pubKeyHex;
    public Ed25519PrivateKeyParameters PrivateKey => _privateKey;
    public Ed25519PublicKeyParameters PublicKey => _publicKey;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        builder.ConfigureAppConfiguration((_, config) =>
        {
            var dict = new Dictionary<string, string?>
            {
                ["Database:Path"] = _tempDbPath,
                ["Hosting:Http:Ip"] = "127.0.0.1",
                ["Hosting:Http:Port"] = "0",
                ["Sync:RouteToken"] = RouteToken,
                ["Sync:HealthRouteToken"] = HealthRouteToken,
                ["Sync:DcsPublicKey"] = CustomDcsPublicKey ?? _pubKeyHex,
                ["Sync:TrustedPublicKeys:0"] = CustomDcsPublicKey ?? _pubKeyHex,
                ["Sync:ApiAllowedHosts"] = ApiAllowedHosts,
                ["Sync:AllowedHosts"] = ApiAllowedHosts,
                ["Sync:TimestampToleranceSeconds"] = TimestampToleranceSeconds.ToString()
            };

            if (!string.IsNullOrEmpty(AllowedSubnets))
            {
                dict["Sync:AllowedSubnets"] = AllowedSubnets;
            }

            config.AddInMemoryCollection(dict);
        });

        if (RemoteIp != null)
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new TestRemoteIpStartupFilter(RemoteIp));
            });
        }
    }

    public string SignCanonical(string timestamp, string nonce, string bodyJson, string? requestPath = null, string targetAuthority = "localhost")
    {
        string path = requestPath ?? $"/api/v1/sync-{RouteToken}";
        string payload = $"v2:POST:{path}:{targetAuthority.ToLowerInvariant()}:{timestamp}:{nonce}:{bodyJson}";
        byte[] dataBytes = Encoding.UTF8.GetBytes(payload);

        var signer = new Ed25519Signer();
        signer.Init(true, _privateKey);
        signer.BlockUpdate(dataBytes, 0, dataBytes.Length);
        byte[] sigBytes = signer.GenerateSignature();
        return Convert.ToHexString(sigBytes).ToLowerInvariant();
    }

    public HttpRequestMessage CreateSignedRequest(
        string url,
        string bodyJson,
        long? customTimestamp = null,
        string? customNonce = null,
        string? customSignature = null,
        string targetAuthority = "localhost")
    {
        long timestamp = customTimestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string nonce = customNonce ?? Guid.NewGuid().ToString("N");
        string path = Uri.TryCreate(url, UriKind.Absolute, out var absUri) ? absUri.AbsolutePath : url;
        string signature = customSignature ?? SignCanonical(timestamp.ToString(), nonce, bodyJson, path, targetAuthority);

        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
        };

        request.Headers.Add("X-DCS-Sig-Version", "2");
        request.Headers.Add("X-DCS-Signature", signature);
        request.Headers.Add("X-DCS-Timestamp", timestamp.ToString());
        request.Headers.Add("X-DCS-Nonce", nonce);

        return request;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && _deleteDbOnDispose)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (string path in new[] { _tempDbPath, _tempDbPath + "-wal", _tempDbPath + "-shm" })
            {
                if (File.Exists(path))
                {
                    try { File.Delete(path); } catch { }
                }
            }
        }
    }
}
