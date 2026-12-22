namespace MCPGateway.Observability;

/// <summary>Fixed operation names across audit events, spans and metric dimensions.</summary>
public enum Operation
{
    Http, Admission, Routing, Policy, DirectAuthentication, ReferenceAuthentication, Discovery, List, Call,
    Authorize, Callback, Finish, Token, Revoke, Connections, Logout, ClientMetadata, Entra, Store, Grants, GrantCleanup, OAuthCleanup, LeaseContention, BackendDiscovery, BackendCall, ToolPolicy,
    ContinuationStore, Continuation, ContinuationLimit, BackendOAuth, Link, Skip, Disconnect, Withdraw, ProviderRevocation, Refresh, RefreshTakeover, Reconnect,
    BeforeHook, AfterHook
}
