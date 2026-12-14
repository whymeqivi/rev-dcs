namespace DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;

/// <summary>
/// Represents a single published revision of a drawing set.
/// </summary>
public sealed class DocumentVersion
{
    private DocumentVersion() { } // EF Core

    internal DocumentVersion(Guid packageId, int sequenceNumber, string rawSourceName, bool isFolder)
    {
        PackageId = packageId;
        SequenceNumber = sequenceNumber;
        RawSourceName = rawSourceName;
        IsFolder = isFolder;
        Status = VersionStatus.Processing;
        PublishedAt = DateTime.UtcNow;
    }

    /// <summary>Auto-incremented surrogate key. Used as the 6-digit version ID on QR codes.</summary>
    public int Id { get; private set; }

    public Guid PackageId { get; private set; }

    /// <summary>Business revision number within the package (1, 2, 3...).</summary>
    public int SequenceNumber { get; private set; }

    /// <summary>Original file/folder name as submitted by the engineer.</summary>
    public string RawSourceName { get; private set; } = string.Empty;

    public bool IsFolder { get; private set; }
    public VersionStatus Status { get; private set; }
    public string? FileHashSha256 { get; private set; }
    public long? FileSizeBytes { get; private set; }
    public string? CreatedBy { get; private set; }
    public string? Note { get; private set; }
    public DateTime PublishedAt { get; private set; }
    public DateTime? ObsoletedAt { get; private set; }
    public string? ErrorMessage { get; private set; }

    /// <summary>Returns the 6-digit zero-padded ID for use in QR codes and output folder names.</summary>
    public string FormattedId => GetFormattedId();

    /// <summary>Returns the 6-digit zero-padded ID for use in QR codes and output folder names.</summary>
    public string GetFormattedId() => Id.ToString("D6");

    /// <summary>
    /// Generates the output folder name: 000042_Ver01_PackageName_2026-10-21
    /// </summary>
    public string GenerateOutputFolderName(string packageName)
    {
        // Sanitize package name for use in folder name
        var safeName = string.Concat(packageName
            .Where(c => !Path.GetInvalidFileNameChars().Contains(c)));
        
        return $"{GetFormattedId()}_Ver{SequenceNumber:D2}_{safeName}_{PublishedAt:yyyy-MM-dd}";
    }

    // --- State transitions & Artifact details ---

    public void SetFileArtifacts(string? hashSha256, long? sizeBytes, string? createdBy = null, string? note = null)
    {
        if (!string.IsNullOrWhiteSpace(hashSha256))
            FileHashSha256 = hashSha256.Trim().ToLowerInvariant();
        if (sizeBytes.HasValue)
            FileSizeBytes = sizeBytes.Value;
        if (!string.IsNullOrWhiteSpace(createdBy))
            CreatedBy = createdBy.Length > 100 ? createdBy[..100] : createdBy;
        if (!string.IsNullOrWhiteSpace(note))
            Note = note.Length > 500 ? note[..500] : note;
    }

    public void UpdateNote(string? note)
    {
        Note = string.IsNullOrWhiteSpace(note) ? null : (note.Length > 500 ? note[..500] : note);
    }

    public void SetIsFolder(bool isFolder)
    {
        IsFolder = isFolder;
    }

    public void MarkAsActual()
    {
        Status = VersionStatus.Actual;
    }

    public void MarkAsObsolete(DateTime? obsoletedAt = null)
    {
        Status = VersionStatus.Obsolete;
        ObsoletedAt = obsoletedAt ?? DateTime.UtcNow;
    }

    public void MarkAsCanceled(DateTime? canceledAt = null)
    {
        Status = VersionStatus.Canceled;
        ObsoletedAt = canceledAt ?? DateTime.UtcNow;
    }

    public void MarkAsFailed(string reason)
    {
        Status = VersionStatus.Error;
        ErrorMessage = reason.Length > 500 ? reason[..500] : reason;
    }
}
