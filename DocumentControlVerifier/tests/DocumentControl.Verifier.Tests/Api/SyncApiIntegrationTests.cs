using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DocumentControl.Verifier.Api;
using DocumentControl.Verifier.Models;
using DocumentControl.Verifier.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Xunit;

namespace DocumentControl.Verifier.Tests.Api;

/// <summary>
/// E2E интеграционные тесты для Sync API и криптографической проверки подписи Ed25519.
///
/// ПАСПОРТ ТЕСТОВ:
/// 1) Успешный Sync: валидная подпись Ed25519, свежая временная метка, уникальный nonce -> 200 OK + SyncResponseDto.
/// 2) Stealth 404: несовпадение RouteToken в URL -> 404 Not Found.
/// 3) Stealth 404: отсутствие заголовков безопасности (Signature, Timestamp, Nonce) -> 404 Not Found.
/// 4) Stealth 404: поддельная или невалидная цифровая подпись -> 404 Not Found.
/// 5) Stealth 404: устаревшая временная метка (дрейф > 300 секунд) -> 404 Not Found.
/// 6) Stealth 404: повторное использование Nonce (Replay Attack) -> 404 Not Found.
/// 7) Stealth 404: обращение с запрещенным заголовком Host (Dual AllowedHosts) -> 404 Not Found.
/// 8) Иммутабельность и Soft-Delete: синхронизация версии со статусом Canceled = 4 отображает баннер отзыва на /v/{id}.
/// 9) Health Probe: проверка доступности эндпоинта /api/v1/health-{token}.
/// </summary>
[Collection("VerifierIntegrationTests")]
public sealed class SyncApiIntegrationTests
{
    private const string TestRouteToken = "test-route-token-stage78";
    private const string TestHealthRouteToken = "test-health-token-stage9";
    private readonly VerifierWebApplicationFactory _baseFactory;
    private readonly Ed25519PrivateKeyParameters _privateKey;
    private readonly Ed25519PublicKeyParameters _publicKey;
    private readonly string _pubKeyHex;

    public SyncApiIntegrationTests(VerifierWebApplicationFactory baseFactory)
    {
        _baseFactory = baseFactory;

        // Генерация тестовой ключевой пары Ed25519 (DCS Master)
        var random = new SecureRandom();
        var keyGen = new Ed25519KeyPairGenerator();
        keyGen.Init(new Ed25519KeyGenerationParameters(random));
        var pair = keyGen.GenerateKeyPair();

        _privateKey = (Ed25519PrivateKeyParameters)pair.Private;
        _publicKey = (Ed25519PublicKeyParameters)pair.Public;
        _pubKeyHex = Convert.ToHexString(_publicKey.GetEncoded());
    }

    private HttpClient CreateCustomClient()
    {
        var factory = _baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Sync:RouteToken"] = TestRouteToken,
                    ["Sync:HealthRouteToken"] = TestHealthRouteToken,
                    ["Sync:DcsPublicKey"] = _pubKeyHex,
                    ["Sync:AllowedHosts"] = "127.0.0.1;localhost;sync.internal",
                    ["Sync:ApiAllowedHosts"] = "127.0.0.1;localhost;sync.internal",
                    ["Sync:TimestampToleranceSeconds"] = "300"
                });
            });
        });

        return factory.CreateClient();
    }

    private HttpRequestMessage CreateSignedRequest(
        string url,
        string bodyJson,
        long? customTimestamp = null,
        string? customNonce = null,
        string? customSignature = null,
        string targetAuthority = "localhost")
    {
        long timestamp = customTimestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string nonce = customNonce ?? Guid.NewGuid().ToString("N");

        string signature;
        if (customSignature != null)
        {
            signature = customSignature;
        }
        else
        {
            // Канонический формат полезной нагрузки Sync v2: "v2:POST:{path}:{authority}:{timestamp}:{nonce}:{body}"
            string path = Uri.TryCreate(url, UriKind.Absolute, out var absUri) ? absUri.AbsolutePath : url;
            string payload = $"v2:POST:{path}:{targetAuthority.ToLowerInvariant()}:{timestamp}:{nonce}:{bodyJson}";
            byte[] dataBytes = Encoding.UTF8.GetBytes(payload);

            var signer = new Ed25519Signer();
            signer.Init(true, _privateKey);
            signer.BlockUpdate(dataBytes, 0, dataBytes.Length);
            signature = Convert.ToHexString(signer.GenerateSignature());
        }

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

    [Fact]
    public async Task Post_ValidSignedBatch_Returns200_AndUpdatesRegistry()
    {
        // Arrange
        using var client = CreateCustomClient();
        int targetId = 555001;
        var batch = new List<SyncVersionItemDto>
        {
            new()
            {
                Id = targetId,
                PackageName = "24-05-КЖ1 Фундаменты",
                SequenceNumber = 1,
                RawSourceName = "555001_КЖ1.pdf",
                IsFolder = false,
                Status = (int)PublicVersionStatus.Actual,
                PublishedAt = DateTime.UtcNow,
                FileHashSha256 = new string('b', 64),
                FileSizeBytes = 1048576,
                Note = "Первая рабочая ревизия"
            }
        };

        string bodyJson = JsonSerializer.Serialize(batch);
        string syncUrl = $"/api/v1/sync-{TestRouteToken}";
        var request = CreateSignedRequest(syncUrl, bodyJson);

        // Act
        var response = await client.SendAsync(request);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string responseJson = await response.Content.ReadAsStringAsync();
        var syncResponse = JsonSerializer.Deserialize<SyncResponseDto>(responseJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(syncResponse);
        Assert.True(syncResponse.Success);
        Assert.True(syncResponse.ProcessedCount >= 1);

        // Проверяем, что чертёж мгновенно доступен в публичном UI
        var uiResponse = await client.GetAsync($"/v/{targetId:D6}");
        Assert.Equal(HttpStatusCode.OK, uiResponse.StatusCode);
        string html = await uiResponse.Content.ReadAsStringAsync();
        string decodedHtml = WebUtility.HtmlDecode(html);
        Assert.Contains("24-05-КЖ1 Фундаменты", decodedHtml);
        Assert.Contains("АКТУАЛЬНА / ACTUAL", decodedHtml);
    }

    [Fact]
    public async Task Post_InvalidRouteToken_Returns404Stealth()
    {
        // Arrange
        using var client = CreateCustomClient();
        string wrongUrl = "/api/v1/sync-wrongtoken";
        var request = CreateSignedRequest(wrongUrl, "[]");

        // Act
        var response = await client.SendAsync(request);

        // Assert: Stealth 404
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Post_MissingSecurityHeaders_Returns404Stealth()
    {
        // Arrange
        using var client = CreateCustomClient();
        string syncUrl = $"/api/v1/sync-{TestRouteToken}";
        var request = new HttpRequestMessage(HttpMethod.Post, syncUrl)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        };

        // Act
        var response = await client.SendAsync(request);

        // Assert: Stealth 404
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Post_ForgedSignature_Returns404Stealth()
    {
        // Arrange
        using var client = CreateCustomClient();
        string syncUrl = $"/api/v1/sync-{TestRouteToken}";
        string forgedSignature = new string('f', 128); // поддельные 64 байта hex
        var request = CreateSignedRequest(syncUrl, "[{\"id\":1}]", customSignature: forgedSignature);

        // Act
        var response = await client.SendAsync(request);

        // Assert: Stealth 404
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Post_ExpiredTimestamp_Returns404Stealth()
    {
        // Arrange
        using var client = CreateCustomClient();
        string syncUrl = $"/api/v1/sync-{TestRouteToken}";
        long expiredTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 350; // более 300 секунд назад
        var request = CreateSignedRequest(syncUrl, "[{\"id\":1}]", customTimestamp: expiredTime);

        // Act
        var response = await client.SendAsync(request);

        // Assert: Stealth 404
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Post_ReplayedNonce_Returns404Stealth()
    {
        // Arrange
        using var client = CreateCustomClient();
        string syncUrl = $"/api/v1/sync-{TestRouteToken}";
        string nonce = "replayed-nonce-attack-123";

        var batch = new List<SyncVersionItemDto>
        {
            new()
            {
                Id = 555002,
                PackageName = "ReplayTest",
                SequenceNumber = 1,
                RawSourceName = "replay.pdf",
                Status = 1,
                PublishedAt = DateTime.UtcNow
            }
        };
        string bodyJson = JsonSerializer.Serialize(batch);

        // Первый запрос успешен
        var request1 = CreateSignedRequest(syncUrl, bodyJson, customNonce: nonce);
        var response1 = await client.SendAsync(request1);
        Assert.Equal(HttpStatusCode.OK, response1.StatusCode);

        // Второй запрос с тем же nonce — Replay Attack!
        var request2 = CreateSignedRequest(syncUrl, bodyJson, customNonce: nonce);
        var response2 = await client.SendAsync(request2);

        // Assert: Stealth 404
        Assert.Equal(HttpStatusCode.NotFound, response2.StatusCode);
    }

    [Fact]
    public async Task Post_DisallowedHost_Returns404Stealth()
    {
        // Arrange: запрос от несанкционированного внешнего хоста (evil-domain.com)
        using var client = CreateCustomClient();
        string syncUrl = $"/api/v1/sync-{TestRouteToken}";
        var request = CreateSignedRequest(syncUrl, "[]");
        request.Headers.Host = "evil-domain.com";

        // Act
        var response = await client.SendAsync(request);

        // Assert: Dual AllowedHosts блокирует запрос со статусом 404 (Stealth)
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Sync_CanceledStatus_RendersCanceledWarningInUI()
    {
        // Arrange: синхронизируем версию со статусом 4 (Canceled)
        using var client = CreateCustomClient();
        int canceledId = 555003;
        var batch = new List<SyncVersionItemDto>
        {
            new()
            {
                Id = canceledId,
                PackageName = "Отозванный комплект КЖ-99",
                SequenceNumber = 1,
                RawSourceName = "555003_canceled.pdf",
                IsFolder = false,
                Status = (int)PublicVersionStatus.Canceled,
                PublishedAt = DateTime.UtcNow,
                ObsoletedAt = DateTime.UtcNow,
                Note = "Чертеж аннулирован без выпуска замены"
            }
        };

        string bodyJson = JsonSerializer.Serialize(batch);
        string syncUrl = $"/api/v1/sync-{TestRouteToken}";
        var request = CreateSignedRequest(syncUrl, bodyJson);

        var syncResponse = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, syncResponse.StatusCode);

        // Act: открываем карточку в публичном UI
        var uiResponse = await client.GetAsync($"/v/{canceledId:D6}");

        // Assert
        Assert.Equal(HttpStatusCode.OK, uiResponse.StatusCode);
        string html = await uiResponse.Content.ReadAsStringAsync();
        string decodedHtml = WebUtility.HtmlDecode(html);

        Assert.Contains("banner--canceled", html);
        Assert.Contains("ОТОЗВАНА / REVOKED", decodedHtml);
        Assert.DoesNotContain("🛑", decodedHtml);
        Assert.Contains("Работы запрещены!", decodedHtml);
    }

    [Fact]
    public async Task HealthProbe_ValidToken_Returns200WithHealthyStatus()
    {
        // Arrange
        using var client = CreateCustomClient();
        string healthUrl = $"/api/v1/health-{TestHealthRouteToken}";

        // Act
        var response = await client.GetAsync(healthUrl);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string json = await response.Content.ReadAsStringAsync();
        var health = JsonSerializer.Deserialize<HealthResponseDto>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(health);
        Assert.Equal("Healthy", health.Status);
        Assert.Equal("1.0.0", health.Version);
        Assert.True(health.RecordCount >= 0);
    }

    [Fact]
    public async Task HealthProbe_InvalidToken_Returns404Stealth()
    {
        // Arrange
        using var client = CreateCustomClient();
        string invalidHealthUrl = "/api/v1/health-wrongtoken";

        // Act
        var response = await client.GetAsync(invalidHealthUrl);

        // Assert: Stealth 404
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task HealthProbe_UsingSyncRouteToken_Returns404Stealth()
    {
        // Arrange: обращение к health probe с токеном синхронизации должно возвращать 404
        using var client = CreateCustomClient();
        string healthUrlWithSyncToken = $"/api/v1/health-{TestRouteToken}";

        // Act
        var response = await client.GetAsync(healthUrlWithSyncToken);

        // Assert: Stealth 404
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Sync_UsingHealthRouteToken_Returns404Stealth()
    {
        // Arrange: обращение к sync эндпоинту с токеном health probe должно возвращать 404
        using var client = CreateCustomClient();
        string bodyJson = JsonSerializer.Serialize(new[]
        {
            new SyncVersionItemDto
            {
                Id = 100999,
                PackageName = "PkgHealthTokenTest",
                SequenceNumber = 1,
                RawSourceName = "drawing.pdf",
                Status = 1,
                PublishedAt = DateTime.UtcNow
            }
        });

        string syncUrlWithHealthToken = $"/api/v1/sync-{TestHealthRouteToken}";
        var request = CreateSignedRequest(syncUrlWithHealthToken, bodyJson);

        // Act
        var response = await client.SendAsync(request);

        // Assert: Stealth 404
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task HealthProbe_DisallowedHost_Returns404Stealth()
    {
        // Arrange: обращение к health probe с неразрешённым Host-заголовком (Dual AllowedHosts)
        using var client = CreateCustomClient();
        string healthUrl = $"/api/v1/health-{TestHealthRouteToken}";

        var request = new HttpRequestMessage(HttpMethod.Get, healthUrl);
        request.Headers.Host = "unauthorized-host.com";

        // Act
        var response = await client.SendAsync(request);

        // Assert: Stealth 404
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task HealthProbe_SpoofedHostHeader_FromNonLoopbackRemoteIp_RejectedWithStealth404()
    {
        // Arrange: спуфинг Host: 127.0.0.1 с внешнего IP 198.51.100.42
        var factory = _baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Sync:RouteToken"] = TestRouteToken,
                    ["Sync:HealthRouteToken"] = TestHealthRouteToken,
                    ["Sync:DcsPublicKey"] = _pubKeyHex,
                    ["Sync:AllowedHosts"] = "127.0.0.1;localhost;sync.internal",
                    ["Sync:ApiAllowedHosts"] = "127.0.0.1;localhost;sync.internal"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new TestRemoteIpStartupFilter(IPAddress.Parse("198.51.100.42")));
            });
        });

        using var client = factory.CreateClient();
        string healthUrl = $"/api/v1/health-{TestHealthRouteToken}";

        var request = new HttpRequestMessage(HttpMethod.Get, healthUrl);
        request.Headers.Host = "127.0.0.1";

        // Act
        var response = await client.SendAsync(request);

        // Assert: Stealth 404
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task BatchSync_WithForwardSupersededByIdAcrossBatches_DoesNotFailForeignKeyConstraint()
    {
        using var client = CreateCustomClient();
        string syncUrl = $"/api/v1/sync-{TestRouteToken}";

        // Батч 1: устаревшая версия 60500 ссылается на 60501, которой ещё нет в БД (придёт в следующем батче)
        var batch1 = new List<SyncVersionItemDto>
        {
            new()
            {
                Id = 60500,
                PackageName = "FK-TEST-1",
                SequenceNumber = 1,
                RawSourceName = "OldRev.pdf",
                IsFolder = false,
                Status = (int)PublicVersionStatus.Obsolete,
                PublishedAt = DateTime.UtcNow.AddDays(-1),
                ObsoletedAt = DateTime.UtcNow,
                SupersededById = 60501
            }
        };

        var resp1 = await client.SendAsync(CreateSignedRequest(syncUrl, JsonSerializer.Serialize(batch1)));
        Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);

        // Батч 2: приходит заменяющая актуальная версия 60501
        var batch2 = new List<SyncVersionItemDto>
        {
            new()
            {
                Id = 60501,
                PackageName = "FK-TEST-1",
                SequenceNumber = 2,
                RawSourceName = "NewRev.pdf",
                IsFolder = false,
                Status = (int)PublicVersionStatus.Actual,
                PublishedAt = DateTime.UtcNow
            }
        };

        var resp2 = await client.SendAsync(CreateSignedRequest(syncUrl, JsonSerializer.Serialize(batch2)));
        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);

        var pageResp = await client.GetAsync("/v/60500");
        Assert.Equal(HttpStatusCode.OK, pageResp.StatusCode);
        string html = await pageResp.Content.ReadAsStringAsync();
        Assert.Contains("/v/060501", html);
    }

    private sealed class TestRemoteIpStartupFilter : IStartupFilter
    {
        private readonly IPAddress _ip;
        public TestRemoteIpStartupFilter(IPAddress ip) => _ip = ip;

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                app.Use((context, nextMiddleware) =>
                {
                    context.Connection.RemoteIpAddress = _ip;
                    return nextMiddleware();
                });
                next(app);
            };
        }
    }
}
