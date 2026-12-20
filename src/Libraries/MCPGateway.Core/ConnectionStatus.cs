namespace MCPGateway.Core;

/// <summary>Owner-visible connection metadata. An expired row never confers access.</summary>
public sealed record ConnectionStatus(GrantSnapshot? Grant, bool Expired, bool LoginPending, IReadOnlyList<ConnectionStatus.Access> Portals)
{
    /// <summary>Active verified client identities and login activity on one mapping, for impact confirmation.</summary>
    public sealed record Access(string Authority, IReadOnlyList<string> Clients, bool Pending);
}
