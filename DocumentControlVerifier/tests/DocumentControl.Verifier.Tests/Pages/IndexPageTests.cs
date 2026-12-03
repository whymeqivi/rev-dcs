using System.Net;
using DocumentControl.Verifier.Tests.Infrastructure;
using Xunit;

namespace DocumentControl.Verifier.Tests.Pages;

/// <summary>
/// Интеграционные тесты для главной страницы (Index: GET / и POST /).
///
/// ПАСПОРТ ТЕСТОВ:
/// 1) GET / возвращает 200 OK с формой поиска и элементами интерфейса.
/// 2) POST / с валидным ID возвращает 302 Redirect на канонический URL /v/{formattedId}.
/// 3) POST / с невалидным ID возвращает 200 OK с сообщением об ошибке валидации.
/// 4) Защита от XSS (CWE-79): невалидный ввод с HTML-тегами безопасно экранируется Razor.
/// </summary>
[Collection("VerifierIntegrationTests")]
public sealed class IndexPageTests
{
    private readonly VerifierWebApplicationFactory _factory;

    public IndexPageTests(VerifierWebApplicationFactory factory)
    {
        _factory = factory;
    }

    // ================================================================
    // 1. GET / — форма поиска
    // ================================================================

    [Fact]
    public async Task Get_Root_Returns200_WithSearchForm()
    {
        // Arrange
        var client = _factory.CreateClient();

        // Act
        var response = await client.GetAsync("/");

        // Assert: HTTP 200 OK и Content-Type text/html
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());

        var html = await response.Content.ReadAsStringAsync();
        var decodedHtml = WebUtility.HtmlDecode(html);

        // Проверяем элементы формы поиска
        Assert.Contains("Реестр версий документов", decodedHtml);
        Assert.Contains("Проверить версию", decodedHtml);
        Assert.Contains("<form method=\"post\" action=\"/\"", html);
        Assert.Contains("name=\"drawingId\"", html);
        Assert.Contains("id=\"drawingId\"", html);
        Assert.Contains("placeholder=\"Например: 000045\"", decodedHtml);
        Assert.Contains("Проверить →", decodedHtml);
        Assert.Contains("inputmode=\"numeric\"", html);
        Assert.Contains("maxlength=\"20\"", html);
        Assert.Contains("autocomplete=\"off\"", html);
        Assert.Contains("novalidate", html);
        Assert.Contains("Система контроля версий проектной документации", decodedHtml);
        Assert.DoesNotContain("📋", decodedHtml);
    }

    // ================================================================
    // 2. POST / с валидным ID — 302 Redirect на /v/{formattedId}
    // ================================================================

    [Theory]
    [InlineData("000045",  "/v/000045")]
    [InlineData("45",      "/v/000045")]
    [InlineData("#000045", "/v/000045")]
    [InlineData("# 000045","/v/000045")]
    [InlineData(" # 45 ",  "/v/000045")]
    [InlineData("1",       "/v/000001")]
    [InlineData("000001",  "/v/000001")]
    [InlineData("999999",  "/v/999999")]
    [InlineData("1000000", "/v/1000000")]
    public async Task Post_ValidDrawingId_Redirects302_ToTargetUrl(string inputId, string expectedLocation)
    {
        // Arrange: клиент с AllowAutoRedirect=false для проверки 302
        var client = _factory.CreateNoRedirectClient();
        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("drawingId", inputId)
        });

        // Act
        var response = await client.PostAsync("/", content);

        // Assert: 302 Found/Redirect и заголовок Location
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.NotNull(response.Headers.Location);
        Assert.Equal(expectedLocation, response.Headers.Location.OriginalString);
    }

    // ================================================================
    // 3. POST / с невалидным ID — 200 OK с сообщением об ошибке
    // ================================================================

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("invalid")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("2147483648")]
    [InlineData("12.5")]
    [InlineData("0x2D")]
    [InlineData("##45")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("45\0evil")]
    [InlineData("' OR 1=1--")]
    public async Task Post_InvalidDrawingId_Returns200_WithValidationErrorMessage(string invalidId)
    {
        // Arrange
        var client = _factory.CreateClient();
        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("drawingId", invalidId)
        });

        // Act
        var response = await client.PostAsync("/", content);

        // Assert: 200 OK (не редирект), страница перерендерена с ошибкой
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var html = await response.Content.ReadAsStringAsync();
        var decodedHtml = WebUtility.HtmlDecode(html);

        Assert.Contains("Неверный формат. Введите положительный номер версии (например: 000045).", decodedHtml);
        Assert.Contains("id-input--error", html);
        Assert.Contains("id=\"input-error\"", html);
        Assert.Contains("role=\"alert\"", html);

        // CWE-79: защита от XSS — вредоносный ввод не должен исполняться как тег
        Assert.DoesNotContain("<script>alert(1)</script>", html);
    }
}
