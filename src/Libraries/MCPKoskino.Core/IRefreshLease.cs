namespace MCPKoskino.Core;

/// <summary>
/// An exclusive, short-lived right to finish provider work. No database transaction stays open.
/// Each operation fails after lease loss, credential change, expiry or disconnect.
/// </summary>
public interface IRefreshLease
{
    /// <summary>Upper bound for a provider dispatch, including caller and storage expiry.</summary>
    DateTimeOffset ExpiresAt { get; }

    /// <summary>A previous owner timed out. Establish safe reuse before sending a rotating token again.</summary>
    bool IsTakeover { get; }

    /// <summary>A previous owner could already have submitted the token. Do not send it again.</summary>
    bool RotationUncertain { get; }

    /// <summary>Recheck ownership and durably mark possible dispatch once, before releasing the refresh form.</summary>
    Task<bool> StartExchangeAsync(CancellationToken ct);

    /// <summary>Install credentials for the same account and scopes, preserving the absolute deadline.</summary>
    Task<bool> CommitAsync(BackendTokens tokens, CancellationToken ct);

    /// <summary>On definitive invalidation, remove this generation, approvals and pending actions.</summary>
    Task<bool> RevokeAsync(CancellationToken ct);

    /// <summary>Release after a known retryable failure. Never release an uncertain rotation as retryable.</summary>
    Task<bool> ReleaseAsync(CancellationToken ct);
}
