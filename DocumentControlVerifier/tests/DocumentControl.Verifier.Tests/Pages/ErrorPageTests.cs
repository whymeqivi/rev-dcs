using System.Net;
using DocumentControl.Verifier.Tests.Infrastructure;
using Xunit;

namespace DocumentControl.Verifier.Tests.Pages;

/// <summary>
/// Интеграционные тесты для Razor-страницы обработки ошибок (/error).
///
/// ПАСПОРТ ТЕСТОВ:
/// - GET /error возвращает 200 OK с дружелюбным UI и брендингом.
/// - CWE-209 (Information Disclosure): страница ошибки не раскрывает внутренности системы,
///   трассировку стека, строки подключения или внутренние пути сервера.
/// - Проверка заголовков кэширования: ответ не должен кэшироваться браузером/прокси (no-store).
/// </summary>
[Collection("VerifierIntegrationTests")]
public sealed class ErrorPageTests
{
    private readonly VerifierWebApplicationFactory _factory;

    public ErrorPageTests(VerifierWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Get_ErrorPage_Returns200_WithGenericErrorMessage()
    {
        // Arrange
        var client = _factory.CreateClient();

        // Act
        var response = await client.GetAsync("/error");

        // Assert: HTTP 200 OK
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());

        var html = await response.Content.ReadAsStringAsync();
        var decodedHtml = WebUtility.HtmlDecode(html);

        // Проверяем элементы страницы ошибки
        Assert.Contains("Ошибка сервера", decodedHtml);
        Assert.Contains("Произошла внутренняя ошибка", decodedHtml);
        Assert.Contains("not-found-card", html);
        Assert.Contains("btn-back", html);
        Assert.Contains("← На главную", decodedHtml);
        Assert.Contains("Реестр версий документов", decodedHtml);
        Assert.Contains("Система контроля версий проектной документации", decodedHtml);
        Assert.DoesNotContain("⚠️", decodedHtml);

        // CWE-209: Запрет утечки чувствительной информации
        Assert.DoesNotContain("Exception:", html);
        Assert.DoesNotContain("StackTrace", html);
        Assert.DoesNotContain("Microsoft.Data.Sqlite", html);
        Assert.DoesNotContain("connectionString", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("C:\\Users\\", html);
    }

    [Fact]
    public async Task Get_ErrorPage_HasNoCacheHeaders()
    {
        // Arrange
        var client = _factory.CreateClient();

        // Act
        var response = await client.GetAsync("/error");

        // Assert: [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        var cacheControl = response.Headers.CacheControl;
        Assert.NotNull(cacheControl);
        Assert.True(cacheControl.NoStore);
        Assert.True(cacheControl.NoCache);
    }
}
