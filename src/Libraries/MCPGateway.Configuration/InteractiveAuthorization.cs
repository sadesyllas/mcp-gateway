using System.Collections.Frozen;
using System.Collections.Immutable;

namespace MCPGateway.Configuration;

/// <summary>One Entra web application and the public MCP clients trusted by a portal.</summary>
public sealed record InteractiveAuthorization(Guid ClientId, BackendAuthentication.ProtectedValue ClientSecret,
    Guid Audience, ImmutableArray<string> Scopes, FrozenDictionary<string, InteractiveAuthorization.Client> Clients)
{
    /// <summary>Optional Entra API scope prefix only. Omission uses the canonical MCP resource.</summary>
    public string? ApplicationIdUri { get; private init; }

    /// <summary>A pinned client ID. Document-based clients must also prove the callback through their metadata.</summary>
    public sealed record Client(string Id, bool UsesMetadata, ImmutableArray<string> Redirects)
    {
        /// <summary>RFC 8252 permits a runtime port only for numeric native loopback redirects.</summary>
        public static string? RegistrationUri(string value, bool preRegistered = false)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
                uri.UserInfo.Length != 0 || value.IndexOfAny(['#', '?', '\\']) >= 0 ||
                uri.Port == 0 || uri.AbsoluteUri != value)
                return null;
            if (uri.Scheme == "https")
                return value;
            // Claude Code uses localhost even with a fixed callback port. Permit only a
            // literal deployment-approved callback. Never resolve hostnames to match redirects.
            if (preRegistered && !uri.IsDefaultPort && value == $"http://localhost:{uri.Port}/callback")
                return value;
            return uri.Scheme == "http" && uri.Host is "127.0.0.1" or "[::1]"
                ? $"http://{uri.Host}{uri.AbsolutePath}" : null;
        }
    }

    internal static InteractiveAuthorization? Read(Field root, AuthenticationReader secrets,
        ImmutableArray<Guid> audiences, AccessPolicy policy)
    {
        if (root.Missing)
            return null;
        root.Object("clientId", "clientSecret", "audience", "applicationIdUri", "scopes", "clients");
        var client = root["clientId"].GuidValue();
        var audience = root["audience"].GuidValue();
        var scopes = root["scopes"].List(f => f.IdentifierWithDots());
        if (!audiences.Contains(audience) || audiences.Contains(client) ||
            !policy.AnyOf.Any(rule => !rule.IsApplication &&
                (rule.ClientIds.IsEmpty || rule.ClientIds.Contains(client)) &&
                (rule.Audiences.IsEmpty || rule.Audiences.Contains(audience)) &&
                rule.RequiredScopes.All(scopes.Contains)))
            throw root.Error("incompatible delegated registration or scopes");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var clients = root["clients"].List(item =>
        {
            item.Object("id", "registration", "redirectUris");
            var document = item["registration"].Token() switch
            {
                "preRegistered" => false,
                "clientMetadata" => true,
                _ => throw item["registration"].Error()
            };
            var id = document ? Destination.Https(item["id"]).AbsoluteUri : item["id"].IdentifierWithDots();
            if (id.Length > 100 || !ids.Add(id) || id != item["id"].Token() ||
                (document && new Uri(id).AbsolutePath == "/"))
                throw item["id"].Error("invalid or duplicate client identifier");
            var redirects = item["redirectUris"].List(field =>
            {
                var value = field.Token();
                if (value.StartsWith("https:", StringComparison.Ordinal))
                    _ = Destination.Https(field);
                return Client.RegistrationUri(value, preRegistered: !document) ?? throw field.Error("expected HTTPS, IP loopback or a pre-registered fixed localhost callback");
            });
            return new Client(id, document, redirects);
        });
        return new(client, secrets.Secret(root["clientSecret"]), audience, scopes,
            clients.ToFrozenDictionary(c => c.Id, StringComparer.Ordinal))
        {
            ApplicationIdUri = ReadApplicationIdUri(root["applicationIdUri"], audience)
        };
    }

    private static string? ReadApplicationIdUri(Field field, Guid audience)
    {
        if (field.Missing)
            return null;
        var value = field.Token();
        if (value == $"api://{audience:D}")
            return value;

        // Never resolve the identifier or normalize a different scope into the requested one.
        var uri = Destination.Https(field);
        if (uri.HostNameType != UriHostNameType.Dns || uri.Host.Contains('_') || uri.Host.Length > 253 ||
            uri.Host.Split('.').Any(label => label.Length is 0 or > 63 || label.StartsWith('-') || label.EndsWith('-')) ||
            value != uri.AbsoluteUri.TrimEnd('/') || uri.AbsolutePath.Contains("//", StringComparison.Ordinal) ||
            uri.AbsolutePath.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '.' or '-' or '_' or '~')))
            throw field.Error("expected a canonical HTTPS identifier or api:// followed by the audience GUID");
        return value;
    }
}
