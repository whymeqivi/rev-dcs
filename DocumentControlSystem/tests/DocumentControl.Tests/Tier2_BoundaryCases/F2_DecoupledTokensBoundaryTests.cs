using System.Net;
using DocumentControl.Tests.Harness;

namespace DocumentControl.Tests.Tier2_BoundaryCases;

public class F2_DecoupledTokensBoundaryTests
{
    [Fact]
    public async Task T2_F2_01_RouteTokens_EmptyOrBlankRouteTokens_KestrelRejectsGracefully()
    {
        using var factory = new VerifierTestFactory
        {
            HealthRouteToken = "   "
        };
        var client = factory.CreateClient();

        var response = await client.GetAsync("/api/v1/health");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        var responseDefault = await client.GetAsync("/api/v1/health-hlt-default-token");
        Assert.Equal(HttpStatusCode.NotFound, responseDefault.StatusCode);
    }

    [Fact]
    public async Task T2_F2_02_RouteTokens_TokenWithSpecialCharacters_RoutedCorrectly()
    {
        string specialToken = "hlt.v1_alpha-99_prod";
        using var factory = new VerifierTestFactory
        {
            HealthRouteToken = specialToken
        };
        var client = factory.CreateClient();

        var response = await client.GetAsync($"/api/v1/health-{specialToken}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task T2_F2_03_RouteTokens_CaseSensitivityBoundary()
    {
        string upperToken = "hlt-UPPERCASE-123";
        using var factory = new VerifierTestFactory
        {
            HealthRouteToken = upperToken
        };
        var client = factory.CreateClient();

        // ASP.NET Core URL matching is case-insensitive by default in route templates
        var responseUpper = await client.GetAsync($"/api/v1/health-{upperToken}");
        Assert.Equal(HttpStatusCode.OK, responseUpper.StatusCode);

        var responseLower = await client.GetAsync($"/api/v1/health-{upperToken.ToLowerInvariant()}");
        Assert.Equal(HttpStatusCode.OK, responseLower.StatusCode);

        // Altered token returns 404
        var responseAltered = await client.GetAsync("/api/v1/health-hlt-different-123");
        Assert.Equal(HttpStatusCode.NotFound, responseAltered.StatusCode);
    }

    [Fact]
    public async Task T2_F2_04_RouteTokens_TokenPrefixCollision_RejectedWith404()
    {
        using var factory = new VerifierTestFactory
        {
            HealthRouteToken = "sec-token-123"
        };
        var client = factory.CreateClient();

        // Truncated prefix
        var responsePrefix = await client.GetAsync("/api/v1/health-sec-token");
        Assert.Equal(HttpStatusCode.NotFound, responsePrefix.StatusCode);

        // Appended suffix
        var responseSuffix = await client.GetAsync("/api/v1/health-sec-token-123-extra");
        Assert.Equal(HttpStatusCode.NotFound, responseSuffix.StatusCode);
    }

    [Fact]
    public async Task T2_F2_05_RouteTokens_PathTraversalAttemptInToken_Returns404()
    {
        using var factory = new VerifierTestFactory
        {
            HealthRouteToken = "valid-token-789"
        };
        var client = factory.CreateClient();

        var responseTraversal = await client.GetAsync("/api/v1/health-../health-token");
        Assert.Equal(HttpStatusCode.NotFound, responseTraversal.StatusCode);

        var responseEncoded = await client.GetAsync("/api/v1/health-%2e%2e%2fvalid-token-789");
        Assert.Equal(HttpStatusCode.NotFound, responseEncoded.StatusCode);
    }
}
