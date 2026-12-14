using System.Text;
using System.Text.Json;
using DocumentControl.Application.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DocumentControl.Web.Services;

/// <summary>
/// Persists the last release version acknowledged by an Administrator in Data/admin_release_notice.json
/// so the post-upgrade security &amp; Sync v2 notice is displayed once per upgrade.
/// Reads the top release block from CHANGES_notification.md (cached by file timestamp/length)
/// with safe fallback to built-in constants when the file is missing or invalid.
/// </summary>
public sealed class AdminReleaseNoticeService
{
    public const string CurrentReleaseVersion = "1.0.0-beta";

    public const string CurrentReleaseWarning =
        "Внимание: формат криптоподписи синхронизации обновлён до v2 — обязательно обновите все подключённые ноды DocumentControlVerifier.";

    public static readonly IReadOnlyList<string> CurrentReleaseChanges =
    [
        "Включён строгий формат криптоподписи Ed25519 (X-DCS-Sig-Version: 2 с привязкой к методу, пути и узлу) и персистентная защита от replay в SQLite UsedNonces.",
        "При удалении версии на Master на нодах Verifier выставляется необратимый статус «Аннулирован» (перезапись только через принудительный Full Resync).",
        "Усилены аутентификация (генерация случайного стартового пароля, смена при первом входе, отзыв сессий SecurityStamp), строгий CSP script-src 'self' и SSRF-защита исходящей синхронизации.",
        "Устранены блокировки и spin-loop очереди SyncOutbox, добавлены экспоненциальный backoff, параллельная доставка по узлам и per-connection SQLite PRAGMA."
    ];

    private const string NoticeFileName = "admin_release_notice.json";
    private const string ChangelogFileName = "CHANGES_notification.md";

    private static readonly ReleaseNoticeSnapshot FallbackNotice = new(
        CurrentReleaseVersion,
        CurrentReleaseWarning,
        CurrentReleaseChanges);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly string _stateFilePath;
    private readonly string? _explicitChangelogPath;
    private readonly string? _contentRootPath;
    private readonly ILogger<AdminReleaseNoticeService> _logger;
    private readonly object _sync = new();

    private string? _cachedSourcePath;
    private DateTime? _cachedLastWriteUtc;
    private long? _cachedFileLength;
    private ReleaseNoticeSnapshot? _cachedSnapshot;

    public AdminReleaseNoticeService(
        IConfiguration configuration,
        ILogger<AdminReleaseNoticeService> logger,
        IHostEnvironment? hostEnvironment = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _stateFilePath = ResolveStateFilePath(configuration);
        _explicitChangelogPath = ResolveExplicitChangelogPath(configuration);
        _contentRootPath = string.IsNullOrWhiteSpace(hostEnvironment?.ContentRootPath)
            ? null
            : Path.GetFullPath(hostEnvironment.ContentRootPath);
    }

    public string StateFilePath => _stateFilePath;

    public string ActiveReleaseVersion => GetCurrentNotice().Version;

    public string ActiveReleaseWarning => GetCurrentNotice().Warning;

    public IReadOnlyList<string> ActiveReleaseChanges => GetCurrentNotice().Changes;

    public bool ShouldShowNotice()
    {
        lock (_sync)
        {
            string activeVersion = GetCurrentNoticeUnsafe().Version;
            var state = ReadStateUnsafe();
            return !string.Equals(
                state?.LastAcknowledgedReleaseVersion,
                activeVersion,
                StringComparison.Ordinal);
        }
    }

    public AdminReleaseNoticeState? GetState()
    {
        lock (_sync)
        {
            return ReadStateUnsafe();
        }
    }

    public Task AcknowledgeAsync(string acknowledgedBy, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        string acknowledgedVersion;
        string sanitizedUser = string.IsNullOrWhiteSpace(acknowledgedBy) ? "Administrator" : acknowledgedBy.Trim();

        lock (_sync)
        {
            acknowledgedVersion = GetCurrentNoticeUnsafe().Version;
            var newState = new AdminReleaseNoticeState
            {
                LastAcknowledgedReleaseVersion = acknowledgedVersion,
                AcknowledgedAtUtc = DateTime.UtcNow,
                AcknowledgedBy = sanitizedUser
            };

            string? dir = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(newState, JsonOptions);
            string tempPath = $"{_stateFilePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, json, Encoding.UTF8);
                File.Move(tempPath, _stateFilePath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch { }
                throw;
            }
        }

        _logger.LogInformation(
            "Admin release notice acknowledged for version '{Version}' by '{User}'.",
            acknowledgedVersion, sanitizedUser);
        return Task.CompletedTask;
    }

    private ReleaseNoticeSnapshot GetCurrentNotice()
    {
        lock (_sync)
        {
            return GetCurrentNoticeUnsafe();
        }
    }

    private ReleaseNoticeSnapshot GetCurrentNoticeUnsafe()
    {
        string? path = FindChangelogPathUnsafe();
        if (string.IsNullOrEmpty(path))
        {
            ResetCacheUnsafe();
            return FallbackNotice;
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                ResetCacheUnsafe();
                return FallbackNotice;
            }

            DateTime lastWriteUtc = info.LastWriteTimeUtc;
            long fileLength = info.Length;

            if (_cachedSnapshot is not null &&
                string.Equals(_cachedSourcePath, path, StringComparison.OrdinalIgnoreCase) &&
                _cachedLastWriteUtc == lastWriteUtc &&
                _cachedFileLength == fileLength)
            {
                return _cachedSnapshot;
            }

            string raw = File.ReadAllText(path, Encoding.UTF8);
            ReleaseNoticeSnapshot? parsed = ParseTopBlock(raw);
            if (parsed is null)
            {
                _logger.LogWarning(
                    "Файл уведомлений о релизах '{Path}' не содержит корректного блока '## <version>'. Используются встроенные значения.",
                    path);
                ResetCacheUnsafe();
                return FallbackNotice;
            }

            _cachedSourcePath = path;
            _cachedLastWriteUtc = lastWriteUtc;
            _cachedFileLength = fileLength;
            _cachedSnapshot = parsed;
            return parsed;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось прочитать файл уведомлений о релизах '{Path}'. Используются встроенные значения.", path);
            ResetCacheUnsafe();
            return FallbackNotice;
        }
    }

    private void ResetCacheUnsafe()
    {
        _cachedSourcePath = null;
        _cachedLastWriteUtc = null;
        _cachedFileLength = null;
        _cachedSnapshot = null;
    }

    private string? FindChangelogPathUnsafe()
    {
        if (!string.IsNullOrEmpty(_explicitChangelogPath))
            return File.Exists(_explicitChangelogPath) ? _explicitChangelogPath : null;

        var checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(_contentRootPath))
        {
            string candidate = Path.Combine(_contentRootPath, ChangelogFileName);
            if (checkedPaths.Add(candidate) && File.Exists(candidate))
                return candidate;
        }

        if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
        {
            string candidate = Path.Combine(AppContext.BaseDirectory, ChangelogFileName);
            if (checkedPaths.Add(candidate) && File.Exists(candidate))
                return candidate;
        }

        string?[] startDirs =
        [
            _contentRootPath,
            AppContext.BaseDirectory,
            Directory.GetCurrentDirectory()
        ];

        foreach (string? startDir in startDirs)
        {
            if (string.IsNullOrWhiteSpace(startDir))
                continue;

            string? dir = Path.GetFullPath(startDir);
            for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
            {
                string candidate = Path.Combine(dir, ChangelogFileName);
                if (checkedPaths.Add(candidate) && File.Exists(candidate))
                    return candidate;

                dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
        }

        return null;
    }

    internal static ReleaseNoticeSnapshot? ParseTopBlock(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string normalized = raw.TrimStart('\uFEFF');
        string[] lines = normalized.Split(["\r\n", "\n"], StringSplitOptions.None);

        bool inHtmlComment = false;
        bool foundHeading = false;
        string? version = null;
        var warningParts = new List<string>();
        var changes = new List<string>();

        foreach (string rawLine in lines)
        {
            string line = StripHtmlCommentsFromLine(rawLine, ref inHtmlComment);
            string trimmed = line.Trim();

            if (!foundHeading)
            {
                if (trimmed.StartsWith("## ", StringComparison.Ordinal))
                {
                    version = ExtractVersionFromHeading(trimmed[3..]);
                    if (!string.IsNullOrEmpty(version))
                    {
                        foundHeading = true;
                    }
                }
                continue;
            }

            if (trimmed.StartsWith("## ", StringComparison.Ordinal) ||
                trimmed.StartsWith("# ", StringComparison.Ordinal) ||
                trimmed == "---")
            {
                break;
            }

            if (trimmed.StartsWith(">", StringComparison.Ordinal))
            {
                string quoteText = trimmed[1..].Trim().Replace("**", string.Empty, StringComparison.Ordinal);
                if (!string.IsNullOrWhiteSpace(quoteText))
                {
                    warningParts.Add(quoteText);
                }
            }
            else if (trimmed.StartsWith("- ", StringComparison.Ordinal) ||
                     trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                string itemText = trimmed[2..].Trim();
                if (!string.IsNullOrWhiteSpace(itemText))
                {
                    changes.Add(itemText);
                }
            }
        }

        if (!foundHeading || string.IsNullOrWhiteSpace(version))
            return null;

        string warning = warningParts.Count > 0
            ? string.Join(" ", warningParts)
            : string.Empty;

        return new ReleaseNoticeSnapshot(version, warning, changes.AsReadOnly());
    }

    private static string StripHtmlCommentsFromLine(string line, ref bool inHtmlComment)
    {
        if (string.IsNullOrEmpty(line))
            return string.Empty;

        var sb = new StringBuilder(line.Length);
        int idx = 0;

        while (idx < line.Length)
        {
            if (inHtmlComment)
            {
                int closeIdx = line.IndexOf("-->", idx, StringComparison.Ordinal);
                if (closeIdx < 0)
                    return sb.ToString();

                inHtmlComment = false;
                idx = closeIdx + 3;
            }
            else
            {
                int openIdx = line.IndexOf("<!--", idx, StringComparison.Ordinal);
                if (openIdx < 0)
                {
                    sb.Append(line, idx, line.Length - idx);
                    break;
                }

                if (openIdx > idx)
                {
                    sb.Append(line, idx, openIdx - idx);
                }

                inHtmlComment = true;
                idx = openIdx + 4;
            }
        }

        return sb.ToString();
    }

    private static string? ExtractVersionFromHeading(string headingRemainder)
    {
        string trimmed = headingRemainder.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        int endIdx = 0;
        while (endIdx < trimmed.Length && !char.IsWhiteSpace(trimmed[endIdx]) && trimmed[endIdx] != '(')
        {
            endIdx++;
        }

        string token = trimmed[..endIdx].Trim('[', ']', '`');
        return string.IsNullOrWhiteSpace(token) ? null : token;
    }

    private AdminReleaseNoticeState? ReadStateUnsafe()
    {
        try
        {
            if (!File.Exists(_stateFilePath))
                return null;

            string raw = File.ReadAllText(_stateFilePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            return JsonSerializer.Deserialize<AdminReleaseNoticeState>(raw, JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось прочитать файл состояния уведомления релиза '{Path}'.", _stateFilePath);
            return null;
        }
    }

    private static string? ResolveExplicitChangelogPath(IConfiguration configuration)
    {
        string? explicitPath = configuration["Security:ChangesNotificationPath"];
        if (string.IsNullOrWhiteSpace(explicitPath))
            return null;

        string normalized = explicitPath.Trim()
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
        return Path.IsPathRooted(normalized)
            ? Path.GetFullPath(normalized)
            : Path.GetFullPath(Path.Combine(AppPathResolver.GetSharedBaseRoot(), normalized));
    }

    private static string ResolveStateFilePath(IConfiguration configuration)
    {
        string? explicitPath = configuration["Security:AdminReleaseNoticePath"];
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            string normalized = explicitPath.Trim()
                .Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar);
            return Path.IsPathRooted(normalized)
                ? Path.GetFullPath(normalized)
                : Path.GetFullPath(Path.Combine(AppPathResolver.GetSharedBaseRoot(), normalized));
        }

        string? configuredDb = configuration["Database:Path"];
        if (string.IsNullOrWhiteSpace(configuredDb))
            configuredDb = Environment.GetEnvironmentVariable("Database__Path");

        string dbRaw = string.IsNullOrWhiteSpace(configuredDb) ? "data/document_control.db" : configuredDb.Trim();
        string normalizedDb = dbRaw.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        string fullDbPath = Path.IsPathRooted(normalizedDb)
            ? Path.GetFullPath(normalizedDb)
            : Path.GetFullPath(Path.Combine(AppPathResolver.GetSharedBaseRoot(), normalizedDb));

        string dataDir = Path.GetDirectoryName(fullDbPath)
            ?? Path.Combine(AppPathResolver.GetSharedBaseRoot(), "data");
        return Path.Combine(dataDir, NoticeFileName);
    }

    internal sealed record ReleaseNoticeSnapshot(
        string Version,
        string Warning,
        IReadOnlyList<string> Changes);
}

public sealed class AdminReleaseNoticeState
{
    public string? LastAcknowledgedReleaseVersion { get; set; }
    public DateTime? AcknowledgedAtUtc { get; set; }
    public string? AcknowledgedBy { get; set; }
}
