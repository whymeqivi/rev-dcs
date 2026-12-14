namespace DocumentControl.Application.Options;

/// <summary>
/// Режим позиционирования QR-кода на чертеже.
/// </summary>
public enum StampPositioningMode
{
    /// <summary>Интеллектуальный поиск основной надписи (штампа) по ключевым словам.</summary>
    SmartDetect = 0,

    /// <summary>Геометрический расчёт по ГОСТ от правого нижнего края листа.</summary>
    GostDefault = 1,

    /// <summary>Фиксированные ручные координаты из конфигурации.</summary>
    Manual = 2
}

/// <summary>
/// Оформление центральной плашки QR-кода.
/// </summary>
public enum QrBadgeType
{
    /// <summary>Классический чистый QR-код без центральной плашки.</summary>
    None = 0,

    /// <summary>В центре выводится только номер версии (например, #000008).</summary>
    IdOnly = 1,

    /// <summary>В центре выводится только текст организации (например, DCS).</summary>
    TextOnly = 2,

    /// <summary>В центре выводится текст организации и номер версии (например, DCS / 000008).</summary>
    TextAndId = 3
}

/// <summary>
/// Страницы документа, на которые наносится QR-код.
/// </summary>
public enum StampTargetPages
{
    /// <summary>Наносить на все страницы документа.</summary>
    All = 0,

    /// <summary>Наносить только на первую страницу (титул / общие данные).</summary>
    FirstOnly = 1,

    /// <summary>Наносить на все страницы, кроме первой (титула).</summary>
    WithoutFirst = 2,

    /// <summary>Наносить на указанный диапазон страниц (например, 1-All, 2-5, 1, 3-5).</summary>
    Range = 3
}

/// <summary>
/// Настройки нанесения штампа и QR-кода на чертежи (секция "StampOptions" в appsettings.json).
/// </summary>
public sealed class StampOptions
{
    public const string SectionName = "StampOptions";

    /// <summary>Режим позиционирования (SmartDetect, GostDefault, Manual).</summary>
    public StampPositioningMode PositioningMode { get; set; } = StampPositioningMode.SmartDetect;

    /// <summary>Тип центральной плашки QR-кода (None, IdOnly, TextOnly, TextAndId).</summary>
    public QrBadgeType BadgeType { get; set; } = QrBadgeType.None;

    /// <summary>Текст организации для центральной плашки (по умолчанию DCS).</summary>
    public string BadgeText { get; set; } = "DCS";

    /// <summary>Максимальный (стандартный) размер QR-кода на листе в миллиметрах (по умолчанию 20 мм).</summary>
    public float MaxQrSizeMm { get; set; } = 20.0f;

    /// <summary>Минимальный размер QR-кода при адаптивном уменьшении в миллиметрах (по умолчанию 12 мм).</summary>
    public float MinQrSizeMm { get; set; } = 12.0f;

    /// <summary>Физический размер QR-кода для обратной совместимости (псевдоним для MaxQrSizeMm).</summary>
    public float QrSizeMm
    {
        get => MaxQrSizeMm;
        set => MaxQrSizeMm = value;
    }

    /// <summary>Уровень коррекции ошибок QR (L, M, Q, H). При наличии бейджа автоматически форсируется H.</summary>
    public string EccLevel { get; set; } = "H";

    /// <summary>Целевые страницы для штампования (All, FirstOnly, WithoutFirst, Range).</summary>
    public StampTargetPages TargetPages { get; set; } = StampTargetPages.All;

    /// <summary>Диапазон страниц для режима Range (например: "1-All", "2-10", "1, 3-5").</summary>
    public string PageRange { get; set; } = "1-All";

    /// <summary>Базовый URL для верификации (например: "https://verify.site/v/"). Если пустой, в QR пишется formattedId.</summary>
    public string VerificationBaseUrl { get; set; } = string.Empty;

    /// <summary>Смещение по X в миллиметрах относительно точки привязки.</summary>
    public float OffsetXMm { get; set; } = 0.0f;

    /// <summary>Смещение по Y в миллиметрах относительно точки привязки.</summary>
    public float OffsetYMm { get; set; } = 0.0f;

    /// <summary>Ручные координаты X (в пунктах) для формата А4 при режиме Manual.</summary>
    public float ManualA4X { get; set; } = 518.5f;

    /// <summary>Ручные координаты Y (в пунктах) для формата А4 при режиме Manual.</summary>
    public float ManualA4Y { get; set; } = 133.0f;

    /// <summary>
    /// Проверяет, входит ли указанный номер страницы в целевые страницы для штампования.
    /// </summary>
    public bool IsPageTargeted(int pageNumber, int totalPages)
    {
        return TargetPages switch
        {
            StampTargetPages.All => true,
            StampTargetPages.FirstOnly => pageNumber == 1,
            StampTargetPages.WithoutFirst => pageNumber > 1,
            StampTargetPages.Range => ParsePageRange(PageRange, pageNumber, totalPages),
            _ => true
        };
    }

    private static bool ParsePageRange(string? rangeStr, int pageNumber, int totalPages)
    {
        if (string.IsNullOrWhiteSpace(rangeStr))
            return true;

        var parts = rangeStr.Split(',', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (part.Contains('-'))
            {
                var bounds = part.Split('-', System.StringSplitOptions.TrimEntries);
                if (bounds.Length == 2)
                {
                    int start = int.TryParse(bounds[0], out int s) ? s : 1;
                    int end = bounds[1].Equals("All", System.StringComparison.OrdinalIgnoreCase) ||
                              bounds[1].Equals("Все", System.StringComparison.OrdinalIgnoreCase) ||
                              bounds[1].Equals("Конец", System.StringComparison.OrdinalIgnoreCase)
                        ? totalPages
                        : (int.TryParse(bounds[1], out int e) ? e : totalPages);

                    if (pageNumber >= start && pageNumber <= end)
                        return true;
                }
            }
            else if (int.TryParse(part, out int exact))
            {
                if (pageNumber == exact)
                    return true;
            }
        }

        return false;
    }
}
