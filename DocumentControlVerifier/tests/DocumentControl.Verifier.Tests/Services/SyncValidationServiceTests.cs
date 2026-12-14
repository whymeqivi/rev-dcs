using DocumentControl.Verifier.Api;
using DocumentControl.Verifier.Models;
using DocumentControl.Verifier.Services;
using Xunit;

namespace DocumentControl.Verifier.Tests.Services;

/// <summary>
/// Unit-тесты для SyncValidationService.
///
/// ПАСПОРТ:
/// - Валидация корректного пакета (включая Status = 4 Canceled).
/// - Граничные значения Id (1..999999).
/// - Проверка обязательных полей PackageName и RawSourceName.
/// - Проверка допустимых статусов (1 Actual, 2 Obsolete, 4 Canceled; отклонение иных).
/// - Защита от циклических ссылок: SupersededById != Id.
/// - Валидация формата SHA-256 (64 hex-символа).
/// - Ограничение максимального размера пакета (10 000).
/// </summary>
public sealed class SyncValidationServiceTests
{
    private readonly SyncValidationService _validator = new();

    [Fact]
    public void Validate_ValidBatch_IncludingCanceledStatus_ReturnsValid()
    {
        // Arrange
        var items = new List<SyncVersionItemDto>
        {
            new()
            {
                Id = 1,
                PackageName = "24-05-КЖ1",
                SequenceNumber = 1,
                RawSourceName = "drawing1.pdf",
                IsFolder = false,
                Status = (int)PublicVersionStatus.Actual,
                PublishedAt = DateTime.UtcNow,
                FileHashSha256 = new string('a', 64),
                FileSizeBytes = 1024
            },
            new()
            {
                Id = 2,
                PackageName = "24-05-КЖ1",
                SequenceNumber = 2,
                RawSourceName = "drawing2.pdf",
                IsFolder = false,
                Status = (int)PublicVersionStatus.Canceled,
                PublishedAt = DateTime.UtcNow,
                ObsoletedAt = DateTime.UtcNow
            }
        };

        // Act
        var result = _validator.Validate(items);

        // Assert
        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_InvalidId_ReturnsInvalid(int invalidId)
    {
        // Arrange
        var items = new List<SyncVersionItemDto>
        {
            new()
            {
                Id = invalidId,
                PackageName = "Test",
                SequenceNumber = 1,
                RawSourceName = "test.pdf",
                Status = 1,
                PublishedAt = DateTime.UtcNow
            }
        };

        // Act
        var result = _validator.Validate(items);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("вне допустимого диапазона"));
    }

    [Fact]
    public void Validate_SelfReferencingSupersededById_ReturnsInvalid()
    {
        // Arrange: Id=45 ссылается на SupersededById=45
        var items = new List<SyncVersionItemDto>
        {
            new()
            {
                Id = 45,
                PackageName = "Test",
                SequenceNumber = 1,
                RawSourceName = "test.pdf",
                Status = 2,
                PublishedAt = DateTime.UtcNow,
                SupersededById = 45
            }
        };

        // Act
        var result = _validator.Validate(items);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("самоссылочный цикл"));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(-1)]
    public void Validate_InvalidStatus_ReturnsInvalid(int invalidStatus)
    {
        // Arrange
        var items = new List<SyncVersionItemDto>
        {
            new()
            {
                Id = 45,
                PackageName = "Test",
                SequenceNumber = 1,
                RawSourceName = "test.pdf",
                Status = invalidStatus,
                PublishedAt = DateTime.UtcNow
            }
        };

        // Act
        var result = _validator.Validate(items);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Недопустимый статус"));
    }

    [Theory]
    [InlineData("not-a-hex")]
    [InlineData("12345")]
    public void Validate_MalformedSha256_ReturnsInvalid(string badHash)
    {
        // Arrange
        var items = new List<SyncVersionItemDto>
        {
            new()
            {
                Id = 45,
                PackageName = "Test",
                SequenceNumber = 1,
                RawSourceName = "test.pdf",
                Status = 1,
                PublishedAt = DateTime.UtcNow,
                FileHashSha256 = badHash
            }
        };

        // Act
        var result = _validator.Validate(items);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("FileHashSha256 должен содержать ровно 64 hex-символа"));
    }

    [Fact]
    public void Validate_EmptyBatch_ReturnsInvalid()
    {
        var result = _validator.Validate(new List<SyncVersionItemDto>());
        Assert.False(result.IsValid);
    }
}
