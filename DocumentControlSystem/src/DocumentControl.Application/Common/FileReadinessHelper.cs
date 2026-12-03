namespace DocumentControl.Application.Common;

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

/// <summary>
/// Утилита проверки готовности файла или директории.
/// Гарантирует, что файл полностью догружен на сервер, разблокирован (не удерживается пишущим процессом)
/// и в него никто не производил запись в течение заданного интервала тишины (по умолчанию 3 секунды).
/// </summary>
public static class FileReadinessHelper
{
    /// <summary>
    /// Проверяет, что целевой путь для регистрации комплекта является существующей папкой (а не отдельным файлом).
    /// </summary>
    public static Result ValidatePackageTarget(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Result.Failure("Путь комплекта не указан.");

        if (File.Exists(path) && !Directory.Exists(path))
        {
            string fileName = Path.GetFileName(path);
            return Result.Failure(
                $"Путь «{fileName}» указывает на отдельный файл. Комплектом может быть только папка.");
        }

        if (!Directory.Exists(path))
        {
            return Result.Failure($"Папка комплекта «{path}» не существует.");
        }

        return Result.Success();
    }

    /// <summary>
    /// Проверяет, что целевой путь для регистрации версии является либо PDF-документом (.pdf),
    /// либо папкой (альбомом), содержащей минимум один PDF-документ (.pdf) для нанесения QR-кода.
    /// Отдельные файлы других форматов (.docx, .dwg, .xlsx и т.д.) не могут быть самостоятельной версией.
    /// </summary>
    public static Result ValidateVersionTarget(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Result.Failure("Путь к версии не указан.");

        if (File.Exists(path) && !Directory.Exists(path))
        {
            string fileName = Path.GetFileName(path);
            if (fileName.StartsWith('~') || fileName.StartsWith('.'))
            {
                return Result.Failure(
                    $"Файл «{fileName}» является временным или служебным и не может быть зарегистрирован как версия.");
            }

            if (!Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                return Result.Failure(
                    $"Файл «{fileName}» не может быть зарегистрирован как отдельная версия. " +
                    "Версией может быть либо PDF-документ (.pdf), либо папка (альбом), содержащая минимум один PDF-документ.");
            }

            return Result.Success();
        }

        if (Directory.Exists(path))
        {
            try
            {
                bool hasPdf = Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                    .Any(f =>
                    {
                        string fn = Path.GetFileName(f);
                        if (fn.StartsWith('~') || fn.StartsWith('.'))
                            return false;

                        if (!Path.GetExtension(f).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                            return false;

                        string rel = Path.GetRelativePath(path, f);
                        var segments = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        return !segments.Any(s => s.Equals("_output", StringComparison.OrdinalIgnoreCase));
                    });

                if (!hasPdf)
                {
                    string dirName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    return Result.Failure(
                        $"Папка «{dirName}» не содержит ни одного PDF-документа (.pdf) для нанесения QR-кода и не может быть зарегистрирована как версия.");
                }

                return Result.Success();
            }
            catch (Exception ex)
            {
                return Result.Failure($"Ошибка проверки содержимого папки версии: {ex.Message}");
            }
        }

        return Result.Failure($"Файл или директория «{path}» не существует.");
    }

    /// <summary>
    /// Проверяет, что файл или файлы внутри папки полностью догружены,
    /// не заблокированы другими процессами и не модифицировались в течение последних quietSeconds.
    /// Защищена от зависаний на сетевых ресурсах (SMB) с помощью лимитов выборки и таймаута.
    /// </summary>
    public static Result EnsureSettledAndAvailable(string path, int quietSeconds = 3)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Result.Failure("Путь не указан.");

        var quietSpan = TimeSpan.FromSeconds(Math.Max(1, quietSeconds));

        if (File.Exists(path))
        {
            return CheckSingleFile(path, quietSpan);
        }

        if (Directory.Exists(path))
        {
            try
            {
                var dirInfo = new DirectoryInfo(path);
                var dirElapsed = DateTime.UtcNow - dirInfo.LastWriteTimeUtc;
                if (dirElapsed < quietSpan && dirElapsed >= TimeSpan.Zero)
                {
                    int remaining = Math.Max(1, (int)Math.Ceiling((quietSpan - dirElapsed).TotalSeconds));
                    return Result.Failure(
                        $"Папка «{dirInfo.Name}» ещё изменяется (последняя запись производилась {dirElapsed.TotalSeconds:F1} сек назад). " +
                        $"Подождите завершения передачи (осталось ~{remaining} сек).");
                }

                // Быстрая проверка файлов внутри папки с ограничением по времени и выборке
                var sw = Stopwatch.StartNew();
                int checkedCount = 0;
                const int maxFilesToCheck = 30;
                var recentCutoff = TimeSpan.FromMinutes(1);

                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    // Защита от долгой блокировки потока на огромных сетевых каталогах
                    if (sw.ElapsedMilliseconds > 1500 || checkedCount >= maxFilesToCheck)
                        break;

                    DateTime lastWrite;
                    try
                    {
                        lastWrite = File.GetLastWriteTimeUtc(file);
                    }
                    catch
                    {
                        continue;
                    }

                    var elapsed = DateTime.UtcNow - lastWrite;

                    // Проверяем блокировку и период тишины только для недавно измененных файлов (< 60 сек)
                    if (elapsed < recentCutoff)
                    {
                        var check = CheckSingleFile(file, quietSpan);
                        if (check.IsFailure) return check;
                        checkedCount++;
                    }
                }

                return Result.Success();
            }
            catch (Exception ex)
            {
                return Result.Failure($"Ошибка проверки файлов в директории: {ex.Message}");
            }
        }

        return Result.Failure($"Файл или директория '{path}' не существует.");
    }

    private static Result CheckSingleFile(string filePath, TimeSpan quietSpan)
    {
        try
        {
            var lastWrite = File.GetLastWriteTimeUtc(filePath);
            var elapsed = DateTime.UtcNow - lastWrite;
            if (elapsed < quietSpan && elapsed >= TimeSpan.Zero)
            {
                string name = Path.GetFileName(filePath);
                int remaining = Math.Max(1, (int)Math.Ceiling((quietSpan - elapsed).TotalSeconds));
                return Result.Failure(
                    $"Файл «{name}» ещё догружается на сервер (последняя запись производилась {elapsed.TotalSeconds:F1} сек назад). " +
                    $"Подождите завершения передачи (осталось ~{remaining} сек).");
            }

            // Попытка открыть на чтение для проверки отсутствия эксклюзивной блокировки копирования/записи
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Result.Success();
        }
        catch (IOException)
        {
            string name = Path.GetFileName(filePath);
            return Result.Failure($"Файл «{name}» в данный момент занят другим процессом или ещё копируется на сервер.");
        }
        catch (UnauthorizedAccessException)
        {
            string name = Path.GetFileName(filePath);
            return Result.Failure($"Нет прав на чтение файла «{name}» (возможно, файл заблокирован процессом передачи).");
        }
        catch (Exception ex)
        {
            return Result.Failure($"Не удалось проверить готовность файла '{Path.GetFileName(filePath)}': {ex.Message}");
        }
    }
}
