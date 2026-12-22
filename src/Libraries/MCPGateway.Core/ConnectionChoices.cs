namespace MCPGateway.Core;

/// <summary>Owner-visible choices, independent of client access. Only the store can commit a change.</summary>
public sealed record ConnectionChoices(ConnectionChoices.Preference Current, string[] Available, string[] Reserved, int Used,
    string[] PendingNames, IReadOnlySet<string> OccupiedPrefixes)
{
    /// <summary>Protect with the browser transaction. The stamp changes even when switching back.</summary>
    public sealed record Preference(string Mapping, string? Name, Guid? Stamp,
        ConnectionStatus.Access? Impact = null, Guid? Version = null, bool Creating = false, string[]? Pending = null, string[]? Attempts = null);
}
