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

    internal sealed record Registration(ImmutableArray<Guid> Audiences, InteractiveAuthorization? Proxy);

    internal static Registration Read(Field root, AuthenticationReader secrets, Identities identities)
    {
        root.Object("apiAudiences", "proxy");
        var audiences = root["apiAudiences"].List(f => identities.Resolve(f), optional: true, allowEmpty: true);
        var proxy = root["proxy"];
        if (proxy.Missing)
            return audiences.IsEmpty ? throw root["apiAudiences"].Error() : new(audiences, null);

        proxy.Object("clientId", "clientSecretFile", "clientSecretEnv", "audience", "applicationIdUri", "scopes");
        var client = identities.Resolve(proxy["clientId"]);
        var identifier = proxy["applicationIdUri"];
        string? uri = null;
        Guid? derived = null;
        if (!identifier.Missing)
        {
            var raw = identifier.Token();
            if (raw.StartsWith("api://", StringComparison.Ordinal))
            {
                derived = identities.Resolve(identifier, raw[6..], Identities.Applications);
                uri = $"api://{derived:D}";
                if (!audiences.Contains(derived.Value))
                    audiences = audiences.Add(derived.Value);
            }
            else
                uri = HttpsIdentifier(identifier);
        }

        var selection = proxy["audience"];
        var audience = !selection.Missing ? identities.Resolve(selection) :
            derived ?? (audiences.Length == 1 ? audiences[0] : throw selection.Error("specify one trusted API audience"));
        if (!audiences.Contains(audience) || audiences.Contains(client) || derived != null && audience != derived)
            throw selection.Error("incompatible delegated registration");
        return new(audiences, new(client, secrets.Secret(proxy, "clientSecret"), audience,
            proxy["scopes"].List(f => f.IdentifierWithDots()), FrozenDictionary<string, Client>.Empty)
        {
            ApplicationIdUri = uri
        });
    }

    internal static InteractiveAuthorization? Bind(Field root, InteractiveAuthorization? proxy,
        AccessPolicy policy, Dictionary<string, Client> clients)
    {
        if (proxy == null)
            return root.Missing ? null : throw root.Error("clients require portal OAuth");
        if (!policy.AnyOf.Any(rule => !rule.IsApplication &&
                rule.ClientIds.Contains(proxy.ClientId) &&
                (rule.Audiences.IsEmpty || rule.Audiences.Contains(proxy.Audience)) &&
                rule.RequiredScopes.All(proxy.Scopes.Contains)))
            throw root.Error("incompatible delegated registration or scopes");

        root.Object("registered", "allowRegistration");
        if (!root["allowRegistration"].Missing && root["allowRegistration"].Boolean())
            throw root.Error("automatic registration is not supported");
        var chosen = root["registered"].List(item => ConfigurationLoader.Resolve(clients, item));
        if (chosen.DistinctBy(c => c.Id).Count() != chosen.Length)
            throw root.Error("duplicate client identifier");
        return proxy with { Clients = chosen.ToFrozenDictionary(c => c.Id, StringComparer.Ordinal) };
    }

    internal static Client ReadClient(Field item, string filename)
    {
        item.Object("clientId", "registration", "redirectUris");
        var document = !item["registration"].Missing && item["registration"].Token() switch
        {
            "preRegistered" => false,
            "clientMetadata" => true,
            _ => throw item["registration"].Error()
        };
        var field = item["clientId"];
        var id = document ? Destination.Https(field).AbsoluteUri : field.Missing ? filename : field.IdentifierWithDots();
        if (id.Length > 100 || document && (id != field.Token() || new Uri(id).AbsolutePath == "/"))
            throw field.Error("invalid client identifier");
        var redirects = item["redirectUris"].List(field =>
        {
            var value = field.Token();
            if (value.StartsWith("https:", StringComparison.Ordinal))
                _ = Destination.Https(field);
            return Client.RegistrationUri(value, preRegistered: !document) ?? throw field.Error("expected HTTPS, IP loopback or a pre-registered fixed localhost callback");
        });
        return new Client(id, document, redirects);
    }

    private static string HttpsIdentifier(Field field)
    {
        var value = field.Token();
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
