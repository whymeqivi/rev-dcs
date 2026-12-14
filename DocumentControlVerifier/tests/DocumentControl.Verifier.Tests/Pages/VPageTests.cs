using System.Net;
using DocumentControl.Verifier.Tests.Infrastructure;
using Xunit;

namespace DocumentControl.Verifier.Tests.Pages;

/// <summary>
/// Интеграционные тесты для Razor-страницы карточки чертежа (/v/{id}).
///
/// ПАСПОРТ ТЕСТОВ:
/// 4) GET /v/000045 возвращает 200 OK с карточкой актуального чертежа.
/// 5) GET /v/999998 (несуществующий) возвращает 404 с кастомной карточкой "не найден".
/// 6) GET /v/invalid возвращает 400 Bad Request при невалидном формате id.
/// Дополнительно:
/// - GET /v/45 (без ведущих нулей) возвращает 200 OK с нормализацией до #000045.
/// - GET /v/000044 (аннулированный) возвращает 200 OK с предупреждением и ссылкой на замену.
/// - CWE-200: 404 страница не раскрывает внутренности сервера или БД.
/// - CWE-20: Path traversal и инъекции в route-параметре отклоняются со статусом 400.
/// </summary>
[Collection("VerifierIntegrationTests")]
public sealed class VPageTests
{
    private readonly VerifierWebApplicationFactory _factory;

    public VPageTests(VerifierWebApplicationFactory factory)
    {
        _factory = factory;
    }

    // ================================================================
    // 4. GET /v/000045 — 200 OK с карточкой чертежа
    // ================================================================

    [Fact]
    public async Task Get_ValidExistingDrawingId_Returns200_WithDrawingCard()
    {
        // Arrange
        await _factory.EnsureTestDataAsync();
        var client = _factory.CreateClient();

        // Act
        var response = await client.GetAsync("/v/000045");

        // Assert: HTTP 200 OK
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());

        var html = await response.Content.ReadAsStringAsync();
        var decodedHtml = WebUtility.HtmlDecode(html);

        // Проверяем элементы карточки версии
        Assert.Contains("Версия 000045", decodedHtml);
        Assert.Contains("version-card", html);
        Assert.Contains("banner--actual", html);
        Assert.Contains("АКТУАЛЬНА / ACTUAL", decodedHtml);
        Assert.DoesNotContain("✅", decodedHtml);
        Assert.Contains("Комплект", decodedHtml);
        Assert.Contains("DEMO-PKG-01", decodedHtml);
        Assert.Contains("DEMO-02-КЖ_Лист_2.pdf", decodedHtml);
        Assert.Contains("Дата публикации", decodedHtml);
        Assert.Contains("Данные актуальны на", decodedHtml);
        Assert.Contains("← Проверить другую", decodedHtml);

        // Проверяем cache-busting таблицы стилей (?v=...), SVG-шеврон спойлера и вынос примечания в отдельный баннер после карточки
        Assert.Contains("/css/site.css?v=", html);
        Assert.Contains("details-chevron", html);
        Assert.Contains("note-banner", html);
        Assert.Contains("Примечание", decodedHtml);
        Assert.Contains("Тестовая актуальная версия", decodedHtml);

        int detailsEndIndex = html.IndexOf("</details>", StringComparison.Ordinal);
        int cardCloseIndex = html.IndexOf("</div>", detailsEndIndex, StringComparison.Ordinal);
        int noteBannerIndex = html.IndexOf("class=\"note-banner\"", StringComparison.Ordinal);
        Assert.True(detailsEndIndex > 0 && cardCloseIndex > detailsEndIndex && noteBannerIndex > cardCloseIndex,
            "Баннер примечания должен располагаться вне .version-card (ниже основной карточки).");
    }

    [Fact]
    public async Task Get_ShortDrawingId_NormalizesAndReturns200_WithDrawingCard()
    {
        // Arrange: запрос без ведущих нулей /v/45
        await _factory.EnsureTestDataAsync();
        var client = _factory.CreateClient();

        // Act
        var response = await client.GetAsync("/v/45");

        // Assert: парсер нормализует 45 до 000045 и возвращает карточку
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        var decodedHtml = WebUtility.HtmlDecode(html);

        Assert.Contains("Версия 000045", decodedHtml);
        Assert.Contains("banner--actual", html);
        Assert.Contains("АКТУАЛЬНА / ACTUAL", decodedHtml);
    }

    [Fact]
    public async Task Get_ObsoleteDrawing_Returns200_WithObsoleteBannerAndSupersededLink()
    {
        // Arrange: чертёж 44 — аннулирован, заменен на 45
        await _factory.EnsureTestDataAsync();
        var client = _factory.CreateClient();

        // Act
        var response = await client.GetAsync("/v/000044");

        // Assert: HTTP 200 OK
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var html = await response.Content.ReadAsStringAsync();
        var decodedHtml = WebUtility.HtmlDecode(html);

        Assert.Contains("Версия 000044", decodedHtml);
        Assert.Contains("banner--obsolete", html);
        Assert.Contains("УСТАРЕЛА / OUTDATED", decodedHtml);
        Assert.DoesNotContain("🚫", decodedHtml);
        Assert.DoesNotContain("⚠️", decodedHtml);
        Assert.DoesNotContain("#000045", decodedHtml);
        Assert.Contains("Данная версия <strong>устарела</strong>", decodedHtml);
        Assert.Contains("Дата замены", decodedHtml);
        Assert.Contains("Заменена на", decodedHtml);
        Assert.Contains("/v/000045", html);
    }

    // ================================================================
    // 5. GET /v/999998 (not found) — 404 с кастомной карточкой
    // ================================================================

    [Fact]
    public async Task Get_NonExistentDrawingId_Returns404_WithCustomNotFoundCard()
    {
        // Arrange
        var client = _factory.CreateClient();

        // Act
        var response = await client.GetAsync("/v/999998");

        // Assert: HTTP 404 NotFound
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());

        var html = await response.Content.ReadAsStringAsync();
        var decodedHtml = WebUtility.HtmlDecode(html);

        // Кастомная страница 404 с карточкой и брендингом
        Assert.Contains("not-found-card", html);
        Assert.Contains("Версия не найдена", decodedHtml);
        Assert.DoesNotContain("❓", decodedHtml);
        Assert.Contains("999998", decodedHtml);
        Assert.Contains("отсутствует в реестре", decodedHtml);
        Assert.Contains("btn-back", html);
        Assert.Contains("← Проверить другой номер", decodedHtml);

        // CWE-200: не должно быть внутренних путей, стек-трейсов или SQL
        Assert.DoesNotContain("Exception", html);
        Assert.DoesNotContain("StackTrace", html);
        Assert.DoesNotContain("SELECT", html);
    }

    // ================================================================
    // 6. GET /v/invalid — 400 Bad Request
    // ================================================================

    [Theory]
    [InlineData("invalid")]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("2147483648")]
    [InlineData("12.5")]
    [InlineData("0x2D")]
    [InlineData("12 34")]
    [InlineData("##45")]
    [InlineData("../../../etc/passwd")]
    [InlineData("<script>alert(1)</script>")]
    public async Task Get_InvalidDrawingId_Returns400BadRequest(string invalidId)
    {
        // Arrange
        var client = _factory.CreateClient();

        // Act: отправляем GET с невалидным route-параметром (экранируем спецсимволы в URL)
        string encoded = Uri.EscapeDataString(invalidId);
        var response = await client.GetAsync($"/v/{encoded}");

        // Assert: HTTP 400 Bad Request
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        var decodedBody = WebUtility.HtmlDecode(body);
        Assert.Contains("Неверный формат номера версии.", decodedBody);
    }
}
