using System.Text.Json;

namespace MCPGateway.Core;

/// <summary>One protected provider client. Even a reissued identical ID gets a fresh generation.</summary>
public sealed record BackendRegistration(string Key, Guid Generation, string Binding, string ClientId)
{
    /// <summary>Return only the public issuer recorded during automatic discovery.</summary>
    public string? DiscoveredIssuer()
    {
        if (!Binding.StartsWith('{'))
            return null;
        using var document = JsonDocument.Parse(Binding);
        return document.RootElement.TryGetProperty("issuer", out var issuer) ? issuer.GetString() : null;
    }

    public override string ToString() => "[protected registration]";
}
