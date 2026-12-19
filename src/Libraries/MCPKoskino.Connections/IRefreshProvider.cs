using MCPKoskino.Configuration;
using MCPKoskino.Core;

namespace MCPKoskino.Connections;

/// <summary>One exchange with the configured provider, never involving portal tokens.</summary>
public interface IRefreshProvider
{
    /// <summary>Only a validated success can provide tokens. Uncertainty forbids another exchange.</summary>
    public enum Status { Success, InvalidGrant, Unavailable, Uncertain, Stale }

    /// <summary>Discover the bound provider, fence the dispatch, and submit at most once.</summary>
    Task<(Status Result, BackendTokens? Tokens)> RefreshAsync(PortalDefinition portal, BackendDefinition backend,
        GrantSnapshot current, IRefreshLease lease, CancellationToken ct);
}
