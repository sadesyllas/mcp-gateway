using System.Collections.Immutable;

namespace MCPGateway.Configuration;

/// <summary>Each alternative is a complete authorization rule. Conditions cannot cross alternatives.</summary>
public sealed record AccessPolicy(string Id, ImmutableArray<AccessPolicy.Alternative> AnyOf)
{
    /// <summary>Empty optional filters mean omitted. Delegated callers require scopes and applications require roles.</summary>
    public sealed record Alternative(bool IsApplication, ImmutableArray<Guid> Tenants, ImmutableArray<Guid> Audiences,
        ImmutableArray<Guid> ClientIds, ImmutableArray<string> RequiredScopes, ImmutableArray<string> AnyRole,
        ImmutableArray<Guid> AnyGroup);
}
