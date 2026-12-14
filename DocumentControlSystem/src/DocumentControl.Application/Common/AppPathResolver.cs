namespace DocumentControl.Application.Common;

using System;
using System.IO;

/// <summary>
/// Единый резолвер путей к данным (БД, ключи, сертификаты, heartbeat) и логам.
/// Гарантирует, что Web, Worker, BackupService и Конфигуратор всегда используют
/// одну общую папку <c>data/</c> и <c>logs/</c> в корне решения (не засоряя папки проектов в Visual Studio).
/// </summary>
public static class AppPathResolver
{
    /// <summary>
    /// Возвращает корневую директорию решения (при запуске из исходников/IDE)
    /// либо базовую директорию приложения (при развертывании опубликованной сборки).
    /// </summary>
    public static string GetSharedBaseRoot()
    {
        string? repoRoot = FindSolutionRoot();
        if (!string.IsNullOrEmpty(repoRoot))
            return repoRoot;

        if (OperatingSystem.IsLinux() && Directory.Exists("/var/lib/doccontrol"))
            return "/var/lib/doccontrol";

        string? envDeployDir = Environment.GetEnvironmentVariable("DCS_MASTER_DEPLOY_DIR");
        if (!string.IsNullOrWhiteSpace(envDeployDir) && Directory.Exists(envDeployDir))
            return Path.GetFullPath(envDeployDir);

        string trimmedBase = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? parentDir = Path.GetDirectoryName(trimmedBase);
        if (!string.IsNullOrEmpty(parentDir) &&
            (Directory.Exists(Path.Combine(parentDir, "Web")) ||
             Directory.Exists(Path.Combine(parentDir, "web")) ||
             Directory.Exists(Path.Combine(parentDir, "Worker")) ||
             Directory.Exists(Path.Combine(parentDir, "worker"))) &&
            (Directory.Exists(Path.Combine(parentDir, "Data")) ||
             Directory.Exists(Path.Combine(parentDir, "data"))))
        {
            return parentDir;
        }

        return AppContext.BaseDirectory;
    }

    /// <summary>
    /// Разрешает путь к файлу базы данных SQLite.
    /// </summary>
    public static string ResolveDatabasePath(string? configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
            configuredPath = Environment.GetEnvironmentVariable("Database__Path");

        string path = string.IsNullOrWhiteSpace(configuredPath) ? "data/document_control.db" : configuredPath.Trim();

        if (OperatingSystem.IsLinux() && (path.StartsWith("C:", StringComparison.OrdinalIgnoreCase) || path.Contains('\\')))
        {
            path = File.Exists("/var/lib/doccontrol/data/document_control.db")
                ? "/var/lib/doccontrol/data/document_control.db"
                : "data/document_control.db";
        }

        string normalized = path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        string fullPath = Path.IsPathRooted(normalized)
            ? Path.GetFullPath(normalized)
            : Path.GetFullPath(Path.Combine(GetSharedBaseRoot(), normalized));

        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        return fullPath;
    }

    /// <summary>
    /// Разрешает единую директорию логов (<c>&lt;root&gt;/logs</c> вне папок C#-проектов).
    /// </summary>
    public static string ResolveLogDirectory()
    {
        string logDir = Path.GetFullPath(Path.Combine(GetSharedBaseRoot(), "logs"));
        Directory.CreateDirectory(logDir);
        return logDir;
    }

    /// <summary>
    /// Ищет корень решения DocumentControlSystem вверх от BaseDirectory и CurrentDirectory.
    /// </summary>
    public static string? FindSolutionRoot()
    {
        string?[] startDirs = [AppContext.BaseDirectory, Directory.GetCurrentDirectory()];
        foreach (var start in startDirs)
        {
            string? dir = start;
            for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
            {
                if (File.Exists(Path.Combine(dir, "DocumentControlSystem.slnx")) ||
                    File.Exists(Path.Combine(dir, "DocumentControlSystem.sln")) ||
                    (Directory.Exists(Path.Combine(dir, "src", "DocumentControl.Web")) &&
                     Directory.Exists(Path.Combine(dir, "src", "DocumentControl.Worker"))))
                {
                    return dir;
                }

                dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
        }

        return null;
    }
}
