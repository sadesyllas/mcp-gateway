using System.Collections.Immutable;

namespace MCPKoskino.Configuration;

/// <summary>Use Origin for every public URL, including URLs on requests received via an alias.</summary>
public sealed record PortalDefinition(
    string Id,
    Uri Origin,
    ImmutableArray<string> Hosts,
    ImmutableArray<Guid> ApiAudiences,
    AccessPolicy Policy,
    ImmutableArray<BackendDefinition> Backends,
    InteractiveAuthorization? OAuth = null)
{
    /// <summary>The exact resource identifier for MCP requests to this portal.</summary>
    public Uri Resource { get; } = new(Origin, "/mcp");
}
