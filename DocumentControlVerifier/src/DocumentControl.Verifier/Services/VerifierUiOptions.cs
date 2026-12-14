using System.Globalization;

namespace DocumentControl.Verifier.Services;

/// <summary>
/// Сервис конфигурации брендинга (подписи в подвале) и отображения времени/часового пояса
/// на публичных страницах верификатора.
/// </summary>
public sealed class VerifierUiOptions
{
    public const string DefaultFooterText = "Система контроля версий проектной документации";
    public const int MaxFooterLength = 100;

    private readonly IConfiguration _configuration;

    public VerifierUiOptions(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    /// <summary>
    /// Читает Branding:FooterText из IConfiguration (по умолчанию: "Система контроля версий проектной документации").
    /// Строгое ограничение длины — максимум 100 символов (обрезается при превышении, при пустом значении возвращается стандартная подпись).
    /// </summary>
    public string FooterText => GetFooterText(_configuration);

    /// <summary>
    /// Статический хелпер для получения текста подвала напрямую из IConfiguration.
    /// Очищает управляющие символы (\0, \r, \n и др.) и строго ограничивает длину до 100 символов.
    /// </summary>
    public static string GetFooterText(IConfiguration? configuration)
    {
        string? raw = configuration?["Branding:FooterText"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DefaultFooterText;
        }

        // Удаляем управляющие символы (\0, \r, \n и т.д.)
        string sanitized = new string(raw.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return DefaultFooterText;
        }

        return sanitized.Length > MaxFooterLength ? sanitized[..MaxFooterLength] : sanitized;
    }

    /// <summary>
    /// Форматирует дату и время UTC согласно настройкам Time:Mode ("Utc", "System", "TimeZone", "ManualOffset"),
    /// Time:TimeZoneId и Time:ManualOffsetMinutes (по умолчанию "Utc" -> "dd.MM.yyyy HH:mm UTC").
    /// </summary>
    public string FormatTimestamp(DateTime utcDateTime) => FormatTimestamp(utcDateTime, _configuration);

    /// <summary>
    /// Статический хелпер для форматирования даты и времени напрямую из IConfiguration.
    /// Безопасно перехватывает любые переполнения DateTime (MinValue/MaxValue) при применении смещения.
    /// </summary>
    public static string FormatTimestamp(DateTime utcDateTime, IConfiguration? configuration)
    {
        DateTime utc = utcDateTime.Kind == DateTimeKind.Utc
            ? utcDateTime
            : DateTime.SpecifyKind(utcDateTime, DateTimeKind.Utc);

        try
        {
            string mode = (configuration?["Time:Mode"] ?? "Utc").Trim();

            if (mode.Equals("System", StringComparison.OrdinalIgnoreCase))
            {
                var localTz = TimeZoneInfo.Local;
                DateTime localTime = TimeZoneInfo.ConvertTimeFromUtc(utc, localTz);
                TimeSpan offset = localTz.GetUtcOffset(utc);
                return $"{localTime.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture)} ({FormatUtcOffset(offset)})";
            }

            if (mode.Equals("TimeZone", StringComparison.OrdinalIgnoreCase))
            {
                string? tzId = configuration?["Time:TimeZoneId"]?.Trim();
                if (!string.IsNullOrWhiteSpace(tzId) && TryResolveTimeZone(tzId, out var tz) && tz is not null)
                {
                    DateTime converted = TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
                    TimeSpan offset = tz.GetUtcOffset(utc);
                    return $"{converted.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture)} ({FormatUtcOffset(offset)})";
                }
            }

            if (mode.Equals("ManualOffset", StringComparison.OrdinalIgnoreCase))
            {
                string? rawMinutes = configuration?["Time:ManualOffsetMinutes"]?.Trim();
                if (int.TryParse(rawMinutes, NumberStyles.Integer, CultureInfo.InvariantCulture, out int offsetMinutes))
                {
                    // Ограничиваем разумным диапазоном часовых поясов (-840..+840 минут = -14..+14 часов)
                    int clampedMinutes = Math.Clamp(offsetMinutes, -840, 840);
                    TimeSpan offset = TimeSpan.FromMinutes(clampedMinutes);
                    DateTime shifted = utc.Add(offset);
                    return $"{shifted.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture)} ({FormatUtcOffset(offset)})";
                }
            }
        }
        catch
        {
            // Защита от ArgumentOutOfRangeException на граничных DateTime.MinValue / DateTime.MaxValue
        }

        // Режим по умолчанию (и безопасный fallback): Utc
        return $"{utc.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture)} UTC";
    }

    private static string FormatUtcOffset(TimeSpan offset)
    {
        if (offset == TimeSpan.Zero)
            return "UTC";

        string sign = offset >= TimeSpan.Zero ? "+" : "-";
        TimeSpan abs = offset.Duration();
        return abs.Minutes == 0
            ? string.Create(CultureInfo.InvariantCulture, $"UTC{sign}{abs.Hours}")
            : string.Create(CultureInfo.InvariantCulture, $"UTC{sign}{abs.Hours:D2}:{abs.Minutes:D2}");
    }

    private static bool TryResolveTimeZone(string tzId, out TimeZoneInfo? timeZone)
    {
        try
        {
            timeZone = TimeZoneInfo.FindSystemTimeZoneById(tzId);
            return true;
        }
        catch
        {
            timeZone = null;
            return false;
        }
    }
}
