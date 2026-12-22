using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using static MCPGateway.Configuration.BackendAuthentication;

namespace MCPGateway.Configuration;

internal sealed class AuthenticationReader(string secretDirectory, Identities identities)
{
    internal BackendAuthentication Read(Field auth, Uri endpoint, Dictionary<string, BackendAuthentication> profiles)
    {
        BackendAuthentication result;
        if (auth.Element.ValueKind == JsonValueKind.String)
            result = ConfigurationLoader.Resolve(profiles, auth);
        else if (!auth["use"].Missing)
        {
            auth.Object("use", "scopes", "headers");
            var profile = ConfigurationLoader.Resolve(profiles, auth["use"]);
            result = profile switch
            {
                OAuth oauth when auth["headers"].Missing => auth["scopes"].Missing ? oauth :
                    oauth with { Scopes = Scopes(auth["scopes"]) },
                Headers headers when auth["scopes"].Missing => headers with
                {
                    Fixed = headers.Fixed.AddRange(Fixed(auth["headers"],
                        new(headers.Fixed.Select(h => h.Name).Concat(headers.Mappings.Select(h => h.To)), StringComparer.OrdinalIgnoreCase), true))
                },
                _ => throw auth.Error("unsupported profile override")
            };
        }
        else
            result = Profile(auth, "");

        if (result is OAuth { DiscoverIssuer: true } automatic)
        {
            var origin = endpoint.GetLeftPart(UriPartial.Authority);
            return automatic with { Issuer = Destination.Https(new(JsonSerializer.SerializeToElement(origin), auth.Path)) };
        }
        return result;
    }

    internal BackendAuthentication Profile(Field auth, string id)
    {
        var mode = auth["mode"];
        return mode.Token() switch
        {
            "oauth" => ReadOAuth(auth),
            "headers" => ReadHeaders(auth, relay: false),
            "relay" => ReadHeaders(auth, relay: true),
            _ => throw mode.Error()
        };
    }

    private ImmutableArray<string> Scopes(Field field) => field.List(identities.Scope);

    private OAuth ReadOAuth(Field auth)
    {
        auth.Object("mode", "issuer", "registration", "scopes", "clientId", "clientSecretFile", "clientSecretEnv");
        var discover = auth["issuer"].Missing;
        var issuer = discover ? null! : identities.Issuer(auth["issuer"]);
        var scopes = auth["scopes"].Missing ? [] : Scopes(auth["scopes"]);
        var id = auth["clientId"];
        var registration = auth["registration"].Missing ? id.Missing ? "dynamic" : "preRegistered" : auth["registration"].Token();
        var secret = auth["clientSecretFile"].Missing && auth["clientSecretEnv"].Missing ? null : Secret(auth, "clientSecret");
        var client = registration switch
        {
            "dynamic" when id.Missing && secret == null => null,
            "preRegistered" when !id.Token().Contains('$') => id.Token(),
            "clientMetadata" when secret == null && Destination.Https(id).AbsolutePath != "/" => id.Token(),
            _ => throw auth["registration"].Error("incompatible OAuth settings")
        };
        return new OAuth(issuer, registration, scopes, client, secret) { DiscoverIssuer = discover };
    }

    private ImmutableArray<FixedHeader> Fixed(Field field, HashSet<string> targets, bool optional) =>
        field.List(item =>
        {
            item.Object("name", "value", "secretFile", "secretEnv");
            var name = Header(item["name"], targets, source: false);
            var literal = item["value"];
            if (!literal.Missing && (!item["secretFile"].Missing || !item["secretEnv"].Missing ||
                name.ToLowerInvariant() is "authorization" or "x-api-key" or "api-key" ||
                name.Contains("token", StringComparison.OrdinalIgnoreCase) || name.Contains("secret", StringComparison.OrdinalIgnoreCase)))
                throw literal.Error("a single secret reference is required");
            return new FixedHeader(name, literal.Missing ? Secret(item, "secret") : new(ValidateValue(literal, literal.Text())));
        }, optional: optional);

    private Headers ReadHeaders(Field auth, bool relay)
    {
        if (relay)
            auth.Object("mode", "headers", "mappings");
        else
            auth.Object("mode", "headers");

        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var headers = Fixed(auth["headers"], targets, relay);
        var mappings = auth["mappings"].List(item =>
        {
            item.Object("from", "to", "prefix", "required");
            var from = Header(item["from"], sources, source: true);
            var to = Header(item["to"], targets, source: false);
            var prefix = item["prefix"];
            return new Mapping(from, to, prefix.Missing ? "" : ValidateValue(prefix, prefix.Text()), item["required"].Boolean());
        }, optional: !relay);
        return new Headers(headers, mappings);
    }

    private static string Header(Field field, HashSet<string> seen, bool source)
    {
        var name = field.Token();
        var key = name.ToLowerInvariant();
        if (name.Length > 128 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_`|~".Contains(c)) ||
            !seen.Add(name) || (source && key == "authorization") ||
            key is "host" or "cookie" or "cookie2" or "set-cookie" or "connection" or "keep-alive" or "te" or "trailer" or
                "transfer-encoding" or "upgrade" or "forwarded" or "origin" or "referer" or "accept" or "accept-encoding" or
                "traceparent" or "tracestate" or "baggage" or "request-id" or "correlation-context" or "last-event-id" or
                "via" or "x-real-ip" or "x-request-id" or "b3" or "user-agent" or "expect" ||
            ReservedPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal)))
            throw field.Error("unsafe or duplicate header");
        return name;
    }

    private static readonly string[] ReservedPrefixes =
        ["mcp-", "content-", "x-forwarded-", "proxy-", "sec-", "x-b3-", "x-original-", "x-amzn-trace-"];

    private static string ValidateValue(Field field, string value)
    {
        if (!BackendAuthentication.IsHeaderValue(value))
            throw field.Error("invalid header value");
        return value;
    }

    internal ProtectedValue Secret(Field item, string prefix)
    {
        var reference = item[prefix + "File"];
        var variable = item[prefix + "Env"];
        if (reference.Missing == variable.Missing)
            throw reference.Error("specify one file or environment secret");
        if (!variable.Missing)
        {
            var key = variable.Token();
            if (char.IsAsciiDigit(key[0]) || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
                throw variable.Error("invalid environment variable name");
            return new(ValidateValue(variable, Environment.GetEnvironmentVariable(key) ?? ""));
        }
        var name = reference.Identifier();
        try
        {
            var value = File.ReadAllText(Path.Combine(secretDirectory, name), new UTF8Encoding(false, true));
            // Accept the single line terminator produced by common secret-file tooling.
            if (value.EndsWith('\n'))
                value = value.EndsWith("\r\n", StringComparison.Ordinal) ? value[..^2] : value[..^1];
            return new(ValidateValue(reference, value));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            throw reference.Error("secret is unavailable");
        }
    }
}
