using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MCPGateway.Configuration;

/// <summary>Backend callbacks use the configured sign-in authority, independent of portal mappings.</summary>
public static class BackendReturn
{
    public const string Prefix = "/signin-backend";

    /// <summary>Only providers that identify themselves on every response may share the bare path.</summary>
    public static Uri Redirect(PortalDefinition portal, Uri issuer, bool requiresIssuer) =>
        new(portal.EntraReturn!, requiresIssuer ? Prefix :
            Prefix + "/" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(issuer.OriginalString))));

    /// <summary>Identify the configured registration slot. Exclude portal and tool policy.
    /// The protected registration additionally binds the actual metadata and issued client.</summary>
    public static string Key(PortalDefinition portal, BackendDefinition backend) =>
        Key(portal.EntraReturn!.Authority, backend);

    internal static string Key(string authority, BackendDefinition backend)
    {
        var auth = (BackendAuthentication.OAuth)backend.Auth;
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Authority = authority,
            backend.Id,
            backend.Endpoint,
            backend.AllowPrivate,
            auth,
            Secret = auth.ClientSecret?.Reveal()
        })));
    }
}
