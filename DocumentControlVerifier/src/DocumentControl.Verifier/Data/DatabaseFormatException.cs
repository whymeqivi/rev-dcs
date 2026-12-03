namespace DocumentControl.Verifier.Data;

/// <summary>
/// Исключение, выбрасываемое при обнаружении несовместимого формата или повреждения файла базы данных SQLite
/// в DocumentControl.Verifier (например, при подключении БД DCS Master или повреждённого файла).
/// </summary>
public sealed class DatabaseFormatException : Exception
{
    public string? DatabasePath { get; }
    public IReadOnlyList<string> MissingColumns { get; }
    public IReadOnlyList<string> DetectedForeignTables { get; }

    public DatabaseFormatException(
        string message,
        string? databasePath = null,
        IReadOnlyList<string>? missingColumns = null,
        IReadOnlyList<string>? detectedForeignTables = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        DatabasePath = databasePath;
        MissingColumns = missingColumns ?? [];
        DetectedForeignTables = detectedForeignTables ?? [];
    }
}
