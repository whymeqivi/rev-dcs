namespace DocumentControl.Infrastructure.Security;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DocumentControl.Application.Common;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Application.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// Реализация сервиса аудита действий пользователей в отдельный лог-файл (user_actions.log).
/// Поддерживает настраиваемую ротацию (по дням/размеру), лимит хранения и фильтрацию действий Администратора.
/// </summary>
public sealed class UserActionAuditService : IUserActionAuditService
{
    private readonly IOptionsMonitor<UserActionsLogOptions> _optionsMonitor;
    private readonly IConfiguration _config;
    private readonly ILogger<UserActionAuditService> _logger;
    private readonly SemaphoreSlim _fileLock = new(1, 1);

    private static readonly Regex LogLineRegex = new(
        @"^\[(?<time>[^\]]+)\] \[(?<status>\w+)\] User='(?<user>.*?)' Role='(?<role>.*?)' Action='(?<action>.*?)' Target='(?<target>.*?)' IP='(?<ip>.*?)' Details='(?<details>.*?)'$",
        RegexOptions.Compiled);

    public UserActionAuditService(
        IOptionsMonitor<UserActionsLogOptions> optionsMonitor,
        IConfiguration config,
        ILogger<UserActionAuditService> logger)
    {
        _optionsMonitor = optionsMonitor;
        _config = config;
        _logger = logger;
    }

    // Единственный публичный конструктор (см. комментарий в PdfQrStampService): для тестов — фабрика Create.
    public static UserActionAuditService Create(
        UserActionsLogOptions options,
        IConfiguration config,
        ILogger<UserActionAuditService> logger)
        => new(new StaticOptionsMonitor<UserActionsLogOptions>(options), config, logger);

    private UserActionsLogOptions Options => _optionsMonitor.CurrentValue;

    public bool IsEnabled => Options.IsEnabled;
    public bool LogAdminActions => Options.LogAdminActions;
    public string LogDirectory => string.IsNullOrWhiteSpace(Options.LogDirectory)
        ? ResolveLogDirectory()
        : Options.LogDirectory!.Trim();
    public string LogFilePath => Path.Combine(LogDirectory, string.IsNullOrWhiteSpace(Options.FileName) ? "user_actions.log" : Options.FileName.Trim());

    public async Task LogAsync(
        string username,
        string role,
        string action,
        string? target = null,
        string? details = null,
        string? ipAddress = null,
        bool success = true,
        CancellationToken ct = default)
    {
        if (!IsEnabled)
            return;

        if (!LogAdminActions && string.Equals(role, RbacPolicies.RoleAdministrator, StringComparison.OrdinalIgnoreCase))
            return;

        string cleanUser = SanitizeLogField(username, "Anonymous");
        string cleanRole = SanitizeLogField(role, RbacPolicies.RoleGuest);
        string cleanAction = SanitizeLogField(action, "Unknown");
        string cleanTarget = SanitizeLogField(target, string.Empty);
        string cleanDetails = SanitizeLogField(details, string.Empty);
        string cleanIp = SanitizeLogField(ipAddress, "local");
        string statusText = success ? "SUCCESS" : "FAILED";

        DateTime nowUtc = DateTime.UtcNow;
        int? manualOffset = int.TryParse(_config["Time:ManualOffsetMinutes"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedOff)
            ? parsedOff
            : null;
        string timestampStr = DisplayTimeHelper.FormatForAuditLog(
            nowUtc,
            _config["Time:Mode"],
            _config["Time:TimeZoneId"],
            manualOffset);

        string logLine = $"[{timestampStr}] [{statusText}] User='{cleanUser}' Role='{cleanRole}' Action='{cleanAction}' Target='{cleanTarget}' IP='{cleanIp}' Details='{cleanDetails}'";

        await _fileLock.WaitAsync(ct);
        try
        {
            string dir = LogDirectory;
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string targetFile = LogFilePath;
            CheckAndApplyRotation(targetFile, nowUtc);

            await File.AppendAllTextAsync(targetFile, logLine + Environment.NewLine, Encoding.UTF8, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write user action audit log entry to {Path}", LogFilePath);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<IReadOnlyList<UserActionEvent>> GetRecentEventsAsync(int limit = 500, CancellationToken ct = default)
    {
        var result = new List<UserActionEvent>();
        string targetFile = LogFilePath;
        string dir = LogDirectory;

        if (!Directory.Exists(dir))
            return result;

        var filesToRead = new List<string>();
        if (File.Exists(targetFile))
            filesToRead.Add(targetFile);

        // Также включаем недавние архивные файлы ротации, если записей мало
        try
        {
            var archives = Directory.GetFiles(dir, "user_actions-*.log")
                .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                .Take(3);
            filesToRead.AddRange(archives);
        }
        catch { }

        await _fileLock.WaitAsync(ct);
        try
        {
            foreach (var file in filesToRead)
            {
                if (!File.Exists(file)) continue;

                var lines = await File.ReadAllLinesAsync(file, Encoding.UTF8, ct);
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    string line = lines[i];
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    var parsed = ParseLogLine(line);
                    if (parsed != null)
                    {
                        result.Add(parsed);
                        if (result.Count >= limit)
                            return result;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read user action audit logs from {Directory}", dir);
        }
        finally
        {
            _fileLock.Release();
        }

        return result.OrderByDescending(e => e.TimestampUtc).Take(limit).ToList();
    }

    private void CheckAndApplyRotation(string currentFilePath, DateTime nowUtc)
    {
        if (!File.Exists(currentFilePath))
            return;

        try
        {
            var fi = new FileInfo(currentFilePath);
            bool needRotate = false;

            // 1. Ротация по размеру
            if (Options.FileSizeLimitMb > 0)
            {
                long maxBytes = (long)Options.FileSizeLimitMb * 1024 * 1024;
                if (fi.Length >= maxBytes)
                    needRotate = true;
            }

            // 2. Ротация по интервалу времени (по умолчанию Day)
            string interval = (Options.RollingInterval ?? "Day").Trim();
            if (string.Equals(interval, "Day", StringComparison.OrdinalIgnoreCase))
            {
                if (fi.LastWriteTimeUtc.Date < nowUtc.Date)
                    needRotate = true;
            }
            else if (string.Equals(interval, "Hour", StringComparison.OrdinalIgnoreCase))
            {
                if (fi.LastWriteTimeUtc.Date < nowUtc.Date || fi.LastWriteTimeUtc.Hour < nowUtc.Hour)
                    needRotate = true;
            }
            else if (string.Equals(interval, "Month", StringComparison.OrdinalIgnoreCase))
            {
                if (fi.LastWriteTimeUtc.Year < nowUtc.Year || fi.LastWriteTimeUtc.Month < nowUtc.Month)
                    needRotate = true;
            }

            if (!needRotate)
                return;

            string dir = Path.GetDirectoryName(currentFilePath)!;
            string archiveName = $"user_actions-{fi.LastWriteTimeUtc:yyyyMMdd-HHmmss}.log";
            string archivePath = Path.Combine(dir, archiveName);

            int suffix = 1;
            while (File.Exists(archivePath))
            {
                archiveName = $"user_actions-{fi.LastWriteTimeUtc:yyyyMMdd-HHmmss}_{suffix}.log";
                archivePath = Path.Combine(dir, archiveName);
                suffix++;
            }

            File.Move(currentFilePath, archivePath);

            // Очистка старых файлов сверх лимита RetainedFileCountLimit
            int retainedLimit = Math.Max(1, Options.RetainedFileCountLimit);
            var existingArchives = Directory.GetFiles(dir, "user_actions-*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToList();

            if (existingArchives.Count > retainedLimit)
            {
                foreach (var oldFile in existingArchives.Skip(retainedLimit))
                {
                    try { File.Delete(oldFile); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Rotation check for user action audit log encountered an error");
        }
    }

    internal static string SanitizeLogField(string? value, string fallback = "")
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;

        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (c < 0x20 || c == '\r' || c == '\n')
                continue;

            if (c == '\'')
            {
                sb.Append("\\'");
                continue;
            }

            sb.Append(c);
        }

        string cleaned = sb.ToString().Trim();
        return cleaned.Length == 0 ? fallback : cleaned;
    }

    private static UserActionEvent? ParseLogLine(string line)
    {
        var match = LogLineRegex.Match(line);
        if (!match.Success)
            return null;

        string timeStr = match.Groups["time"].Value;
        DateTime dt;
        if (timeStr.EndsWith(" UTC", StringComparison.OrdinalIgnoreCase))
        {
            string withoutSuffix = timeStr[..^4].Trim();
            dt = DateTime.TryParse(withoutSuffix, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedUtc)
                ? parsedUtc
                : DateTime.UtcNow;
        }
        else if (DateTimeOffset.TryParse(timeStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
        {
            dt = dto.UtcDateTime;
        }
        else if (DateTime.TryParse(timeStr, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var fallbackDt))
        {
            dt = fallbackDt;
        }
        else
        {
            dt = DateTime.UtcNow;
        }

        bool success = string.Equals(match.Groups["status"].Value, "SUCCESS", StringComparison.OrdinalIgnoreCase);

        return new UserActionEvent(
            TimestampUtc: dt,
            Username: match.Groups["user"].Value,
            Role: match.Groups["role"].Value,
            Action: match.Groups["action"].Value,
            Target: string.IsNullOrWhiteSpace(match.Groups["target"].Value) ? null : match.Groups["target"].Value,
            Details: string.IsNullOrWhiteSpace(match.Groups["details"].Value) ? null : match.Groups["details"].Value,
            IpAddress: match.Groups["ip"].Value,
            Success: success
        );
    }

    private static string ResolveLogDirectory()
        => DocumentControl.Application.Common.AppPathResolver.ResolveLogDirectory();

    private sealed class StaticOptionsMonitor<T> : IOptionsMonitor<T>
    {
        public StaticOptionsMonitor(T value) => CurrentValue = value;
        public T CurrentValue { get; }
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
