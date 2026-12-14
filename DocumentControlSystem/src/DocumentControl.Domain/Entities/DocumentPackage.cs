namespace DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;

/// <summary>
/// Aggregate root. Represents a "комплект документов" — a folder 
/// containing all revision history for one drawing set.
/// </summary>
public sealed class DocumentPackage
{
    // Private list — EF Core accesses via backing field
    private readonly List<DocumentVersion> _versions = new();

    // EF Core parameterless ctor
    private DocumentPackage() { }

    public DocumentPackage(string name, string folderPath)
    {
        PackageId = Guid.NewGuid();
        Name = name ?? throw new ArgumentNullException(nameof(name));
        FolderPath = folderPath ?? throw new ArgumentNullException(nameof(folderPath));
        Status = PackageStatus.InQueue;
        CreatedAt = DateTime.UtcNow;
    }

    public Guid PackageId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string FolderPath { get; private set; } = string.Empty;
    public PackageStatus Status { get; private set; }
    public string? Note { get; private set; }
    public string? CreatedBy { get; private set; }
    public string? ErrorMessage { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime? LastModifiedAt { get; private set; }

    public IReadOnlyCollection<DocumentVersion> Versions => _versions.AsReadOnly();

    public void UpdateNote(string? note)
    {
        Note = string.IsNullOrWhiteSpace(note) ? null : (note.Length > 500 ? note[..500] : note);
        LastModifiedAt = DateTime.UtcNow;
    }

    public void SetDetails(string? note, string? createdBy)
    {
        Note = string.IsNullOrWhiteSpace(note) ? null : (note.Length > 500 ? note[..500] : note);
        CreatedBy = createdBy?.Length > 100 ? createdBy[..100] : createdBy;
    }

    // --- State Machine transitions ---

    public void MarkAsRegistered()
    {
        Status = PackageStatus.Registered;
        ErrorMessage = null;
        LastModifiedAt = DateTime.UtcNow;
    }

    public void MarkAsFailed(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        Status = PackageStatus.Error;
        ErrorMessage = reason.Length > 500 ? reason[..500] : reason; // truncate to prevent DB bloat
        LastModifiedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Resets an Error-state package back to InQueue for retry.
    /// Idempotent: safe to call multiple times.
    /// </summary>
    public void ResetForRetry()
    {
        if (Status != PackageStatus.Error)
            throw new InvalidOperationException($"Cannot reset package in status {Status}. Only Error packages can be retried.");
        Status = PackageStatus.InQueue;
        ErrorMessage = null;
        LastModifiedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Creates a new candidate version in Processing state.
    /// Invariant: Current Actual version remains Actual until the candidate is successfully verified and promoted.
    /// Invariant: Failed candidate versions (VersionStatus.Error) do not burn official release sequence numbers.
    /// </summary>
    public DocumentVersion CreateNewVersion(string rawSourceName, bool isFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawSourceName);

        // Порядковый номер версии инкрементируется только относительно успешно созданных или находящихся в обработке версий.
        // Технические сбои регистрации (Error) не должны создавать дыр в нумерации ревизий (например, прыжок с v01 на v03).
        int nextSeq = (_versions
            .Where(v => v.Status != VersionStatus.Error)
            .Select(v => (int?)v.SequenceNumber)
            .Max() ?? 0) + 1;

        var version = new DocumentVersion(PackageId, nextSeq, rawSourceName, isFolder);
        _versions.Add(version);

        Status = PackageStatus.Active;
        LastModifiedAt = DateTime.UtcNow;
        return version;
    }

    /// <summary>
    /// Promotes a successfully processed candidate version to Actual.
    /// Marks any previously Actual version as Obsolete.
    /// </summary>
    public void PromoteVersionToActual(int versionId)
    {
        var target = _versions.FirstOrDefault(v => v.Id == versionId)
            ?? throw new InvalidOperationException($"Версия {versionId} не найдена в комплекте {PackageId}.");

        if (target.Status != VersionStatus.Processing)
            throw new InvalidOperationException($"Нельзя перевести версию со статусом {target.Status} в Actual. Ожидался статус Processing.");

        // Предыдущая версия переходит в Obsolete ТОЛЬКО в момент успешного ввода новой версии в строй
        var currentActual = _versions.FirstOrDefault(v => v.Status == VersionStatus.Actual && v.Id != versionId);
        currentActual?.MarkAsObsolete();

        target.MarkAsActual();
        Status = PackageStatus.Active;
        LastModifiedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Marks a candidate version as Failed.
    /// If there is no currently Actual version (e.g. historical inconsistency),
    /// restores the most recent valid version to keep the drawing set operational.
    /// </summary>
    public void MarkVersionAsFailed(int versionId, string reason)
    {
        var target = _versions.FirstOrDefault(v => v.Id == versionId)
            ?? throw new InvalidOperationException($"Версия {versionId} не найдена в комплекте {PackageId}.");

        target.MarkAsFailed(reason);
        RestoreLatestValidVersionIfNoneActual();
        LastModifiedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Отзывает выпущенную версию из производства (переводит в статус Canceled без авто-замены старой версией).
    /// </summary>
    public void CancelVersion(int versionId)
    {
        var target = _versions.FirstOrDefault(v => v.Id == versionId)
            ?? throw new InvalidOperationException($"Версия {versionId} не найдена в комплекте {PackageId}.");

        if (target.Status != VersionStatus.Actual && target.Status != VersionStatus.Obsolete)
            throw new InvalidOperationException($"Отозвать можно только выпущенную версию (Actual или Obsolete). Текущий статус: {target.Status}.");

        target.MarkAsCanceled();
        LastModifiedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Self-healing: restores the most recent Obsolete version back to Actual
    /// if no version is currently marked Actual (unless the latest released version was intentionally Canceled).
    /// </summary>
    public void RestoreLatestValidVersionIfNoneActual()
    {
        if (_versions.Any(v => v.Status == VersionStatus.Actual))
            return;

        var latestReleased = _versions
            .Where(v => v.Status == VersionStatus.Obsolete || v.Status == VersionStatus.Canceled)
            .OrderByDescending(v => v.SequenceNumber)
            .FirstOrDefault();

        // Если последняя выпущенная версия была намеренно отозвана (Canceled) —
        // автоматически возвращать предыдущую устаревшую версию в статус Actual запрещено.
        if (latestReleased is null || latestReleased.Status == VersionStatus.Canceled)
            return;

        latestReleased.MarkAsActual();
        Status = PackageStatus.Active;
    }
}
