using DocumentControl.Verifier.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocumentControl.Verifier.Tests.Infrastructure;

/// <summary>
/// WebApplicationFactory с изолированной временной SQLite БД для интеграционных тестов.
/// Гарантирует изоляцию от production БД и чистую среду для каждого тестового запуска.
/// </summary>
public class VerifierWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string _tempDbPath;

    public VerifierWebApplicationFactory()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"verifier_test_{Guid.NewGuid():N}.db");
    }

    public string TempDbPath => _tempDbPath;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((ctx, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Path"] = _tempDbPath
            });
        });
    }

    /// <summary>
    /// Создает HttpClient с отключенным автоматическим перенаправлением,
    /// чтобы проверять 302 Redirect и заголовок Location.
    /// </summary>
    public HttpClient CreateNoRedirectClient()
    {
        return CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
    }

    /// <summary>
    /// Обеспечивает наличие тестовых данных в изолированной БД.
    /// </summary>
    public async Task EnsureTestDataAsync()
    {
        using var scope = Services.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IVerificationRepository>();

        // Проверяем наличие записи 45 (актуальная)
        var existing45 = await repo.GetByIdAsync(45);
        if (existing45 is null)
        {
            await repo.UpsertAsync(new PublicVersion
            {
                Id = 45,
                PackageName = "DEMO-PKG-01",
                SequenceNumber = 2,
                RawSourceName = "DEMO-02-КЖ_Лист_2.pdf",
                IsFolder = false,
                Status = 1, // Actual
                PublishedAt = new DateTime(2026, 11, 11, 15, 41, 16, DateTimeKind.Utc),
                FileSizeBytes = 2481920,
                FileHashSha256 = "b7a2d89f1c4e7f3b5e9a2d89f1c4e7f3b5e9a2d89f1c4e7f3b5e9a2d89f1c4e7",
                Note = "Тестовая актуальная версия",
                SyncedAt = DateTime.UtcNow
            });
        }

        // Проверяем наличие записи 44 (аннулированная, заменена на 45)
        var existing44 = await repo.GetByIdAsync(44);
        if (existing44 is null)
        {
            await repo.UpsertAsync(new PublicVersion
            {
                Id = 44,
                PackageName = "DEMO-PKG-01",
                SequenceNumber = 1,
                RawSourceName = "DEMO-01-АР_Лист_1.pdf",
                IsFolder = false,
                Status = 2, // Obsolete
                PublishedAt = new DateTime(2026, 11, 11, 10, 26, 59, DateTimeKind.Utc),
                ObsoletedAt = new DateTime(2026, 11, 11, 15, 41, 49, DateTimeKind.Utc),
                SupersededById = 45,
                FileSizeBytes = 1245600,
                FileHashSha256 = "a1b2c3d4e5f60718293a4b5c6d7e8f90123456789abcdef0123456789abcdef0",
                SyncedAt = DateTime.UtcNow
            });
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && File.Exists(_tempDbPath))
        {
            try
            {
                File.Delete(_tempDbPath);
            }
            catch
            {
                // Игнорируем блокировку файла при закрытии процесса
            }
        }
    }
}
