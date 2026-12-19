using System.Collections.Immutable;

namespace MCPKoskino.Core;

/// <summary>
/// Generation identifies the approved account and scopes. Version changes on each credential write.
/// Access is withheld when expired. Refresh may remain available to an approved client.
/// </summary>
public sealed class GrantSnapshot(Guid generation, Guid version, DateTimeOffset authorizedAt, DateTimeOffset deadline,
    DateTimeOffset storedUntil, DateTimeOffset accessExpiresAt, DateTimeOffset? grantExpiresAt,
    ImmutableArray<string> scopes, string? account, BackendTokens? approvedTokens, DateTimeOffset observedAt)
{
    public Guid Generation { get; } = generation;
    public Guid Version { get; } = version;
    public DateTimeOffset AuthorizedAt { get; } = authorizedAt;
    public DateTimeOffset Deadline { get; } = deadline;
    public DateTimeOffset StoredUntil { get; } = storedUntil;
    public DateTimeOffset AccessExpiresAt { get; } = accessExpiresAt;
    public DateTimeOffset? GrantExpiresAt { get; } = grantExpiresAt;
    public ImmutableArray<string> Scopes { get; } = scopes;
    public string? Account { get; } = account;
    public bool Approved => approvedTokens != null;

    /// <summary>
    /// Require live access at both the authoritative read and local use. A slow replica cannot
    /// override expiry already observed by the primary. Re-read before dispatch.
    /// </summary>
    public string? Access(DateTimeOffset now) =>
        observedAt < AccessExpiresAt && now < StoredUntil && now < AccessExpiresAt ? approvedTokens?.Access() : null;

    /// <summary>Refresh material is never a bearer for the MCP endpoint.</summary>
    public string? Refresh(DateTimeOffset now) => now < StoredUntil ? approvedTokens?.Refresh() : null;
}
