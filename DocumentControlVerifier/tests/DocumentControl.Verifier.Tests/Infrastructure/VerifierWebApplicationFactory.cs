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
                PackageName = "71",
                SequenceNumber = 2,
                RawSourceName = "С-79-РД-СВСиУ4.14 Оп6С3",
                IsFolder = false,
                Status = 1, // Actual
                PublishedAt = new DateTime(2026, 11, 11, 15, 41, 16, DateTimeKind.Utc),
                FileSizeBytes = 39343778,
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
                PackageName = "71",
                SequenceNumber = 1,
                RawSourceName = "388_21-2-Р-ИС-4.8.6-КЖ4_Изм.1.pdf",
                IsFolder = false,
                Status = 2, // Obsolete
                PublishedAt = new DateTime(2026, 11, 11, 10, 26, 59, DateTimeKind.Utc),
                ObsoletedAt = new DateTime(2026, 11, 11, 15, 41, 49, DateTimeKind.Utc),
                SupersededById = 45,
                FileSizeBytes = 21354990,
                FileHashSha256 = "aa65a4821ecb316231327471fbc545aafc136a5620c1bd3e72efcad2a79ebec6",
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
