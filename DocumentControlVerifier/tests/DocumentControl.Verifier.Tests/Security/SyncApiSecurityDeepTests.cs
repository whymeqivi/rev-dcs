using System.Net;
using System.Text;
using System.Text.Json;
using DocumentControl.Verifier.Api;
using DocumentControl.Verifier.Data;
using DocumentControl.Verifier.Models;
using DocumentControl.Verifier.Security;
using DocumentControl.Verifier.Services;
using DocumentControl.Verifier.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Xunit;

namespace DocumentControl.Verifier.Tests.Security;

/// <summary>
/// Глубокие криптографические и граничные тесты безопасности Sync API (Этапы 7–8):
/// 1. Модификация отдельных бит подписи, тела, таймштампа и nonce (Tamper Resistance).
/// 2. Несоответствие открытого и закрытого ключей (Key Mismatch).
/// 3. Граничные значения дрейфа времени (+299s / +305s, -299s / -305s).
/// 4. Поддержка кодировок Hex и Base64.
/// 5. Граничные значения Id, лимит размера пакета (> 10 000) и самоссылки.
/// 6. Инвариант Soft-Delete: Canceled не реактивирует предыдущую ревизию.
/// </summary>
[Collection("VerifierIntegrationTests")]
public sealed class SyncApiSecurityDeepTests
{
    private const string RouteToken = "deep-sec-token-xyz789";
    private readonly VerifierWebApplicationFactory _baseFactory;
    private readonly Ed25519PrivateKeyParameters _privateKey;
    private readonly Ed25519PublicKeyParameters _publicKey;
    private readonly string _pubKeyHex;

    public SyncApiSecurityDeepTests(VerifierWebApplicationFactory baseFactory)
    {
        _baseFactory = baseFactory;

        var random = new SecureRandom();
        var keyGen = new Ed25519KeyPairGenerator();
        keyGen.Init(new Ed25519KeyGenerationParameters(random));
        var pair = keyGen.GenerateKeyPair();

        _privateKey = (Ed25519PrivateKeyParameters)pair.Private;
        _publicKey = (Ed25519PublicKeyParameters)pair.Public;
        _pubKeyHex = Convert.ToHexString(_publicKey.GetEncoded());
    }

    private HttpClient CreateSyncClient(string? allowedHosts = null)
    {
        var factory = _baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Sync:RouteToken"] = RouteToken,
                    ["Sync:DcsPublicKey"] = _pubKeyHex,
                    ["Sync:AllowedHosts"] = allowedHosts ?? "127.0.0.1;localhost;sync.internal;10.0.0.*",
                    ["Sync:TimestampToleranceSeconds"] = "300"
                });
            });
        });

        return factory.CreateClient();
    }

    private HttpRequestMessage CreateSignedRequest(
        string bodyJson,
        long? customTimestamp = null,
        string? customNonce = null,
        string? customSignature = null,
        Ed25519PrivateKeyParameters? signingKey = null,
        string targetAuthority = "localhost")
    {
        long timestamp = customTimestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string nonce = customNonce ?? Guid.NewGuid().ToString("N");
        string url = $"/api/v1/sync-{RouteToken}";

        string signature;
        if (customSignature != null)
        {
            signature = customSignature;
        }
        else
        {
            string canonicalPayload = $"v2:POST:{url}:{targetAuthority.ToLowerInvariant()}:{timestamp}:{nonce}:{bodyJson}";
            byte[] dataBytes = Encoding.UTF8.GetBytes(canonicalPayload);

            var signer = new Ed25519Signer();
            signer.Init(true, signingKey ?? _privateKey);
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

    // =========================================================================
    // 1. Криптографическая целостность: Tampering Resistance
    // =========================================================================

    [Fact]
    public async Task Post_TamperedBody_FailsVerification_Returns404Stealth()
    {
        using var client = CreateSyncClient();
        string originalBody = "[{\"id\":600001,\"packageName\":\"P\",\"sequenceNumber\":1,\"rawSourceName\":\"s.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}]";

        // Подписываем оригинальное тело
        var request = CreateSignedRequest(originalBody);

        // Подменяем тело запроса (изменили один символ '1' -> '2') без обновления подписи
        string tamperedBody = "[{\"id\":600002,\"packageName\":\"P\",\"sequenceNumber\":1,\"rawSourceName\":\"s.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}]";
        request.Content = new StringContent(tamperedBody, Encoding.UTF8, "application/json");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Post_TamperedTimestampHeader_FailsVerification_Returns404Stealth()
    {
        using var client = CreateSyncClient();
        string body = "[{\"id\":600003,\"packageName\":\"P\",\"sequenceNumber\":1,\"rawSourceName\":\"s.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}]";

        long originalTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var request = CreateSignedRequest(body, customTimestamp: originalTs);

        // Подменяем timestamp в заголовке на 1 секунду без обновления подписи
        request.Headers.Remove("X-DCS-Timestamp");
        request.Headers.Add("X-DCS-Timestamp", (originalTs + 1).ToString());

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Post_TamperedNonceHeader_FailsVerification_Returns404Stealth()
    {
        using var client = CreateSyncClient();
        string body = "[{\"id\":600004,\"packageName\":\"P\",\"sequenceNumber\":1,\"rawSourceName\":\"s.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}]";

        string nonce = "valid-nonce-abc-123";
        var request = CreateSignedRequest(body, customNonce: nonce);

        // Подменяем nonce в заголовке
        request.Headers.Remove("X-DCS-Nonce");
        request.Headers.Add("X-DCS-Nonce", "tampered-nonce-xyz-999");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Post_SignatureFromDifferentKeyPair_FailsVerification_Returns404Stealth()
    {
        using var client = CreateSyncClient();
        string body = "[{\"id\":600005,\"packageName\":\"P\",\"sequenceNumber\":1,\"rawSourceName\":\"s.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}]";

        // Генерируем другую пару ключей (атакующий)
        var attackerGen = new Ed25519KeyPairGenerator();
        attackerGen.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var attackerPair = attackerGen.GenerateKeyPair();

        var request = CreateSignedRequest(body, signingKey: (Ed25519PrivateKeyParameters)attackerPair.Private);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // =========================================================================
    // 2. Граничные значения дрейфа времени (Timestamp Drift Boundaries)
    // =========================================================================

    [Theory]
    [InlineData(295, HttpStatusCode.OK)]        // Допустимый дрейф в будущее (<300s)
    [InlineData(-295, HttpStatusCode.OK)]       // Допустимый дрейф в прошлое (<300s)
    [InlineData(310, HttpStatusCode.NotFound)]  // Недопустимый дрейф в будущее (>300s) -> 404
    [InlineData(-310, HttpStatusCode.NotFound)] // Недопустимый дрейф в прошлое (>300s) -> 404
    public async Task Post_TimestampDriftBoundaries_EnforcedStrictly(int driftSeconds, HttpStatusCode expectedStatus)
    {
        using var client = CreateSyncClient();
        int id = 600100 + Math.Abs(driftSeconds);
        string body = $"[{{\"id\":{id},\"packageName\":\"DriftPkg\",\"sequenceNumber\":1,\"rawSourceName\":\"drift.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}}]";

        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + driftSeconds;
        var request = CreateSignedRequest(body, customTimestamp: timestamp);

        var response = await client.SendAsync(request);

        Assert.Equal(expectedStatus, response.StatusCode);
    }

    // =========================================================================
    // 3. Поддержка подписи в Base64 кодировке
    // =========================================================================

    [Fact]
    public async Task Post_Base64EncodedSignature_AcceptedSuccessfully()
    {
        using var client = CreateSyncClient();
        int id = 600200;
        string body = $"[{{\"id\":{id},\"packageName\":\"B64Pkg\",\"sequenceNumber\":1,\"rawSourceName\":\"b64.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}}]";

        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string nonce = Guid.NewGuid().ToString("N");
        string canonicalPayload = $"v2:POST:/api/v1/sync-{RouteToken}:localhost:{timestamp}:{nonce}:{body}";

        var signer = new Ed25519Signer();
        signer.Init(true, _privateKey);
        byte[] payloadBytes = Encoding.UTF8.GetBytes(canonicalPayload);
        signer.BlockUpdate(payloadBytes, 0, payloadBytes.Length);
        string signatureBase64 = Convert.ToBase64String(signer.GenerateSignature());

        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/sync-{RouteToken}")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-DCS-Sig-Version", "2");
        request.Headers.Add("X-DCS-Signature", signatureBase64);
        request.Headers.Add("X-DCS-Timestamp", timestamp.ToString());
        request.Headers.Add("X-DCS-Nonce", nonce);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // =========================================================================
    // 4. Сетевая изоляция: Dual AllowedHosts Wildcard Match
    // =========================================================================

    [Theory]
    [InlineData("sync.internal", HttpStatusCode.OK)]
    [InlineData("10.0.0.42", HttpStatusCode.OK)]
    [InlineData("127.0.0.1", HttpStatusCode.OK)]
    [InlineData("10.1.0.1", HttpStatusCode.NotFound)]       // Не входит в 10.0.0.*
    [InlineData("evil-corporate.net", HttpStatusCode.NotFound)]
    public async Task Post_DualAllowedHosts_WildcardMatching_Enforced(string hostHeader, HttpStatusCode expectedStatus)
    {
        using var client = CreateSyncClient();
        int id = 600300 + Math.Abs(hostHeader.GetHashCode() % 1000);
        string body = $"[{{\"id\":{id},\"packageName\":\"HostPkg\",\"sequenceNumber\":1,\"rawSourceName\":\"host.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}}]";

        var request = CreateSignedRequest(body, targetAuthority: hostHeader);
        request.Headers.Host = hostHeader;

        var response = await client.SendAsync(request);

        Assert.Equal(expectedStatus, response.StatusCode);
    }

    // =========================================================================
    // 5. Валидация пакета: Границы Id, лимит элементов и защита от самоссылки
    // =========================================================================

    [Theory]
    [InlineData(0)]         // < MinId
    [InlineData(-1)]        // Отрицательный
    [InlineData(int.MinValue)] // Крайний отрицательный
    public async Task Post_InvalidDrawingId_RejectedWith404Stealth(int invalidId)
    {
        using var client = CreateSyncClient();
        string body = $"[{{\"id\":{invalidId},\"packageName\":\"InvalidIdPkg\",\"sequenceNumber\":1,\"rawSourceName\":\"inv.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}}]";

        var request = CreateSignedRequest(body);
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Post_SelfReferencingSupersededById_RejectedWith404Stealth()
    {
        using var client = CreateSyncClient();
        int id = 600400;
        // SupersededById == Id -> самоссылка (ошибка цикла)
        string body = $"[{{\"id\":{id},\"packageName\":\"SelfRefPkg\",\"sequenceNumber\":1,\"rawSourceName\":\"self.pdf\",\"status\":2,\"publishedAt\":\"2026-11-17T00:00:00Z\",\"supersededById\":{id}}}]";

        var request = CreateSignedRequest(body);
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Post_BatchExceedingMaxLimit_RejectedWith404Stealth()
    {
        using var client = CreateSyncClient();

        // Формируем пакет с 10 001 элементом (> MaxBatchSize = 10 000)
        var oversizedList = new List<object>(10001);
        for (int i = 1; i <= 10001; i++)
        {
            oversizedList.Add(new
            {
                id = i,
                packageName = "LimitTest",
                sequenceNumber = 1,
                rawSourceName = "limit.pdf",
                status = 1,
                publishedAt = "2026-11-17T00:00:00Z"
            });
        }

        string oversizedBody = JsonSerializer.Serialize(oversizedList);
        var request = CreateSignedRequest(oversizedBody);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // =========================================================================
    // 6. Инвариант Soft-Delete и статус Canceled (4)
    // =========================================================================

    [Fact]
    public async Task SoftDelete_CanceledVersion_DoesNotReactivateObsoleteVersion()
    {
        using var client = CreateSyncClient();

        int v1Id = 600501;
        int v2Id = 600502;

        // Шаг 1: Синхронизируем ревизию 1 (Actual)
        var batch1 = new List<SyncVersionItemDto>
        {
            new()
            {
                Id = v1Id,
                PackageName = "Комплект КЖ-42 Опоры",
                SequenceNumber = 1,
                RawSourceName = "600501_v1.pdf",
                Status = (int)PublicVersionStatus.Actual,
                PublishedAt = DateTime.UtcNow.AddDays(-2)
            }
        };
        var res1 = await client.SendAsync(CreateSignedRequest(JsonSerializer.Serialize(batch1)));
        Assert.Equal(HttpStatusCode.OK, res1.StatusCode);

        // Шаг 2: Синхронизируем ревизию 2 (Actual), ревизия 1 становится Obsolete
        var batch2 = new List<SyncVersionItemDto>
        {
            new()
            {
                Id = v1Id,
                PackageName = "Комплект КЖ-42 Опоры",
                SequenceNumber = 1,
                RawSourceName = "600501_v1.pdf",
                Status = (int)PublicVersionStatus.Obsolete,
                PublishedAt = DateTime.UtcNow.AddDays(-2),
                ObsoletedAt = DateTime.UtcNow.AddDays(-1),
                SupersededById = v2Id
            },
            new()
            {
                Id = v2Id,
                PackageName = "Комплект КЖ-42 Опоры",
                SequenceNumber = 2,
                RawSourceName = "600502_v2.pdf",
                Status = (int)PublicVersionStatus.Actual,
                PublishedAt = DateTime.UtcNow.AddDays(-1)
            }
        };
        var res2 = await client.SendAsync(CreateSignedRequest(JsonSerializer.Serialize(batch2)));
        Assert.Equal(HttpStatusCode.OK, res2.StatusCode);

        // Шаг 3: Отзываем ревизию 2 -> Canceled (4)
        var batch3 = new List<SyncVersionItemDto>
        {
            new()
            {
                Id = v2Id,
                PackageName = "Комплект КЖ-42 Опоры",
                SequenceNumber = 2,
                RawSourceName = "600502_v2.pdf",
                Status = (int)PublicVersionStatus.Canceled,
                PublishedAt = DateTime.UtcNow.AddDays(-1),
                ObsoletedAt = DateTime.UtcNow,
                Note = "Отозван из производства решением ГИПа"
            }
        };
        var res3 = await client.SendAsync(CreateSignedRequest(JsonSerializer.Serialize(batch3)));
        Assert.Equal(HttpStatusCode.OK, res3.StatusCode);

        // Шаг 4: Проверяем карточку отозванной версии в UI
        var uiResponseV2 = await client.GetAsync($"/v/{v2Id:D6}");
        Assert.Equal(HttpStatusCode.OK, uiResponseV2.StatusCode);
        string v2Html = await uiResponseV2.Content.ReadAsStringAsync();
        string decodedV2 = WebUtility.HtmlDecode(v2Html);

        Assert.Contains("banner--canceled", v2Html);
        Assert.Contains("ОТОЗВАНА / REVOKED", decodedV2);
        Assert.Contains("Работы запрещены!", decodedV2);

        // Шаг 5: Проверяем карточку предыдущей версии 1 в UI
        // ИНВАРИАНТ: Версия 1 НЕ ДОЛЖНА стать "Актуальной"! Она остаётся Obsolete!
        var uiResponseV1 = await client.GetAsync($"/v/{v1Id:D6}");
        Assert.Equal(HttpStatusCode.OK, uiResponseV1.StatusCode);
        string v1Html = await uiResponseV1.Content.ReadAsStringAsync();
        string decodedV1 = WebUtility.HtmlDecode(v1Html);

        Assert.Contains("banner--obsolete", v1Html);
        Assert.Contains("УСТАРЕЛА / OUTDATED", decodedV1);
        Assert.DoesNotContain("banner--actual", v1Html);

        // Шаг 6: Проверяем, что запись физически не удалена из базы (Soft-Delete)
        using var scope = _baseFactory.Services.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IVerificationRepository>();
        var dbV2 = await repo.GetByIdAsync(v2Id);
        Assert.NotNull(dbV2);
        Assert.Equal(PublicVersionStatus.Canceled, dbV2.Status);
    }

    // =========================================================================
    // 7. Red Team Hardening: Security Verifications
    // =========================================================================

    [Fact]
    public async Task Post_InvalidSignature_DoesNotBurnNonce_SubsequentValidRequestSucceeds()
    {
        // Two-phase Nonce verification
        using var client = CreateSyncClient();
        string sharedNonce = "adv01-shared-nonce-32chars-token";
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string body = "[{\"id\":600901,\"packageName\":\"Adv01Pkg\",\"sequenceNumber\":1,\"rawSourceName\":\"adv01.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}]";

        // Попытка 1: Запрос с невалидной подписью (атака с целью сжечь Nonce легитимного отправителя)
        string fakeSig = Convert.ToHexString(new byte[64]);
        var invalidReq = CreateSignedRequest(body, timestamp, sharedNonce, fakeSig);
        var invalidResp = await client.SendAsync(invalidReq);

        // Неавторизованный запрос отвергается со Stealth 404
        Assert.Equal(HttpStatusCode.NotFound, invalidResp.StatusCode);

        // Попытка 2: Легитимный запрос с тем же Nonce и валидной подписью
        var validReq = CreateSignedRequest(body, timestamp, sharedNonce);
        var validResp = await client.SendAsync(validReq);

        // ИНВАРИАНТ Неавторизованный запрос не сжёг Nonce в кэше! Легитимный запрос успешно принят.
        Assert.Equal(HttpStatusCode.OK, validResp.StatusCode);
    }

    [Fact]
    public async Task Post_PayloadExceeding10MB_RejectedWithStealth404()
    {
        // Лимит тела запроса 10 МБ
        using var client = CreateSyncClient();
        string nonce = "adv03-payload-cap-test-32chars-1";
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // 10 MB + 1024 байта
        string hugeBody = new string('A', 10 * 1024 * 1024 + 1024);
        var req = CreateSignedRequest(hugeBody, timestamp, nonce);

        var resp = await client.SendAsync(req);

        // Запрос превышающий 10 МБ отвергается со Stealth 404
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Post_SpoofedHostHeader_FromNonLoopbackRemoteIp_RejectedWithStealth404()
    {
        // Спуфинг заголовка Host: 127.0.0.1 с неавторизованного внешнего IP
        var factory = _baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Sync:RouteToken"] = RouteToken,
                    ["Sync:DcsPublicKey"] = _pubKeyHex,
                    ["Sync:AllowedHosts"] = "127.0.0.1;localhost;sync.internal",
                    ["Sync:AllowedSubnets"] = "10.0.0.0/24"
                });
            });
            builder.ConfigureServices(services =>
            {
                // Эмулируем физическое TCP-подключение с внешнего адреса 198.51.100.42
                services.AddSingleton<IStartupFilter>(new TestRemoteIpStartupFilter(IPAddress.Parse("198.51.100.42")));
            });
        });

        using var client = factory.CreateClient();
        string body = "[{\"id\":600902,\"packageName\":\"Adv02Pkg\",\"sequenceNumber\":1,\"rawSourceName\":\"adv02.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}]";

        var req = CreateSignedRequest(body);
        req.Headers.Host = "127.0.0.1"; // Атакующий подделывает Host: 127.0.0.1

        var resp = await client.SendAsync(req);

        // ИНВАРИАНТ Физический IP не является loopback и не входит в 10.0.0.0/24 -> отказ со Stealth 404
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Post_TrustedSubnetRemoteIp_WithMatchingHost_Allowed()
    {
        // Подключение из доверенной подсети 10.0.0.0/24 с валидным Host
        var factory = _baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Sync:RouteToken"] = RouteToken,
                    ["Sync:DcsPublicKey"] = _pubKeyHex,
                    ["Sync:AllowedHosts"] = "127.0.0.1;localhost;sync.internal",
                    ["Sync:AllowedSubnets"] = "10.0.0.0/24"
                });
            });
            builder.ConfigureServices(services =>
            {
                // Эмулируем физическое подключение из доверенной подсети 10.0.0.15
                services.AddSingleton<IStartupFilter>(new TestRemoteIpStartupFilter(IPAddress.Parse("10.0.0.15")));
            });
        });

        using var client = factory.CreateClient();
        string body = "[{\"id\":600903,\"packageName\":\"Adv02TrustedPkg\",\"sequenceNumber\":1,\"rawSourceName\":\"adv02_ok.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}]";

        var req = CreateSignedRequest(body, targetAuthority: "sync.internal");
        req.Headers.Host = "sync.internal";

        var resp = await client.SendAsync(req);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    // =========================================================================
    // 8. Wave 1 Hardening: L-3, L-7, M-8, L-2, A-7
    // =========================================================================

    [Theory]
    [InlineData("-9223372036854775808")] // long.MinValue (L-3 Math.Abs overflow)
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("9223372036854775807")]  // long.MaxValue
    [InlineData("not-a-number")]
    public async Task Post_ExtremeOrInvalidTimestampHeader_ReturnsStealth404WithoutOverflow(string rawTimestamp)
    {
        using var client = CreateSyncClient();
        string body = "[{\"id\":600950,\"packageName\":\"L3Pkg\",\"sequenceNumber\":1,\"rawSourceName\":\"l3.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}]";

        var req = CreateSignedRequest(body);
        req.Headers.Remove("X-DCS-Timestamp");
        req.Headers.Add("X-DCS-Timestamp", rawTimestamp);

        var resp = await client.SendAsync(req);

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("")]
    [InlineData("localhost;*")]
    [InlineData("sync.internal;*")]
    public async Task Post_WildcardOrEmptyAllowedHosts_StillEnforcesAllowedSubnets(string allowedHosts)
    {
        var factory = _baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Sync:RouteToken"] = RouteToken,
                    ["Sync:DcsPublicKey"] = _pubKeyHex,
                    ["Sync:AllowedHosts"] = allowedHosts,
                    ["Sync:AllowedSubnets"] = "10.0.0.0/24"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new TestRemoteIpStartupFilter(IPAddress.Parse("198.51.100.42")));
            });
        });

        using var client = factory.CreateClient();
        string body = "[{\"id\":600951,\"packageName\":\"L7Pkg\",\"sequenceNumber\":1,\"rawSourceName\":\"l7.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}]";

        var req = CreateSignedRequest(body);
        req.Headers.Host = "any-host.example";

        var resp = await client.SendAsync(req);

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Post_AllowedSubnetsConfigured_NullRemoteIp_RejectedWithStealth404()
    {
        var factory = _baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Sync:RouteToken"] = RouteToken,
                    ["Sync:DcsPublicKey"] = _pubKeyHex,
                    ["Sync:AllowedHosts"] = "*",
                    ["Sync:AllowedSubnets"] = "10.0.0.0/24"
                });
            });
        });

        using var client = factory.CreateClient();
        string body = "[{\"id\":600952,\"packageName\":\"L7NullIpPkg\",\"sequenceNumber\":1,\"rawSourceName\":\"l7_null.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}]";

        var resp = await client.SendAsync(CreateSignedRequest(body));

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Post_WildcardAllowedHosts_TrustedSubnetRemoteIp_Allowed()
    {
        var factory = _baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Sync:RouteToken"] = RouteToken,
                    ["Sync:DcsPublicKey"] = _pubKeyHex,
                    ["Sync:AllowedHosts"] = "*",
                    ["Sync:AllowedSubnets"] = "10.0.0.0/24"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new TestRemoteIpStartupFilter(IPAddress.Parse("10.0.0.25")));
            });
        });

        using var client = factory.CreateClient();
        string body = "[{\"id\":600953,\"packageName\":\"L7OkPkg\",\"sequenceNumber\":1,\"rawSourceName\":\"l7_ok.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}]";

        var req = CreateSignedRequest(body, targetAuthority: "arbitrary-host.local");
        req.Headers.Host = "arbitrary-host.local";

        var resp = await client.SendAsync(req);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Theory]
    [InlineData("UnixSocket", "X-Forwarded-For", "10.0.0.15", HttpStatusCode.OK)]
    [InlineData("UnixSocket", "X-Forwarded-For", "198.51.100.42, 10.0.0.15", HttpStatusCode.OK)]
    [InlineData("UnixSocket", "X-Forwarded-For", "10.0.0.15, 198.51.100.42", HttpStatusCode.NotFound)]
    [InlineData("UnixSocket", "X-Real-IP", "10.0.0.15", HttpStatusCode.OK)]
    [InlineData("UnixSocket", "X-Forwarded-For", "198.51.100.42", HttpStatusCode.NotFound)]
    [InlineData("UnixSocket", "X-Real-IP", "198.51.100.42", HttpStatusCode.NotFound)]
    [InlineData("Dual", "X-Forwarded-For", "10.0.0.15", HttpStatusCode.OK)]
    [InlineData("Dual", "X-Real-IP", "10.0.0.15", HttpStatusCode.OK)]
    [InlineData("Dual", "X-Forwarded-For", "198.51.100.42", HttpStatusCode.NotFound)]
    [InlineData("Dual", "X-Real-IP", "198.51.100.42", HttpStatusCode.NotFound)]
    public async Task Post_UnixSocketAndDualMode_TrustsForwardedHeadersFromLocalSocket(
        string hostingMode,
        string headerName,
        string headerValue,
        HttpStatusCode expectedStatus)
    {
        var factory = _baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Hosting:Mode"] = hostingMode,
                    ["Sync:RouteToken"] = RouteToken,
                    ["Sync:DcsPublicKey"] = _pubKeyHex,
                    ["Sync:AllowedHosts"] = "*",
                    ["Sync:AllowedSubnets"] = "10.0.0.0/24"
                });
            });
        });

        using var client = factory.CreateClient();
        string body = "[{\"id\":600954,\"packageName\":\"UdsPkg\",\"sequenceNumber\":1,\"rawSourceName\":\"uds.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}]";

        var req = CreateSignedRequest(body);
        req.Headers.Add(headerName, headerValue);

        var resp = await client.SendAsync(req);

        Assert.Equal(expectedStatus, resp.StatusCode);
    }

    [Theory]
    [InlineData("UnixSocket")]
    [InlineData("Dual")]
    public async Task Post_UnixSocketAndDualMode_UntrustedTcpClientCannotSpoofForwardedHeaders(string hostingMode)
    {
        var factory = _baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Hosting:Mode"] = hostingMode,
                    ["Sync:RouteToken"] = RouteToken,
                    ["Sync:DcsPublicKey"] = _pubKeyHex,
                    ["Sync:AllowedHosts"] = "*",
                    ["Sync:AllowedSubnets"] = "10.0.0.0/24"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new TestRemoteIpStartupFilter(IPAddress.Parse("198.51.100.42")));
            });
        });

        using var client = factory.CreateClient();
        string body = "[{\"id\":600957,\"packageName\":\"UdsSpoofPkg\",\"sequenceNumber\":1,\"rawSourceName\":\"uds_spoof.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}]";

        var req = CreateSignedRequest(body);
        req.Headers.Add("X-Forwarded-For", "10.0.0.15");
        req.Headers.Add("X-Real-IP", "10.0.0.15");

        var resp = await client.SendAsync(req);

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task MemoryCache_ConfiguredWithSizeLimit_WorksForRepositoryAndRejectsUnsizedEntries()
    {
        using var scope = _baseFactory.Services.CreateScope();
        var cache = scope.ServiceProvider.GetRequiredService<IMemoryCache>();
        var repo = scope.ServiceProvider.GetRequiredService<IVerificationRepository>();

        // 1. DI IMemoryCache enforces SizeLimit (Set without Size must throw)
        Assert.Throws<InvalidOperationException>(() => cache.Set("unsized-test-key", "value"));

        // 2. Repository cache miss (negative cache) and cache hit both set Size=1 cleanly
        var missing = await repo.GetByIdAsync(987654321);
        Assert.Null(missing);

        await repo.UpsertAsync(new PublicVersion
        {
            Id = 600955,
            PackageName = "L2CachePkg",
            SequenceNumber = 1,
            RawSourceName = "l2_cache.pdf",
            IsFolder = false,
            Status = 1,
            PublishedAt = DateTime.UtcNow,
            SyncedAt = DateTime.UtcNow
        });

        var firstRead = await repo.GetByIdAsync(600955);
        var cachedRead = await repo.GetByIdAsync(600955);
        Assert.NotNull(firstRead);
        Assert.NotNull(cachedRead);
        Assert.Equal("L2CachePkg", cachedRead.PackageName);
    }

    [Fact]
    public async Task DatabaseInitializer_OpenConfiguredSqliteConnection_AppliesPragmasAndTimeout()
    {
        string connStr = DatabaseInitializer.BuildConnectionString(_baseFactory.TempDbPath);
        Assert.Contains("Default Timeout=5", connStr, StringComparison.OrdinalIgnoreCase);

        await using var conn = await DatabaseInitializer.OpenConfiguredSqliteConnectionAsync(connStr);

        await using var busyCmd = conn.CreateCommand();
        busyCmd.CommandText = "PRAGMA busy_timeout;";
        long busyTimeout = Convert.ToInt64(await busyCmd.ExecuteScalarAsync());
        Assert.Equal(5000L, busyTimeout);

        await using var syncCmd = conn.CreateCommand();
        syncCmd.CommandText = "PRAGMA synchronous;";
        long synchronous = Convert.ToInt64(await syncCmd.ExecuteScalarAsync());
        Assert.Equal(1L, synchronous); // 1 = NORMAL
    }

    [Theory]
    [InlineData("legacy.internal", HttpStatusCode.OK)]
    [InlineData("evil.external", HttpStatusCode.NotFound)]
    public async Task Post_LegacyApiAllowedHostsKey_RemainsBackwardsCompatible(string hostHeader, HttpStatusCode expectedStatus)
    {
        var factory = _baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Sync:RouteToken"] = RouteToken,
                    ["Sync:DcsPublicKey"] = _pubKeyHex,
                    ["Sync:ApiAllowedHosts"] = "127.0.0.1;legacy.internal"
                });
            });
        });

        using var client = factory.CreateClient();
        string body = "[{\"id\":600956,\"packageName\":\"LegacyKeyPkg\",\"sequenceNumber\":1,\"rawSourceName\":\"legacy.pdf\",\"status\":1,\"publishedAt\":\"2026-11-17T00:00:00Z\"}]";

        var req = CreateSignedRequest(body, targetAuthority: hostHeader);
        req.Headers.Host = hostHeader;

        var resp = await client.SendAsync(req);

        Assert.Equal(expectedStatus, resp.StatusCode);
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
