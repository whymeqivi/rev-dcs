namespace DocumentControl.Application.Options;

/// <summary>File system monitor configuration from appsettings.json → "FileMonitor" section.</summary>
public sealed class FileMonitorOptions
{
    public const string SectionName = "FileMonitor";

    /// <summary>Network or local path to monitor for changes.</summary>
    public string WatchPath { get; init; } = string.Empty;

    /// <summary>Maximum number of change events to keep in the in-memory buffer.</summary>
    public int BufferSize { get; init; } = 100;

    /// <summary>Период тишины в секундах для проверки завершения записи файла (по умолчанию 3 секунды).</summary>
    public int QuietPeriodSeconds { get; init; } = 3;
}
