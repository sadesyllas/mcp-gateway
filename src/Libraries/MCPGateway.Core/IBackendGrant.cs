namespace MCPGateway.Core;

/// <summary>
/// A single principal's connection. A failed precondition, including expired caller authority, returns false or null.
/// Storage or protection failures throw GrantStoreException and never authorize a fallback.
/// </summary>
public interface IBackendGrant
{
    /// <summary>
    /// Start a consented login with a browser-session binding and PKCE verifier. Return opaque
    /// state, or null if caller authority or the login deadline expires before the write.
    /// </summary>
    Task<string?> BeginAsync(string browser, string verifier, CancellationToken ct);

    /// <summary>Start only if the user still sees the same generation, including no prior grant, and the same registration.</summary>
    Task<string?> BeginIfCurrentAsync(Guid? displayed, BackendRegistration registration, string browser, string verifier, CancellationToken ct);

    /// <summary>Consume state once before exchanging the authorization code, even across replicas.</summary>
    Task<IGrantTransaction?> TakeAsync(string browser, string state, CancellationToken ct);

    /// <summary>Read current metadata. Credentials are withheld until this client has consent.</summary>
    Task<GrantSnapshot?> ReadAsync(CancellationToken ct);

    /// <summary>After explicit consent, approve this client for the displayed account and scopes only.</summary>
    Task<bool> ApproveAsync(Guid generation, CancellationToken ct);

    /// <summary>Claim a single refresh for an approved, refreshable version. Re-read after contention.</summary>
    Task<IRefreshLease?> TryLeaseAsync(Guid version, TimeSpan duration, CancellationToken ct, Guid? approval = null);

    /// <summary>Stop using a refused bearer only if the submitted credential version is still current.</summary>
    Task<bool> RejectAccessAsync(Guid version, CancellationToken ct, Guid? approval = null);

    /// <summary>Read connection status for the signed-in owner without exposing unapproved credentials.</summary>
    Task<ConnectionStatus?> InspectAsync(CancellationToken ct);

    /// <summary>Remove this client's access and pending replacements while preserving the shared grant.</summary>
    Task<bool> WithdrawAsync(Guid generation, CancellationToken ct);

    /// <summary>Withdraw all clients and pending logins for this portal only, including during first login.</summary>
    Task<bool> RemovePortalAsync(Guid? generation, CancellationToken ct);

    /// <summary>Cancel this portal's login attempts for this owner without changing the grant.</summary>
    Task<bool> CancelLoginsAsync(CancellationToken ct);

    /// <summary>Remove the displayed grant and pending attempts. Return null if stale, otherwise a revocation receipt.</summary>
    Task<DisconnectedGrant?> DisconnectAsync(Guid? generation, CancellationToken ct);

    /// <summary>Delete the specified generation and all pending actions. Use null to cancel a first login.</summary>
    Task<bool> RemoveAsync(Guid? generation, CancellationToken ct);
}
