namespace DocumentControl.Application.Services;

using System;
using System.IO;
using System.Linq;
using DocumentControl.Application.Common;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using Microsoft.Extensions.Options;

/// <summary>
/// Сервис валидации путей файловой системы с защитой от Path Traversal, проверкой символических ссылок/NTFS junction
/// и проверкой по белому списку разрешенных директорий.
/// Поддерживает как Windows (локальные диски C:\ и UNC-пути \\server\share), так и POSIX-пути (/var/...).
/// </summary>
public sealed class PathValidatorService : IPathValidator
{
    private readonly IOptionsMonitor<SecurityOptions> _securityOptions;
    private readonly IOptionsMonitor<FileMonitorOptions>? _monitorOptions;
    private readonly IOptionsMonitor<StorageOptions>? _storageOptions;

    public PathValidatorService(
        IOptionsMonitor<SecurityOptions> options,
        IOptionsMonitor<FileMonitorOptions>? monitorOptions = null,
        IOptionsMonitor<StorageOptions>? storageOptions = null)
    {
        _securityOptions = options ?? throw new ArgumentNullException(nameof(options));
        _monitorOptions = monitorOptions;
        _storageOptions = storageOptions;
    }

    public Result<string> Validate(string rawPath)
    {
        var security = _securityOptions.CurrentValue;

        if (string.IsNullOrWhiteSpace(rawPath))
            return Result<string>.Failure("Путь не может быть пустым.");

        if (rawPath.Length > security.MaxPathLength)
            return Result<string>.Failure($"Путь превышает максимально допустимую длину ({security.MaxPathLength} символов).");

        string cleaned = rawPath.Trim(' ', '"', '\'', '@', '\r', '\n', '\t');

        // Нормализация слэшей для UNC-путей
        cleaned = NormalizeUncSlashes(cleaned);

        // Нормализация слэшей для локальных дисков Windows (например, C:/...)
        if (cleaned.Length >= 2 && cleaned[1] == ':')
        {
            cleaned = cleaned.Replace('/', '\\');
            if (cleaned.Length == 2 || cleaned[2] != '\\')
                cleaned = cleaned.Insert(2, "\\");
        }

        bool isUnc = cleaned.StartsWith(@"\\");
        bool isLocalDrive = cleaned.Length >= 3
            && char.IsLetter(cleaned[0])
            && cleaned[1] == ':'
            && cleaned[2] == '\\';
        bool isPosix = cleaned.StartsWith('/') && !cleaned.StartsWith("//");

        if (!isUnc && !isLocalDrive && !isPosix)
            return Result<string>.Failure("Некорректный формат пути. Ожидается локальный путь (C:\\...), UNC-путь (\\\\server\\share\\...) или POSIX-путь (/...).");

        string absolute;
        try
        {
            absolute = Path.GetFullPath(cleaned);
        }
        catch (Exception ex)
        {
            return Result<string>.Failure($"Не удалось нормализовать путь: {ex.Message}");
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var normalizedRoots = BuildEffectiveAllowedRoots(security, comparison);
        if (normalizedRoots.Count == 0)
            return Result<string>.Failure("Белый список разрешённых путей не настроен. Обратитесь к администратору.");

        string? matchedRoot = FindMatchingRoot(absolute, normalizedRoots, comparison);
        if (matchedRoot is null)
            return Result<string>.Failure("Доступ к указанному пути запрещён политикой безопасности.");

        var permittedRoots = BuildPermittedRootsWithCanonicalTargets(normalizedRoots, comparison);

        // Обход существующих сегментов пути строго ниже совпавшего AllowedRoot
        // для проверки символических ссылок и NTFS junction / ReparsePoint
        var symlinkCheck = ValidateSymlinkTargetsBelowRoot(absolute, matchedRoot, permittedRoots, comparison);
        if (symlinkCheck.IsFailure)
            return symlinkCheck;

        return Result<string>.Success(absolute);
    }

    private List<string> BuildEffectiveAllowedRoots(SecurityOptions security, StringComparison comparison)
    {
        var comparer = comparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        var candidates = new List<string>();
        if (security.AllowedRoots is { Length: > 0 })
            candidates.AddRange(security.AllowedRoots);

        string? watchPath = _monitorOptions?.CurrentValue.WatchPath;
        if (!string.IsNullOrWhiteSpace(watchPath))
            candidates.Add(watchPath);

        string? sourceRoot = _storageOptions?.CurrentValue.SourceRoot;
        if (!string.IsNullOrWhiteSpace(sourceRoot))
            candidates.Add(sourceRoot);

        string? outputRoot = _storageOptions?.CurrentValue.OutputRoot;
        if (!string.IsNullOrWhiteSpace(outputRoot))
            candidates.Add(outputRoot);

        var roots = new List<string>();
        var seen = new HashSet<string>(comparer);

        foreach (string rawRoot in candidates)
        {
            if (string.IsNullOrWhiteSpace(rawRoot))
                continue;

            try
            {
                string normRoot = Path.GetFullPath(rawRoot.Trim(' ', '"', '\''));
                if (seen.Add(normRoot))
                    roots.Add(normRoot);
            }
            catch
            {
                // Ignore malformed root entries
            }
        }

        return roots;
    }

    private static List<string> BuildPermittedRootsWithCanonicalTargets(
        IReadOnlyList<string> normalizedRoots,
        StringComparison comparison)
    {
        var comparer = comparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        var permitted = new List<string>(normalizedRoots.Count * 2);
        var seen = new HashSet<string>(comparer);

        foreach (string normRoot in normalizedRoots)
        {
            if (seen.Add(normRoot))
                permitted.Add(normRoot);

            string? canonical = ResolveCanonicalDirectoryPath(normRoot);
            if (!string.IsNullOrWhiteSpace(canonical) && seen.Add(canonical))
                permitted.Add(canonical);
        }

        return permitted;
    }

    private static string? ResolveCanonicalDirectoryPath(string dirPath)
    {
        try
        {
            string? fsRoot = Path.GetPathRoot(dirPath);
            if (string.IsNullOrEmpty(fsRoot))
                return null;

            string remainder = dirPath[fsRoot.Length..];
            var parts = remainder.Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries);

            string current = fsRoot;
            foreach (string part in parts)
            {
                current = Path.Combine(current, part);
                var di = new DirectoryInfo(current);
                if (di.LinkTarget is not null || (di.Exists && di.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                {
                    var target = di.ResolveLinkTarget(returnFinalTarget: true);
                    if (target is not null)
                    {
                        current = Path.GetFullPath(target.FullName);
                    }
                    else if (di.LinkTarget is not null)
                    {
                        current = Path.GetFullPath(di.LinkTarget, Path.GetDirectoryName(current) ?? current);
                    }
                }
            }

            return Path.GetFullPath(current);
        }
        catch
        {
            return null;
        }
    }

    private static string? FindMatchingRoot(string candidatePath, IReadOnlyList<string> normalizedRoots, StringComparison comparison)
    {
        string fullCandidate;
        try
        {
            fullCandidate = Path.GetFullPath(candidatePath);
        }
        catch
        {
            return null;
        }

        string? bestMatch = null;
        foreach (string normRoot in normalizedRoots)
        {
            if (!IsPathUnderRoot(fullCandidate, normRoot, comparison))
                continue;

            if (bestMatch is null || normRoot.Length > bestMatch.Length)
                bestMatch = normRoot;
        }

        return bestMatch;
    }

    private static bool IsUnderAnyRoot(string candidatePath, IReadOnlyList<string> normalizedRoots, StringComparison comparison)
        => FindMatchingRoot(candidatePath, normalizedRoots, comparison) is not null;

    private static bool IsPathUnderRoot(string fullCandidate, string normRoot, StringComparison comparison)
    {
        string rootWithoutSlash = normRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(rootWithoutSlash))
            return fullCandidate.StartsWith("/", comparison);

        return fullCandidate.Equals(rootWithoutSlash, comparison) ||
               fullCandidate.StartsWith(rootWithoutSlash + Path.DirectorySeparatorChar, comparison) ||
               (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar &&
                fullCandidate.StartsWith(rootWithoutSlash + Path.AltDirectorySeparatorChar, comparison));
    }

    private static Result<string> ValidateSymlinkTargetsBelowRoot(
        string absolute,
        string matchedRoot,
        IReadOnlyList<string> permittedRoots,
        StringComparison comparison)
    {
        string trimmedRoot = matchedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        int prefixLength = string.IsNullOrEmpty(trimmedRoot) ? 1 : trimmedRoot.Length;

        if (absolute.Length <= prefixLength)
            return Result<string>.Success(absolute);

        string remainder = absolute[prefixLength..];
        var parts = remainder.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);

        string current = string.IsNullOrEmpty(trimmedRoot) ? "/" : matchedRoot;
        foreach (string part in parts)
        {
            current = Path.Combine(current, part);
            var segmentCheck = ValidateSegmentLinkTarget(current, permittedRoots, comparison);
            if (segmentCheck.IsFailure)
                return segmentCheck;
        }

        return Result<string>.Success(absolute);
    }

    private static Result<string> ValidateSegmentLinkTarget(
        string segmentPath,
        IReadOnlyList<string> normalizedRoots,
        StringComparison comparison)
    {
        try
        {
            FileSystemInfo? target = null;

            var dirInfo = new DirectoryInfo(segmentPath);
            if (dirInfo.LinkTarget is not null || (dirInfo.Exists && dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            {
                target = dirInfo.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null && dirInfo.LinkTarget is not null)
                    target = new DirectoryInfo(Path.GetFullPath(dirInfo.LinkTarget, Path.GetDirectoryName(segmentPath) ?? segmentPath));
            }
            else
            {
                var fileInfo = new FileInfo(segmentPath);
                if (fileInfo.LinkTarget is not null || (fileInfo.Exists && fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                {
                    target = fileInfo.ResolveLinkTarget(returnFinalTarget: true);
                    if (target is null && fileInfo.LinkTarget is not null)
                        target = new FileInfo(Path.GetFullPath(fileInfo.LinkTarget, Path.GetDirectoryName(segmentPath) ?? segmentPath));
                }
            }

            if (target is not null)
            {
                string resolvedTarget = Path.GetFullPath(target.FullName);
                if (!IsUnderAnyRoot(resolvedTarget, normalizedRoots, comparison))
                {
                    return Result<string>.Failure("Доступ к указанному пути запрещён политикой безопасности (цель символической ссылки находится вне разрешённых директорий).");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Result<string>.Failure($"Доступ к указанному пути запрещён политикой безопасности (ошибка разрешения ссылки: {ex.Message}).");
        }

        return Result<string>.Success(segmentPath);
    }

    private static string NormalizeUncSlashes(string path)
    {
        if (path.StartsWith("//"))
            return @"\\" + path[2..].Replace('/', '\\');

        if (path.StartsWith('\\') && !path.StartsWith(@"\\"))
            return @"\\" + path.TrimStart('\\');

        return path;
    }
}
