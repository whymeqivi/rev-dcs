using System.Net;
using DocumentControl.Tests.Harness;

namespace DocumentControl.Tests.Tier2_BoundaryCases;

public class F1_HealthEndpointBoundaryTests
{
    [Fact]
    public async Task T2_F1_01_HealthProbe_EmptyOrWhitespaceHostHeader_Returns404Stealth()
    {
        using var factory = new VerifierTestFactory();
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/health-{factory.HealthRouteToken}");
        request.Headers.Clear();
        request.Headers.TryAddWithoutValidation("Host", " ");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task T2_F1_02_HealthProbe_HostWithPortMatchingAllowedHost_Returns200()
    {
        using var factory = new VerifierTestFactory
        {
            ApiAllowedHosts = "127.0.0.1;localhost;sync.internal"
        };
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/health-{factory.HealthRouteToken}");
        request.Headers.Host = "localhost:5100";

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task T2_F1_03_HealthProbe_WildcardIpBoundary_JustOutsideSubnet_Returns404()
    {
        using var factory = new VerifierTestFactory
        {
            AllowedSubnets = "10.0.0.0/24",
            ApiAllowedHosts = "sync.internal",
            RemoteIp = IPAddress.Parse("10.0.1.1") // Off by one in 3rd octet
        };
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/health-{factory.HealthRouteToken}");
        request.Headers.Host = "sync.internal";

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task T2_F1_04_HealthProbe_IPv6LoopbackAddress_Returns200()
    {
        using var factory = new VerifierTestFactory
        {
            RemoteIp = IPAddress.IPv6Loopback // ::1
        };
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/health-{factory.HealthRouteToken}");
        request.Headers.Host = "localhost";

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task T2_F1_05_HealthProbe_MultipleHostHeadersOrSpoofedXForwardedFor_Returns404()
    {
        using var factory = new VerifierTestFactory
        {
            RemoteIp = IPAddress.Parse("203.0.113.195") // Untrusted external IP
        };
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/health-{factory.HealthRouteToken}");
        request.Headers.Host = "127.0.0.1";
        request.Headers.Add("X-Forwarded-For", "127.0.0.1");
        request.Headers.Add("X-Real-IP", "127.0.0.1");

        var response = await client.SendAsync(request);

        // Security perimeter must evaluate the physical socket connection IP, ignoring spoofed headers
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
