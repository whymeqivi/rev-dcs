using System.Text.RegularExpressions;
using DocumentControl.Verifier.Api;
using DocumentControl.Verifier.Data;
using DocumentControl.Verifier.Models;

namespace DocumentControl.Verifier.Services;

/// <summary>
/// Результат валидации запроса синхронизации.
/// </summary>
public sealed class SyncValidationResult
{
    public bool IsValid => Errors.Count == 0;
    public List<string> Errors { get; } = new();

    public static SyncValidationResult Success() => new();
    public static SyncValidationResult Failure(params string[] errors)
    {
        var res = new SyncValidationResult();
        res.Errors.AddRange(errors);
        return res;
    }
}

/// <summary>
/// Сервис валидации входных данных Sync API.
///
/// ПАСПОРТ:
/// - CWE-20 (Improper Input Validation): строгая валидация всех полей DTO до попадания в базу данных.
/// - CWE-400 (Uncontrolled Resource Consumption): ограничение максимального размера пакета (до 10 000 элементов).
/// - Защита от циклических ссылок: SupersededById != Id.
/// - Граничные значения Id: строго в диапазоне 1..999 999.
/// </summary>
public sealed class SyncValidationService
{
    public const int MaxBatchSize = 10000;
    private static readonly Regex Sha256Regex = new(@"^[a-fA-F0-9]{64}$", RegexOptions.Compiled);

    public SyncValidationResult Validate(IReadOnlyList<SyncVersionItemDto>? items)
    {
        var result = new SyncValidationResult();

        if (items is null || items.Count == 0)
        {
            result.Errors.Add("Пакет синхронизации не может быть пустым.");
            return result;
        }

        if (items.Count > MaxBatchSize)
        {
            result.Errors.Add($"Превышен максимальный размер пакета ({items.Count} > {MaxBatchSize}).");
            return result;
        }

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            string prefix = $"Элемент #{i + 1} (Id={item.Id}): ";

            // 1. Границы Id [1..999999]
            if (item.Id < DrawingIdParser.MinId || item.Id > DrawingIdParser.MaxId)
            {
                result.Errors.Add($"{prefix}Номер чертежа Id={item.Id} вне допустимого диапазона [{DrawingIdParser.MinId}..{DrawingIdParser.MaxId}].");
            }

            // 2. Имя комплекта
            if (string.IsNullOrWhiteSpace(item.PackageName))
            {
                result.Errors.Add($"{prefix}Поле PackageName обязательно для заполнения.");
            }
            else if (item.PackageName.Length > 500)
            {
                result.Errors.Add($"{prefix}Длина PackageName не должна превышать 500 символов.");
            }

            // 3. Порядковый номер версии
            if (item.SequenceNumber < 1)
            {
                result.Errors.Add($"{prefix}SequenceNumber должен быть >= 1.");
            }

            // 4. Имя источника
            if (string.IsNullOrWhiteSpace(item.RawSourceName))
            {
                result.Errors.Add($"{prefix}Поле RawSourceName обязательно для заполнения.");
            }
            else if (item.RawSourceName.Length > 500)
            {
                result.Errors.Add($"{prefix}Длина RawSourceName не должна превышать 500 символов.");
            }

            // 5. Статус версии (1=Actual, 2=Obsolete, 4=Canceled)
            if (!Enum.IsDefined(typeof(PublicVersionStatus), item.Status))
            {
                result.Errors.Add($"{prefix}Недопустимый статус {item.Status}. Разрешены: 1 (Actual), 2 (Obsolete), 4 (Canceled).");
            }

            // 6. Защита от самоссылки и границы SupersededById
            if (item.SupersededById.HasValue)
            {
                if (item.SupersededById.Value == item.Id)
                {
                    result.Errors.Add($"{prefix}SupersededById не может ссылаться на самого себя (самоссылочный цикл).");
                }
                else if (item.SupersededById.Value < DrawingIdParser.MinId || item.SupersededById.Value > DrawingIdParser.MaxId)
                {
                    result.Errors.Add($"{prefix}SupersededById={item.SupersededById.Value} вне диапазона [{DrawingIdParser.MinId}..{DrawingIdParser.MaxId}].");
                }
            }

            // 7. Контрольная сумма SHA-256
            if (!string.IsNullOrWhiteSpace(item.FileHashSha256))
            {
                if (!Sha256Regex.IsMatch(item.FileHashSha256.Trim()))
                {
                    result.Errors.Add($"{prefix}FileHashSha256 должен содержать ровно 64 hex-символа.");
                }
            }

            // 8. Размер файла
            if (item.FileSizeBytes.HasValue && item.FileSizeBytes.Value < 0)
            {
                result.Errors.Add($"{prefix}FileSizeBytes не может быть отрицательным.");
            }

            // 9. Примечание
            if (item.Note is not null && item.Note.Length > 500)
            {
                result.Errors.Add($"{prefix}Длина Note не должна превышать 500 символов.");
            }
        }

        return result;
    }

    /// <summary>
    /// Преобразует проверенный DTO в доменную сущность PublicVersion.
    /// </summary>
    public static PublicVersion ToEntity(SyncVersionItemDto dto, DateTime syncedAt)
    {
        return new PublicVersion
        {
            Id = dto.Id,
            PackageName = dto.PackageName.Trim(),
            SequenceNumber = dto.SequenceNumber,
            RawSourceName = dto.RawSourceName.Trim(),
            IsFolder = dto.IsFolder,
            Status = dto.Status,
            PublishedAt = dto.PublishedAt.ToUniversalTime(),
            ObsoletedAt = dto.ObsoletedAt?.ToUniversalTime(),
            SupersededById = dto.SupersededById,
            FileHashSha256 = string.IsNullOrWhiteSpace(dto.FileHashSha256) ? null : dto.FileHashSha256.Trim().ToLowerInvariant(),
            FileSizeBytes = dto.FileSizeBytes,
            Note = string.IsNullOrWhiteSpace(dto.Note) ? null : dto.Note.Trim(),
            SyncedAt = syncedAt
        };
    }
}
