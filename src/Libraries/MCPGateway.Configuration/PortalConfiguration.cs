using System.Collections.Frozen;
using System.Collections.Immutable;

namespace MCPGateway.Configuration;

/// <summary>A startup snapshot. Proxy addresses and portal authorities include no wildcards.</summary>
public sealed record PortalConfiguration(
    FrozenSet<string> TrustedProxies,
    FrozenDictionary<string, PortalDefinition> Portals,
    ImmutableArray<string> Warnings)
{
    /// <summary>Only true when all host sources omit the proxy setting.</summary>
    public bool TrustAllProxies { get; internal init; }

    /// <summary>Null denotes all peers, an empty sequence denotes none.</summary>
    public IEnumerable<string>? ProxyBinding => TrustAllProxies ? null : TrustedProxies.Order(StringComparer.Ordinal);

    /// <summary>Fingerprint of all validated JSON documents, excluding mounted credential values.</summary>
    public string Fingerprint { get; internal init; } = "";

    /// <summary>Minimum age of otherwise disposable OpenIddict tokens and authorizations.</summary>
    public TimeSpan OpenIddictRetention { get; internal init; } = TimeSpan.FromDays(14);

    /// <summary>All active public clients across interactive portals.</summary>
    public string[] ClientIds => Portals.Values.Where(p => p.OAuth != null).SelectMany(p => p.OAuth!.Clients.Keys)
        .Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>Configured OAuth provider slots, including backends temporarily absent from all portals.</summary>
    public ImmutableArray<string> RegistrationKeys { get; internal init; } = [];

    /// <summary>Authority allowed to receive provider returns. Never grants portal access.</summary>
    public string? CallbackAuthority { get; } = Portals.Values.FirstOrDefault(p => p.EntraReturn != null)?.EntraReturn?.Authority;
}
