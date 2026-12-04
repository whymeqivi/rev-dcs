namespace DocumentControl.Application.Common;

using System;
using System.Globalization;
using DocumentControl.Application.Options;

/// <summary>
/// Единый хелпер конвертации и форматирования UTC-меток времени в соответствии с настройками
/// секции <c>Time</c> (<c>Mode</c>, <c>TimeZoneId</c>, <c>ManualOffsetMinutes</c>).
/// </summary>
public static class DisplayTimeHelper
{
    public static (DateTime DisplayTime, TimeSpan Offset) ConvertFromUtc(
        DateTime utcDateTime,
        TimeDisplayOptions? options)
        => ConvertFromUtc(utcDateTime, options?.Mode, options?.TimeZoneId, options?.ManualOffsetMinutes);

    public static (DateTime DisplayTime, TimeSpan Offset) ConvertFromUtc(
        DateTimeOffset timestamp,
        TimeDisplayOptions? options)
        => ConvertFromUtc(timestamp.UtcDateTime, options?.Mode, options?.TimeZoneId, options?.ManualOffsetMinutes);

    public static (DateTime DisplayTime, TimeSpan Offset) ConvertFromUtc(
        DateTime utcDateTime,
        string? rawMode,
        string? rawTimeZoneId,
        int? manualOffsetMinutes)
    {
        DateTime utc = utcDateTime.Kind == DateTimeKind.Utc
            ? utcDateTime
            : DateTime.SpecifyKind(utcDateTime, DateTimeKind.Utc);

        try
        {
            string mode = string.IsNullOrWhiteSpace(rawMode) ? "System" : rawMode.Trim();

            if (mode.Equals("Utc", StringComparison.OrdinalIgnoreCase))
            {
                return (utc, TimeSpan.Zero);
            }

            if (mode.Equals("TimeZone", StringComparison.OrdinalIgnoreCase))
            {
                string? tzId = rawTimeZoneId?.Trim();
                if (!string.IsNullOrWhiteSpace(tzId) && TryResolveTimeZone(tzId, out var tz) && tz is not null)
                {
                    DateTime converted = TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
                    return (converted, tz.GetUtcOffset(utc));
                }
            }

            if (mode.Equals("ManualOffset", StringComparison.OrdinalIgnoreCase) && manualOffsetMinutes.HasValue)
            {
                int clamped = Math.Clamp(manualOffsetMinutes.Value, -840, 840);
                TimeSpan offset = TimeSpan.FromMinutes(clamped);
                return (utc.Add(offset), offset);
            }

            // По умолчанию (и режим "System"): локальный часовой пояс сервера
            var localTz = TimeZoneInfo.Local;
            return (TimeZoneInfo.ConvertTimeFromUtc(utc, localTz), localTz.GetUtcOffset(utc));
        }
        catch
        {
            return (utc, TimeSpan.Zero);
        }
    }

    public static string Format(DateTime utcDateTime, TimeDisplayOptions? options, string format = "dd.MM.yyyy HH:mm:ss")
    {
        var (dt, _) = ConvertFromUtc(utcDateTime, options);
        return dt.ToString(format, CultureInfo.InvariantCulture);
    }

    public static string Format(DateTimeOffset timestamp, TimeDisplayOptions? options, string format = "HH:mm:ss")
    {
        var (dt, _) = ConvertFromUtc(timestamp.UtcDateTime, options);
        return dt.ToString(format, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Форматирует метку времени для текстового файла журнала аудита (user_actions.log)
    /// в ISO-совместимом виде с явным смещением (напр. "2026-12-04 10:15:30.123 +03:00" или "... UTC").
    /// </summary>
    public static string FormatForAuditLog(
        DateTime utcDateTime,
        string? rawMode,
        string? rawTimeZoneId,
        int? manualOffsetMinutes)
    {
        string mode = string.IsNullOrWhiteSpace(rawMode) ? "System" : rawMode.Trim();
        var (dt, offset) = ConvertFromUtc(utcDateTime, mode, rawTimeZoneId, manualOffsetMinutes);

        if (mode.Equals("Utc", StringComparison.OrdinalIgnoreCase) || offset == TimeSpan.Zero)
        {
            return dt.ToString("yyyy-MM-dd HH:mm:ss.fff 'UTC'", CultureInfo.InvariantCulture);
        }

        string sign = offset >= TimeSpan.Zero ? "+" : "-";
        TimeSpan abs = offset.Duration();
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{dt:yyyy-MM-dd HH:mm:ss.fff} {sign}{abs.Hours:D2}:{abs.Minutes:D2}");
    }

    public static string FormatUtcOffset(TimeSpan offset)
    {
        if (offset == TimeSpan.Zero)
            return "UTC";

        string sign = offset >= TimeSpan.Zero ? "+" : "-";
        TimeSpan abs = offset.Duration();
        return abs.Minutes == 0
            ? string.Create(CultureInfo.InvariantCulture, $"UTC{sign}{abs.Hours}")
            : string.Create(CultureInfo.InvariantCulture, $"UTC{sign}{abs.Hours:D2}:{abs.Minutes:D2}");
    }

    public static bool TryResolveTimeZone(string tzId, out TimeZoneInfo? timeZone)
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
