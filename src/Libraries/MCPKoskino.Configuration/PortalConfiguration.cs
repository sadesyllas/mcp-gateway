using System.Collections.Frozen;
using System.Collections.Immutable;

namespace MCPKoskino.Configuration;

/// <summary>A startup snapshot. Proxy addresses and portal authorities include no wildcards.</summary>
public sealed record PortalConfiguration(
    FrozenSet<string> TrustedProxies,
    FrozenDictionary<string, PortalDefinition> Portals,
    ImmutableArray<string> Warnings);
