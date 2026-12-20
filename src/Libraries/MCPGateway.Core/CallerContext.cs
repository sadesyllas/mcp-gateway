using System.Collections.Immutable;

namespace MCPGateway.Core;

/// <summary>
/// Verified Entra claims for this request. A direct client is identified by its Entra application ID.
/// A proxied client has its own verified OAuth client ID, independent of the proxy's application ID.
/// </summary>
public sealed record CallerContext(
    CallerContext.Principal Identity,
    Guid ApiAudience,
    Guid EntraApplicationId,
    string? OAuthClientId,
    DateTimeOffset ExpiresAt,
    ImmutableArray<string> Scopes,
    ImmutableArray<string> Roles,
    ImmutableArray<Guid> Groups)
{
    /// <summary>A stable principal within an issuer environment, distinct from the client invoking the API.</summary>
    public sealed record Principal(string Environment, bool IsApplication, Guid TenantId, Guid ObjectId);

    /// <summary>Only this principal may enter a connection flow or own interactive grants.</summary>
    public Principal? InteractivePrincipal => Identity.IsApplication ? null : Identity;

    /// <summary>Separates consent even if an OAuth client ID happens to equal a direct application ID.</summary>
    public string ClientKey => OAuthClientId is null ? $"{DirectPrefix}{EntraApplicationId:D}" : ProxyKey(OAuthClientId);

    private const string DirectPrefix = "entra:";

    /// <summary>Persisted consent key for a verified OAuth client.</summary>
    public static string ProxyKey(string clientId) => "oauth:" + clientId;

    /// <summary>Recognize a direct application in a stored consent key without trusting a client-supplied ID.</summary>
    public static bool IsDirectKey(string key) =>
        key.StartsWith(DirectPrefix, StringComparison.Ordinal) && Guid.TryParseExact(key.AsSpan(DirectPrefix.Length), "D", out _);
}
