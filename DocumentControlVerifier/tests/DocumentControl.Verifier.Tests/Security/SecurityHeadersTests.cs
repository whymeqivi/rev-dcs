using System.Net;
using DocumentControl.Verifier.Tests.Infrastructure;
using Xunit;

namespace DocumentControl.Verifier.Tests.Security;

/// <summary>
/// Интеграционные тесты для проверки заголовков безопасности (Security Headers).
///
/// ПАСПОРТ ТЕСТОВ:
/// Проверяет наличие и корректность заголовков безопасности на ВСЕХ типах ответов:
/// - X-Frame-Options: DENY (защита от Clickjacking, CWE-1021)
/// - X-Content-Type-Options: nosniff (защита от MIME confusion / sniffing, CWE-430)
/// - Referrer-Policy: no-referrer (защита от утечки URL при переходах)
/// - Content-Security-Policy: default-src 'self'; script-src 'none'; ... (защита от XSS, CWE-79)
///
/// Охватываемые маршруты и HTTP-статусы:
/// 1) GET / (200 OK)
/// 2) POST / с валидным ID (302 Redirect)
/// 3) POST / с невалидным ID (200 OK)
/// 4) GET /v/000045 (200 OK)
/// 5) GET /v/999998 (404 Not Found)
/// 6) GET /v/invalid (400 Bad Request)
/// 7) GET /error (200 OK)
/// 8) GET /css/site.css (статический файл)
/// </summary>
[Collection("VerifierIntegrationTests")]
public sealed class SecurityHeadersTests
{
    private readonly VerifierWebApplicationFactory _factory;

    public SecurityHeadersTests(VerifierWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/v/000045")]
    [InlineData("/v/999998")]
    [InlineData("/v/invalid")]
    [InlineData("/error")]
    [InlineData("/css/site.css")]
    public async Task Get_Endpoints_HaveAllRequiredSecurityHeaders(string path)
    {
        // Arrange
        await _factory.EnsureTestDataAsync();
        var client = _factory.CreateClient();

        // Act
        var response = await client.GetAsync(path);

        // Assert: проверка обязательных заголовков безопасности
        AssertSecurityHeaders(response);
    }

    [Fact]
    public async Task Post_ValidDrawingId_RedirectResponse_HasSecurityHeaders()
    {
        // Arrange: 302 Redirect ответ
        var client = _factory.CreateNoRedirectClient();
        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("drawingId", "000045")
        });

        // Act
        var response = await client.PostAsync("/", content);

        // Assert: 302 Found должен содержать все security заголовки
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        AssertSecurityHeaders(response);
    }

    [Fact]
    public async Task Post_InvalidDrawingId_ErrorResponse_HasSecurityHeaders()
    {
        // Arrange: 200 OK с ошибкой валидации
        var client = _factory.CreateClient();
        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("drawingId", "invalid_id")
        });

        // Act
        var response = await client.PostAsync("/", content);

        // Assert: 200 OK ответ должен содержать все security заголовки
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertSecurityHeaders(response);
    }

    [Fact]
    public async Task ContentSecurityPolicy_StrictDirectives_Verified()
    {
        // Arrange
        var client = _factory.CreateClient();

        // Act
        var response = await client.GetAsync("/");

        // Assert
        Assert.True(response.Headers.Contains("Content-Security-Policy"), "CSP заголовок должен присутствовать.");
        string csp = string.Join(" ", response.Headers.GetValues("Content-Security-Policy"));

        // CWE-79: запрет выполнения скриптов (script-src 'none')
        Assert.Contains("script-src 'none'", csp);

        // Разрешены ресурсы только со своего origin (default-src 'self')
        Assert.Contains("default-src 'self'", csp);

        // CWE-1021: запрет встраивания во фреймы (frame-ancestors 'none')
        Assert.Contains("frame-ancestors 'none'", csp);

        // Запрет плагинов (object-src 'none')
        Assert.Contains("object-src 'none'", csp);

        // Стили только со своего origin
        Assert.Contains("style-src 'self'", csp);

        // Никаких внешних CDN или 'unsafe-inline' / 'unsafe-eval' для скриптов
        Assert.DoesNotContain("unsafe-inline", csp);
        Assert.DoesNotContain("unsafe-eval", csp);
        Assert.DoesNotContain("https://", csp);
        Assert.DoesNotContain("http://", csp);
    }

    // ================================================================
    // Helper: общая валидация security заголовков
    // ================================================================

    private static void AssertSecurityHeaders(HttpResponseMessage response)
    {
        // 1. X-Frame-Options: DENY (CWE-1021)
        Assert.True(response.Headers.Contains("X-Frame-Options"),
            $"Заголовок X-Frame-Options отсутствует для {response.RequestMessage?.RequestUri}");
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").First());

        // 2. X-Content-Type-Options: nosniff (CWE-430)
        Assert.True(response.Headers.Contains("X-Content-Type-Options"),
            $"Заголовок X-Content-Type-Options отсутствует для {response.RequestMessage?.RequestUri}");
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").First());

        // 3. Referrer-Policy: no-referrer
        Assert.True(response.Headers.Contains("Referrer-Policy"),
            $"Заголовок Referrer-Policy отсутствует для {response.RequestMessage?.RequestUri}");
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").First());

        // 4. Content-Security-Policy (CWE-79)
        Assert.True(response.Headers.Contains("Content-Security-Policy"),
            $"Заголовок Content-Security-Policy отсутствует для {response.RequestMessage?.RequestUri}");
        string csp = string.Join(" ", response.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("default-src 'self'", csp);
        Assert.Contains("script-src 'none'", csp);
    }
}
