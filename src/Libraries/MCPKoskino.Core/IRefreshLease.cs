namespace MCPKoskino.Core;

/// <summary>
/// An exclusive, short-lived right to finish provider work. No database transaction stays open.
/// Each operation fails after lease loss, credential change, expiry or disconnect.
/// </summary>
public interface IRefreshLease
{
    /// <summary>A previous owner timed out. Establish safe reuse before sending a rotating token again.</summary>
    bool IsTakeover { get; }

    /// <summary>Install credentials for the same account and scopes, preserving the absolute deadline.</summary>
    Task<bool> CommitAsync(BackendTokens tokens, CancellationToken ct);

    /// <summary>On definitive invalidation, remove this generation, approvals and pending actions.</summary>
    Task<bool> RevokeAsync(CancellationToken ct);

    /// <summary>Release after a known retryable failure. Never release an uncertain rotation as retryable.</summary>
    Task<bool> ReleaseAsync(CancellationToken ct);
}
