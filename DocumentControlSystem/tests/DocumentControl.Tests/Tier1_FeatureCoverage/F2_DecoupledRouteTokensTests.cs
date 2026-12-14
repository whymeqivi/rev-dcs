using System.Net;
using System.Text.Json;
using DocumentControl.Tests.Harness;
using DocumentControl.Verifier.Api;

namespace DocumentControl.Tests.Tier1_FeatureCoverage;

public class F2_DecoupledRouteTokensTests
{
    private const string SampleValidPayload = @"[
        {
            ""id"": 100001,
            ""packageName"": ""Package-A"",
            ""sequenceNumber"": 1,
            ""rawSourceName"": ""drawing.pdf"",
            ""isFolder"": false,
            ""status"": 1,
            ""publishedAt"": ""2026-11-18T10:00:00Z"",
            ""fileHashSha256"": ""e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"",
            ""fileSizeBytes"": 1024
        }
    ]";

    [Fact]
    public async Task T1_F2_01_HealthProbe_ValidHealthToken_Returns200()
    {
        using var factory = new VerifierTestFactory
        {
            RouteToken = "sec-sync-456",
            HealthRouteToken = "hlt-health-123"
        };
        var client = factory.CreateClient();

        var response = await client.GetAsync("/api/v1/health-hlt-health-123");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task T1_F2_02_HealthProbe_UsingSyncRouteToken_Returns404Stealth()
    {
        using var factory = new VerifierTestFactory
        {
            RouteToken = "sec-sync-456",
            HealthRouteToken = "hlt-health-123"
        };
        var client = factory.CreateClient();

        var response = await client.GetAsync("/api/v1/health-sec-sync-456");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task T1_F2_03_SyncEndpoint_UsingHealthRouteToken_Returns404Stealth()
    {
        using var factory = new VerifierTestFactory
        {
            RouteToken = "sec-sync-456",
            HealthRouteToken = "hlt-health-123"
        };
        var client = factory.CreateClient();

        var request = factory.CreateSignedRequest("/api/v1/sync-hlt-health-123", SampleValidPayload);
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task T1_F2_04_SyncEndpoint_ValidSyncRouteToken_Returns200()
    {
        using var factory = new VerifierTestFactory
        {
            RouteToken = "sec-sync-456",
            HealthRouteToken = "hlt-health-123"
        };
        var client = factory.CreateClient();

        var request = factory.CreateSignedRequest("/api/v1/sync-sec-sync-456", SampleValidPayload);
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var content = await response.Content.ReadAsStringAsync();
        var syncResponse = JsonSerializer.Deserialize<SyncResponseDto>(content, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(syncResponse);
        Assert.True(syncResponse.Success);
        Assert.Equal(1, syncResponse.ProcessedCount);
    }

    [Fact]
    public async Task T1_F2_05_RouteTokens_CustomTokensFromConfig_BothIsolated()
    {
        using var factory = new VerifierTestFactory
        {
            RouteToken = "custom-sync-token-999",
            HealthRouteToken = "custom-health-token-888"
        };
        var client = factory.CreateClient();

        // 1. Health with health token -> 200
        var resp1 = await client.GetAsync("/api/v1/health-custom-health-token-888");
        Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);

        // 2. Health with sync token -> 404
        var resp2 = await client.GetAsync("/api/v1/health-custom-sync-token-999");
        Assert.Equal(HttpStatusCode.NotFound, resp2.StatusCode);

        // 3. Sync with sync token -> 200
        var req3 = factory.CreateSignedRequest("/api/v1/sync-custom-sync-token-999", SampleValidPayload);
        var resp3 = await client.SendAsync(req3);
        Assert.Equal(HttpStatusCode.OK, resp3.StatusCode);

        // 4. Sync with health token -> 404
        var req4 = factory.CreateSignedRequest("/api/v1/sync-custom-health-token-888", SampleValidPayload);
        var resp4 = await client.SendAsync(req4);
        Assert.Equal(HttpStatusCode.NotFound, resp4.StatusCode);
    }
}
