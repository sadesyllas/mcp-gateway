namespace MCPGateway.Core;

/// <summary>One protected provider client. Even a reissued identical ID gets a fresh generation.</summary>
public sealed record BackendRegistration(string Key, Guid Generation, string Binding, string ClientId)
{
    public override string ToString() => "[protected registration]";
}
