namespace MCPGateway.Core;

/// <summary>Receipt for a conditional removal. Only use the credentials for best-effort provider revocation after commit.</summary>
public sealed class DisconnectedGrant(BackendTokens? credentials)
{
    public BackendTokens? Credentials { get; } = credentials;
}
