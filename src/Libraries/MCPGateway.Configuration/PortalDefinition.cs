using System.Collections.Immutable;

namespace MCPGateway.Configuration;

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
    /// <summary>Local display labels only. Keys are verified direct calling application IDs.</summary>
    public ImmutableDictionary<Guid, string> DirectApplications { get; internal init; } = ImmutableDictionary<Guid, string>.Empty;

    /// <summary>Exact Web redirect for interactive sign-in, assigned after graph validation.</summary>
    public Uri? EntraReturn { get; internal init; }

    /// <summary>Keep single-tenant challenges tenant-specific even when several portals share a host.</summary>
    public string EntraTenant
    {
        get
        {
            var tenants = Policy.AnyOf.Where(rule => !rule.IsApplication).SelectMany(r => r.Tenants).Distinct().Take(2).ToArray();
            return tenants.Length == 1 ? tenants[0].ToString() : "organizations";
        }
    }

    /// <summary>The exact resource identifier for MCP requests to this portal.</summary>
    public Uri Resource { get; } = new(Origin, "/mcp");
}
