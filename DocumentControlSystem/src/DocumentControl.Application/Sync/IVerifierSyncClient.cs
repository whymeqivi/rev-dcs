namespace DocumentControl.Application.Sync;

/// <summary>
/// Dispatches a signed synchronization batch to a single Verifier edge node over HTTP(S).
/// </summary>
public interface IVerifierSyncClient
{
    /// <summary>
    /// Sends a signed batch of version records to the target node.
    /// </summary>
    /// <param name="baseUrl">Base URL of the Verifier node (e.g. http://127.0.0.1:5100).</param>
    /// <param name="routeToken">Dynamic sync route token.</param>
    /// <param name="items">Version records to push.</param>
    /// <param name="timeoutSeconds">Per-request timeout.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<SyncDispatchResult> SendBatchAsync(
        string baseUrl,
        string routeToken,
        IReadOnlyList<SyncVersionItem> items,
        int timeoutSeconds,
        CancellationToken ct);

    /// <summary>
    /// Checks the health of a Verifier node.
    /// </summary>
    Task<bool> CheckHealthAsync(
        string baseUrl,
        string healthRouteToken,
        int timeoutSeconds,
        CancellationToken ct);
}
