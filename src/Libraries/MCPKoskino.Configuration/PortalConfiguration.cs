using System.Collections.Frozen;
using System.Collections.Immutable;

namespace MCPKoskino.Configuration;

/// <summary>A startup snapshot. Proxy addresses and portal authorities include no wildcards.</summary>
public sealed record PortalConfiguration(
    FrozenSet<string> TrustedProxies,
    FrozenDictionary<string, PortalDefinition> Portals,
    ImmutableArray<string> Warnings)
{
    /// <summary>Authority allowed to receive provider returns. Never grants portal access.</summary>
    public string? CallbackAuthority { get; } = Portals.Values.FirstOrDefault(p => p.EntraReturn != null)?.EntraReturn?.Authority;
}
