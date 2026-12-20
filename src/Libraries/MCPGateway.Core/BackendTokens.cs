namespace MCPGateway.Core;

/// <summary>Validated credentials from the backend token endpoint. Expiry must be known before storage.</summary>
public sealed class BackendTokens(string access, DateTimeOffset expiresAt, string? refresh = null,
    DateTimeOffset? grantExpiresAt = null, BackendRegistration? registration = null)
{
    /// <summary>Use only with the bound backend, before access expiry.</summary>
    public string Access() => access;

    /// <summary>Use only with the bound token endpoint.</summary>
    public string? Refresh() => refresh;

    public BackendRegistration? Registration { get; } = registration;
    public DateTimeOffset ExpiresAt { get; } = expiresAt;
    public DateTimeOffset? GrantExpiresAt { get; } = grantExpiresAt;
}
