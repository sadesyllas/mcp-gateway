using System.Collections.Immutable;

namespace MCPGateway.Core;

/// <summary>
/// Generation identifies the approved account and scopes. Version changes on each credential write.
/// Access is withheld when expired. Refresh may remain available to an approved client.
/// </summary>
public sealed class GrantSnapshot(Guid generation, Guid version, DateTimeOffset authorizedAt, DateTimeOffset deadline,
    DateTimeOffset storedUntil, DateTimeOffset accessExpiresAt, DateTimeOffset? grantExpiresAt,
    ImmutableArray<string> scopes, string? account, BackendTokens? approvedTokens, DateTimeOffset observedAt,
    DateTimeOffset writtenAt, DateTimeOffset? leaseEnd, Guid? approval = null, string? discoveredIssuer = null)
{
    /// <summary>Fresh on explicit consent after withdrawal, stable through rotation and Keep.</summary>
    public Guid? Approval { get; } = approval;
    public Guid Generation { get; } = generation;
    public Guid Version { get; } = version;
    public DateTimeOffset AuthorizedAt { get; } = authorizedAt;
    public DateTimeOffset Deadline { get; } = deadline;
    public DateTimeOffset StoredUntil { get; } = storedUntil;
    public DateTimeOffset AccessExpiresAt { get; } = accessExpiresAt;
    public DateTimeOffset? GrantExpiresAt { get; } = grantExpiresAt;
    public ImmutableArray<string> Scopes { get; } = scopes;
    public string? Account { get; } = account;
    public BackendRegistration? Registration => approvedTokens?.Registration;
    /// <summary>Public identity for consent, including before this client is approved.</summary>
    public string? DiscoveredIssuer { get; } = discoveredIssuer;
    public bool Approved => approvedTokens != null;

    /// <summary>
    /// Require live access at both the authoritative read and local use. A slow replica cannot
    /// override expiry already observed by the primary. Re-read before dispatch.
    /// </summary>
    public string? Access(DateTimeOffset now) =>
        observedAt < AccessExpiresAt && now < StoredUntil && now < AccessExpiresAt ? approvedTokens?.Access() : null;

    /// <summary>Wait for in-progress rotation even if this replica still sees usable access.</summary>
    public bool RefreshPending => leaseEnd != null;

    /// <summary>Only the primary can decide that ownership has lapsed and permit a takeover.</summary>
    public bool LeaseExpired => leaseEnd <= observedAt;

    /// <summary>Start in the last tenth of access lifetime, no more than one minute early.</summary>
    public bool RefreshDue(DateTimeOffset now)
    {
        if (Refresh(now) == null)
            return false;
        var remaining = AccessExpiresAt - (observedAt > now ? observedAt : now);
        return RefreshPending || remaining <= TimeSpan.Zero ||
            remaining <= TimeSpan.FromMinutes(1) && remaining <= (AccessExpiresAt - writtenAt) / 10;
    }

    /// <summary>Refresh material is never a bearer for the MCP endpoint.</summary>
    public string? Refresh(DateTimeOffset now) => now < StoredUntil ? approvedTokens?.Refresh() : null;
}
