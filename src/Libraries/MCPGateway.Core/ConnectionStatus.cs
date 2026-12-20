namespace MCPGateway.Core;

/// <summary>Owner-visible connection metadata. An expired row never confers access.</summary>
public sealed record ConnectionStatus(GrantSnapshot? Grant, bool Expired, bool LoginPending, IReadOnlyList<ConnectionStatus.Access> Portals)
{
    /// <summary>Active verified client identities and login activity on one mapping, for impact confirmation.</summary>
    public sealed record Access(string Authority, IReadOnlyDictionary<string, Guid> Approvals, string[] PendingClients)
    {
        public bool Pending => PendingClients.Length != 0;

        /// <summary>A withdrawn and recreated consent is a new approval even for the same client.</summary>
        public bool Covers(Access current) =>
            current.Approvals.All(pair => Approvals.TryGetValue(pair.Key, out var seen) && seen == pair.Value) &&
            current.PendingClients.All(client => PendingClients.Contains(client, StringComparer.Ordinal));

        public override string ToString() => "[protected connection access]";
    }
}
