namespace DocumentControl.Application.Common;

/// <summary>
/// Исключение, выбрасываемое при обнаружении несовместимого формата или повреждения файла базы данных SQLite
/// (например, при подключении БД другого сервиса, такого как DocumentControlVerifier, или повреждённого файла).
/// </summary>
public sealed class DatabaseFormatException : Exception
{
    public string? DatabasePath { get; }
    public IReadOnlyList<string> MissingTables { get; }
    public IReadOnlyList<string> DetectedForeignTables { get; }

    public DatabaseFormatException(
        string message,
        string? databasePath = null,
        IReadOnlyList<string>? missingTables = null,
        IReadOnlyList<string>? detectedForeignTables = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        DatabasePath = databasePath;
        MissingTables = missingTables ?? [];
        DetectedForeignTables = detectedForeignTables ?? [];
    }
}
