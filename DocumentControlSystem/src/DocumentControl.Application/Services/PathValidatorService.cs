namespace DocumentControl.Application.Services;

using System;
using System.IO;
using System.Linq;
using DocumentControl.Application.Common;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using Microsoft.Extensions.Options;

/// <summary>
/// Сервис валидации путей файловой системы с защитой от Path Traversal и проверкой по белому списку разрешенных директорий.
/// Поддерживает как Windows (локальные диски C:\ и UNC-пути \\server\share), так и POSIX-пути (/var/...).
/// </summary>
public sealed class PathValidatorService : IPathValidator
{
    private readonly SecurityOptions _options;

    public PathValidatorService(IOptions<SecurityOptions> options)
    {
        _options = options.Value;
    }

    public Result<string> Validate(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return Result<string>.Failure("Путь не может быть пустым.");

        if (rawPath.Length > _options.MaxPathLength)
            return Result<string>.Failure($"Путь превышает максимально допустимую длину ({_options.MaxPathLength} символов).");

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

        if (_options.AllowedRoots == null || _options.AllowedRoots.Length == 0)
            return Result<string>.Failure("Белый список разрешённых путей не настроен. Обратитесь к администратору.");

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        bool allowed = false;
        foreach (var rawRoot in _options.AllowedRoots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot)) continue;
            try
            {
                string normRoot = Path.GetFullPath(rawRoot.Trim(' ', '"', '\''));
                if (normRoot.EndsWith(Path.DirectorySeparatorChar) || normRoot.EndsWith(Path.AltDirectorySeparatorChar))
                {
                    if (absolute.StartsWith(normRoot, comparison))
                    {
                        allowed = true;
                        break;
                    }
                }
                else
                {
                    if (absolute.Equals(normRoot, comparison) ||
                        absolute.StartsWith(normRoot + Path.DirectorySeparatorChar, comparison) ||
                        absolute.StartsWith(normRoot + Path.AltDirectorySeparatorChar, comparison))
                    {
                        allowed = true;
                        break;
                    }
                }
            }
            catch { }
        }

        if (!allowed)
            return Result<string>.Failure("Доступ к указанному пути запрещён политикой безопасности.");

        return Result<string>.Success(absolute);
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
