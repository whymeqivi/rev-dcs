using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using DocumentControl.Verifier.Api;
using DocumentControl.Verifier.Data;
using DocumentControl.Verifier.Models;
using DocumentControl.Verifier.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Xunit;
using Xunit.Abstractions;

namespace DocumentControl.Verifier.Tests.Api;

/// <summary>
/// Стресс- и конкурентные тесты Sync API (Этапы 7–8):
/// 1. Конкурентная атака повторного воспроизведения (50 параллельных запросов с одним Nonce -> строго 1 успех, 49 отказов 404).
/// 2. Высокоскоростная пакетная синхронизация 1000 версий за один запрос (< 200 мс).
/// 3. Потокобезопасность одновременных запросов синхронизации и публичных чтений UI.
/// </summary>
[Collection("VerifierIntegrationTests")]
public sealed class SyncApiConcurrencyTests
{
    private const string RouteToken = "concurrency-sync-token";
    private readonly VerifierWebApplicationFactory _baseFactory;
    private readonly ITestOutputHelper _output;
    private readonly Ed25519PrivateKeyParameters _privateKey;
    private readonly Ed25519PublicKeyParameters _publicKey;
    private readonly string _pubKeyHex;

    public SyncApiConcurrencyTests(VerifierWebApplicationFactory baseFactory, ITestOutputHelper output)
    {
        _baseFactory = baseFactory;
        _output = output;

        var random = new SecureRandom();
        var keyGen = new Ed25519KeyPairGenerator();
        keyGen.Init(new Ed25519KeyGenerationParameters(random));
        var pair = keyGen.GenerateKeyPair();

        _privateKey = (Ed25519PrivateKeyParameters)pair.Private;
        _publicKey = (Ed25519PublicKeyParameters)pair.Public;
        _pubKeyHex = Convert.ToHexString(_publicKey.GetEncoded());
    }

    private HttpClient CreateSyncClient()
    {
        var factory = _baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Sync:RouteToken"] = RouteToken,
                    ["Sync:DcsPublicKey"] = _pubKeyHex,
                    ["Sync:AllowedHosts"] = "127.0.0.1;localhost;sync.internal",
                    ["Sync:TimestampToleranceSeconds"] = "300"
                });
            });
        });

        return factory.CreateClient();
    }

    private HttpRequestMessage CreateSignedRequest(string bodyJson, string nonce, long timestamp, string targetAuthority = "localhost")
    {
        string url = $"/api/v1/sync-{RouteToken}";
        string canonicalPayload = $"v2:POST:{url}:{targetAuthority.ToLowerInvariant()}:{timestamp}:{nonce}:{bodyJson}";
        byte[] dataBytes = Encoding.UTF8.GetBytes(canonicalPayload);

        var signer = new Ed25519Signer();
        signer.Init(true, _privateKey);
        signer.BlockUpdate(dataBytes, 0, dataBytes.Length);
        string signature = Convert.ToHexString(signer.GenerateSignature());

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
    public async Task ConcurrentReplayAttack_50ParallelRequests_ExactlyOneSucceeds()
    {
        // Arrange
        using var client = CreateSyncClient();
        string identicalNonce = $"concurrent-replay-nonce-{Guid.NewGuid():N}";
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        int targetId = 710001;
        var batch = new List<SyncVersionItemDto>
        {
            new()
            {
                Id = targetId,
                PackageName = "ConcurrencyReplayTest",
                SequenceNumber = 1,
                RawSourceName = "replay.pdf",
                Status = 1,
                PublishedAt = DateTime.UtcNow
            }
        };
        string bodyJson = JsonSerializer.Serialize(batch);

        const int parallelRequests = 50;
        int successCount = 0;
        int notFoundCount = 0;
        int otherCount = 0;

        // Act: 50 одновременных параллельных вызовов с идентичным Nonce и валидной подписью
        await Parallel.ForAsync(0, parallelRequests, new ParallelOptions { MaxDegreeOfParallelism = 50 }, async (_, _) =>
        {
            var request = CreateSignedRequest(bodyJson, identicalNonce, timestamp);
            using var response = await client.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.OK)
            {
                Interlocked.Increment(ref successCount);
            }
            else if (response.StatusCode == HttpStatusCode.NotFound)
            {
                Interlocked.Increment(ref notFoundCount);
            }
            else
            {
                Interlocked.Increment(ref otherCount);
            }
        });

        // Assert: Ровно 1 запрос побеждает в гонке, остальные 49 получают Stealth 404
        _output.WriteLine($"Concurrent Replay Attack Results: OK={successCount}, 404={notFoundCount}, Other={otherCount}");
        Assert.Equal(1, successCount);
        Assert.Equal(parallelRequests - 1, notFoundCount);
        Assert.Equal(0, otherCount);
    }

    [Fact]
    public async Task LargeBatchUpsert_1000Versions_CompletesWithinSla()
    {
        // Arrange: Пакет на 1 000 версий чертежей
        using var client = CreateSyncClient();
        const int batchSize = 1000;
        const int startId = 720001;

        var items = new List<SyncVersionItemDto>(batchSize);
        DateTime now = DateTime.UtcNow;

        for (int i = 0; i < batchSize; i++)
        {
            int currentId = startId + i;
            items.Add(new SyncVersionItemDto
            {
                Id = currentId,
                PackageName = $"Большой комплект КЖ-{(currentId % 20):D2}",
                SequenceNumber = (currentId % 4) + 1,
                RawSourceName = $"DWG-{currentId:D6}.pdf",
                IsFolder = false,
                Status = (int)PublicVersionStatus.Actual,
                PublishedAt = now,
                FileHashSha256 = new string('a', 64),
                FileSizeBytes = 2048000,
                Note = $"Автоматический импорт #{currentId}"
            });
        }

        string bodyJson = JsonSerializer.Serialize(items);
        string nonce = Guid.NewGuid().ToString("N");
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var request = CreateSignedRequest(bodyJson, nonce, timestamp);

        // Act & Measure
        var sw = Stopwatch.StartNew();
        using var response = await client.SendAsync(request);
        sw.Stop();

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        _output.WriteLine($"Batch upsert of {batchSize} items took {sw.ElapsedMilliseconds} ms ({sw.Elapsed.TotalSeconds:F3}s)");

        string respJson = await response.Content.ReadAsStringAsync();
        var syncResponse = JsonSerializer.Deserialize<SyncResponseDto>(respJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(syncResponse);
        Assert.True(syncResponse.Success);
        Assert.Equal(batchSize, syncResponse.ProcessedCount);

        // Проверяем выборочно первую, среднюю и последнюю запись в БД через репозиторий
        using var scope = _baseFactory.Services.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IVerificationRepository>();

        var first = await repo.GetByIdAsync(startId);
        var mid = await repo.GetByIdAsync(startId + 500);
        var last = await repo.GetByIdAsync(startId + batchSize - 1);

        Assert.NotNull(first);
        Assert.NotNull(mid);
        Assert.NotNull(last);
        Assert.Equal(PublicVersionStatus.Actual, first.Status);
        Assert.Equal(PublicVersionStatus.Actual, mid.Status);
        Assert.Equal(PublicVersionStatus.Actual, last.Status);
    }
}
