namespace DocumentControl.Application.Common;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;

/// <summary>
/// Утилита валидации иерархии комплектов и версий на основе базы данных (без создания файлов manifest.json).
/// Гарантирует:
/// 1. Комплекты не могут быть вложены друг в друга.
/// 2. Комплект не может быть зарегистрирован внутри папки версии или совпадать с ней.
/// 3. Версии должны быть прямыми потомками корневой папки комплекта.
/// 4. Нельзя зарегистрировать версию внутри папки уже существующей версии.
/// 5. Нельзя зарегистрировать версию с дублирующимся именем внутри одного комплекта.
/// </summary>
public static class HierarchyValidationHelper
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Нормализует путь к файлу или папке для корректного сравнения путей на текущей ОС.
    /// Удаляет завершающие слэши и приводит разделители к единому стандарту.
    /// </summary>
    public static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        try
        {
            string full = Path.GetFullPath(path);
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim()
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    /// <summary>
    /// Проверяет равенство двух путей с учётом регистрозависимости текущей ОС.
    /// </summary>
    public static bool ArePathsEqual(string pathA, string pathB)
    {
        return string.Equals(NormalizePath(pathA), NormalizePath(pathB), PathComparison);
    }

    /// <summary>
    /// Проверяет, является ли candidateChild вложенным элементом (подпапкой или файлом) внутри parentDir.
    /// Предотвращает ложные срабатывания (например, C:\Docs\A_Extra не является подпапкой C:\Docs\A).
    /// </summary>
    public static bool IsSubpathOf(string candidateChild, string parentDir)
    {
        string normChild = NormalizePath(candidateChild);
        string normParent = NormalizePath(parentDir);

        if (string.IsNullOrEmpty(normChild) || string.IsNullOrEmpty(normParent))
            return false;

        string prefix = normParent + Path.DirectorySeparatorChar;
        return normChild.StartsWith(prefix, PathComparison);
    }

    /// <summary>
    /// Валидирует регистрацию новой папки комплекта относительно уже существующих комплектов и их версий.
    /// </summary>
    public static Result ValidatePackageRegistration(
        string targetFolderPath,
        IEnumerable<DocumentPackage> existingPackages,
        Guid? currentPackageId = null)
    {
        string normTarget = NormalizePath(targetFolderPath);
        if (string.IsNullOrEmpty(normTarget))
            return Result.Failure("Путь комплекта не указан.");

        foreach (var pkg in existingPackages)
        {
            if (currentPackageId.HasValue && pkg.PackageId == currentPackageId.Value)
                continue;

            // Ошибочные комплекты не блокируют регистрацию, если они не совпадают
            if (pkg.Status == PackageStatus.Error && !ArePathsEqual(normTarget, pkg.FolderPath))
                continue;

            string normPkg = NormalizePath(pkg.FolderPath);

            // 1. Точное совпадение с другим комплектом
            if (ArePathsEqual(normTarget, normPkg))
            {
                if (pkg.Status == PackageStatus.Error)
                    continue; // Разрешено для сброса/повтора

                return Result.Failure($"Комплект по пути '{targetFolderPath}' уже зарегистрирован ('{pkg.Name}', статус: {pkg.Status}).");
            }

            // 2. Проверка точного совпадения или вложенности в существующие версии
            if (pkg.Versions != null)
            {
                foreach (var ver in pkg.Versions.Where(v => v.Status != VersionStatus.Error))
                {
                    string verPath = NormalizePath(Path.Combine(pkg.FolderPath, ver.RawSourceName));

                    if (ArePathsEqual(normTarget, verPath))
                    {
                        return Result.Failure(
                            $"Папка '{targetFolderPath}' совпадает с версией '{ver.RawSourceName}' комплекта '{pkg.Name}'. Папка версии не может быть зарегистрирована как отдельный комплект.");
                    }

                    if (IsSubpathOf(normTarget, verPath))
                    {
                        return Result.Failure(
                            $"Папка '{targetFolderPath}' находится внутри папки версии '{ver.RawSourceName}' комплекта '{pkg.Name}'. Регистрация комплекта внутри папки версии запрещена.");
                    }
                }
            }

            // 3. Попытка зарегистрировать подпапку внутри существующего комплекта
            if (IsSubpathOf(normTarget, normPkg))
            {
                return Result.Failure(
                    $"Папка '{targetFolderPath}' находится внутри уже зарегистрированного комплекта '{pkg.Name}' ('{pkg.FolderPath}'). Вложенные комплекты запрещены.");
            }

            // 4. Попытка зарегистрировать родительскую папку, внутри которой уже есть комплект
            if (IsSubpathOf(normPkg, normTarget))
            {
                return Result.Failure(
                    $"Папка '{targetFolderPath}' содержит внутри себя уже зарегистрированный комплект '{pkg.Name}' ('{pkg.FolderPath}'). Комплекты не могут содержать другие комплекты.");
            }

            // 5. Проверка, не содержит ли папка версию другого комплекта
            if (pkg.Versions != null)
            {
                foreach (var ver in pkg.Versions.Where(v => v.Status != VersionStatus.Error))
                {
                    string verPath = NormalizePath(Path.Combine(pkg.FolderPath, ver.RawSourceName));
                    if (IsSubpathOf(verPath, normTarget))
                    {
                        return Result.Failure(
                            $"Папка '{targetFolderPath}' содержит внутри себя папку версии '{ver.RawSourceName}' комплекта '{pkg.Name}'. Комплекты не могут содержать чужие версии.");
                    }
                }
            }
        }

        return Result.Success();
    }

    /// <summary>
    /// Валидирует регистрацию версии:
    /// - проверяет, не находится ли путь внутри уже зарегистрированной версии любого комплекта
    /// - проверяет, является ли путь непосредственным потомком корневой папки существующего комплекта
    /// - возвращает родительский комплект, если валидация успешна
    /// </summary>
    public static (Result Result, DocumentPackage? Package) ValidateVersionRegistration(
        string targetPath,
        IEnumerable<DocumentPackage> existingPackages,
        bool allowInQueue = true)
    {
        string normTarget = NormalizePath(targetPath);
        if (string.IsNullOrEmpty(normTarget))
            return (Result.Failure("Путь к версии не указан."), null);

        string rawSourceName = Path.GetFileName(normTarget);
        if (string.IsNullOrWhiteSpace(rawSourceName))
            return (Result.Failure("Не удалось определить имя файла или папки версии."), null);

        string? parentDir = Path.GetDirectoryName(normTarget);
        if (string.IsNullOrWhiteSpace(parentDir))
            return (Result.Failure("Не удалось определить родительский каталог."), null);

        // 1. Критическая проверка: находится ли целевой путь ВНУТРИ зарегистрированной папки версии любого комплекта
        foreach (var pkg in existingPackages)
        {
            if (pkg.Versions == null) continue;

            foreach (var ver in pkg.Versions.Where(v => v.Status != VersionStatus.Error))
            {
                string verPath = NormalizePath(Path.Combine(pkg.FolderPath, ver.RawSourceName));

                // Если путь находится внутри папки версии
                if (IsSubpathOf(normTarget, verPath))
                {
                    return (Result.Failure(
                        $"Путь '{targetPath}' находится внутри уже зарегистрированной папки версии '{ver.RawSourceName}' комплекта '{pkg.Name}'. " +
                        "Добавление версии внутри папки другой версии строго запрещено."), null);
                }
            }
        }

        // 2. Поиск родительского комплекта (версия ОБЯЗАНА быть прямым потомком папки комплекта)
        var package = existingPackages.FirstOrDefault(p => ArePathsEqual(p.FolderPath, parentDir));

        if (package is null)
        {
            // Проверим, не пытается ли пользователь добавить файл из глубокого подкаталога комплекта
            var containingPackage = existingPackages.FirstOrDefault(p => IsSubpathOf(normTarget, p.FolderPath));
            if (containingPackage is not null)
            {
                return (Result.Failure(
                    $"Файл или папка '{rawSourceName}' находится во вложенном каталоге комплекта '{containingPackage.Name}'. " +
                    $"Версии комплекта должны располагаться непосредственно в корневой папке комплекта '{containingPackage.FolderPath}'."), null);
            }

            return (Result.Failure(
                $"Родительский комплект для пути '{targetPath}' не найден в реестре. Сначала зарегистрируйте комплект."), null);
        }

        // 3. Проверка готовности родительского комплекта
        if (package.Status == PackageStatus.Error)
        {
            return (Result.Failure(
                $"Комплект '{package.Name}' находится в состоянии ошибки ({package.ErrorMessage ?? "ошибка обработки"}). Сначала устраните ошибку комплекта."), null);
        }

        if (!allowInQueue && package.Status == PackageStatus.InQueue)
        {
            return (Result.Failure(
                $"Комплект '{package.Name}' ещё не готов к публикации версий (статус: {package.Status}). Дождитесь завершения обработки воркером."), null);
        }

        // 4. Проверка дублирования внутри комплекта
        if (package.Versions != null)
        {
            var existingValid = package.Versions.FirstOrDefault(v =>
                v.Status != VersionStatus.Error &&
                string.Equals(v.RawSourceName, rawSourceName, StringComparison.OrdinalIgnoreCase));

            if (existingValid is not null)
            {
                if (existingValid.Status == VersionStatus.Actual)
                {
                    return (Result.Failure(
                        $"Версия '{rawSourceName}' уже является текущей актуальной версией (v{existingValid.SequenceNumber:D2}) комплекта '{package.Name}'. " +
                        "Повторная регистрация идентичной версии отклонена."), null);
                }

                return (Result.Failure(
                    $"Версия с именем '{rawSourceName}' уже была зарегистрирована в комплекте '{package.Name}' ранее (v{existingValid.SequenceNumber:D2}, статус: {existingValid.Status}). " +
                    "Для выпуска новой версии укажите файл или папку с новым именем ревизии."), null);
            }
        }

        return (Result.Success(), package);
    }
}
