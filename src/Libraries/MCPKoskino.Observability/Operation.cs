namespace MCPKoskino.Observability;

/// <summary>Fixed operation names across audit events, spans and metric dimensions.</summary>
public enum Operation
{
    Http, Routing, Policy, DirectAuthentication, ReferenceAuthentication, Discovery, List, Call,
    Authorize, Callback, Finish, Token, Revoke, Connections, Logout, ClientMetadata, Entra, Store, Redis, BackendDiscovery, BackendCall, ToolPolicy
}
