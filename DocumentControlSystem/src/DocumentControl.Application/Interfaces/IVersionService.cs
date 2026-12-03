namespace DocumentControl.Application.Interfaces;
using DocumentControl.Application.Common;

public interface IVersionService
{
    /// <summary>
    /// Registers a new version for an existing, registered package.
    /// The package is identified by the parent directory of rawPath.
    /// </summary>
    Task<Result> RegisterNewVersionAsync(string rawPath, string? note = null, CancellationToken ct = default);

    /// <summary>Updates note/comment for a version (max 500 chars).</summary>
    Task<Result> UpdateVersionNoteAsync(int versionId, string? note, CancellationToken ct = default);

    /// <summary>
    /// Revokes/cancels a released version from production (sets status to Canceled = 4)
    /// without automatically promoting older obsolete versions, and enqueues sync to Verifier nodes.
    /// </summary>
    Task<Result> CancelVersionAsync(int versionId, string? reasonNote = null, CancellationToken ct = default);

    /// <summary>
    /// Deletes an erroneous, obsolete, or canceled version record from the Master registry (Administrator only).
    /// Active (Actual) versions cannot be physically deleted without first revoking them.
    /// </summary>
    Task<Result> DeleteVersionAsync(int versionId, CancellationToken ct = default);
}
