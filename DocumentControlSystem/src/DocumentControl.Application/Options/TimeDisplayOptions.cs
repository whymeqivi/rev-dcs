namespace DocumentControl.Application.Options;

/// <summary>
/// Настройки отображения времени и часового пояса в журнале аудита и веб-панели ЦУ
/// (секция "Time" в appsettings.json — унифицирована с DocumentControlVerifier).
/// </summary>
public sealed class TimeDisplayOptions
{
    public const string SectionName = "Time";

    /// <summary>
    /// Режим отображения времени: "System" (по умолчанию), "Utc", "TimeZone", "ManualOffset".
    /// </summary>
    public string Mode { get; set; } = "System";

    /// <summary>
    /// Системный идентификатор часового пояса (IANA на Linux, например "Europe/Moscow",
    /// или Windows ID, например "Russian Standard Time"). Используется при Mode = "TimeZone".
    /// </summary>
    public string TimeZoneId { get; set; } = string.Empty;

    /// <summary>
    /// Ручное смещение от UTC в минутах (-840..+840). Используется при Mode = "ManualOffset".
    /// </summary>
    public int ManualOffsetMinutes { get; set; }
}
