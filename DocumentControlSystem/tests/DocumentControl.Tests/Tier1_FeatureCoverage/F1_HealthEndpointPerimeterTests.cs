using System.Net;
using System.Net.Http.Json;
using DocumentControl.Tests.Harness;
using DocumentControl.Verifier.Api;

namespace DocumentControl.Tests.Tier1_FeatureCoverage;

public class F1_HealthEndpointPerimeterTests
{
    [Fact]
    public async Task T1_F1_01_HealthProbe_AllowedLocalhost_Returns200()
    {
        using var factory = new VerifierTestFactory();
        var client = factory.CreateClient();

        var response = await client.GetAsync($"/api/v1/health-{factory.HealthRouteToken}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var health = await response.Content.ReadFromJsonAsync<HealthResponseDto>();
        Assert.NotNull(health);
        Assert.Equal("Healthy", health.Status);
        Assert.Equal("1.0.0", health.Version);
        Assert.True(health.RecordCount >= 0);
    }

    [Fact]
    public async Task T1_F1_02_HealthProbe_DisallowedHost_Returns404Stealth()
    {
        using var factory = new VerifierTestFactory();
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/health-{factory.HealthRouteToken}");
        request.Headers.Host = "evil-external-domain.com";

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        string body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Healthy", body);
    }

    [Fact]
    public async Task T1_F1_03_HealthProbe_DisallowedRemoteIp_Returns404Stealth()
    {
        using var factory = new VerifierTestFactory
        {
            RemoteIp = IPAddress.Parse("198.51.100.42")
        };
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/health-{factory.HealthRouteToken}");
        request.Headers.Host = "127.0.0.1";

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task T1_F1_04_HealthProbe_AllowedSubnetIp_Returns200()
    {
        using var factory = new VerifierTestFactory
        {
            AllowedSubnets = "10.200.0.0/16",
            ApiAllowedHosts = "sync.internal",
            RemoteIp = IPAddress.Parse("10.200.5.12")
        };
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/health-{factory.HealthRouteToken}");
        request.Headers.Host = "sync.internal";

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var health = await response.Content.ReadFromJsonAsync<HealthResponseDto>();
        Assert.NotNull(health);
        Assert.Equal("Healthy", health.Status);
    }

    [Fact]
    public async Task T1_F1_05_HealthProbe_PublicUiHost_Returns404Stealth()
    {
        using var factory = new VerifierTestFactory
        {
            ApiAllowedHosts = "127.0.0.1;localhost;sync.internal"
        };
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/health-{factory.HealthRouteToken}");
        request.Headers.Host = "verifier.company.com";

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
