using System.Text;
using static MCPKoskino.Configuration.BackendAuthentication;

namespace MCPKoskino.Configuration;

internal sealed class AuthenticationReader(string secretDirectory)
{
    internal BackendAuthentication Read(Field auth)
    {
        if (auth.Element.ValueKind != System.Text.Json.JsonValueKind.Object)
            throw auth.Error();
        var mode = auth["mode"];
        return mode.Token() switch
        {
            "interactiveOAuth" => ReadOAuth(auth),
            "fixedHeaders" => ReadHeaders(auth, relay: false),
            "opaqueHeaderRelay" => ReadHeaders(auth, relay: true),
            _ => throw mode.Error()
        };
    }

    private OAuth ReadOAuth(Field auth)
    {
        auth.Object("mode", "issuer", "registration", "scopes", "clientId", "clientSecret");
        var issuer = Destination.Https(auth["issuer"]);
        var scopes = auth["scopes"].List(f => f.Token(), optional: true);
        var registration = auth["registration"].Token();
        var id = auth["clientId"];
        var secret = auth["clientSecret"];
        return registration switch
        {
            "dynamic" when id.Missing && secret.Missing => new(issuer, registration, scopes, null, null),
            "preRegistered" => new(issuer, registration, scopes, id.Token(), secret.Missing ? null : Secret(secret)),
            "clientMetadata" when secret.Missing => new(issuer, registration, scopes, Destination.Https(id).OriginalString, null),
            _ => throw auth["registration"].Error("incompatible OAuth settings")
        };
    }

    private Headers ReadHeaders(Field auth, bool relay)
    {
        if (relay)
            auth.Object("mode", "headers", "mappings");
        else
            auth.Object("mode", "headers");

        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var headers = auth["headers"].List(item =>
        {
            item.Object("name", "value", "secret");
            var name = Header(item["name"], targets, source: false);
            var literal = item["value"];
            var secret = item["secret"];
            if (literal.Missing == secret.Missing)
                throw item.Error("specify either value or secret");
            if (!literal.Missing && name.ToLowerInvariant() is "authorization" or "x-api-key" or "api-key")
                throw literal.Error("a secret reference is required");
            return new FixedHeader(name, literal.Missing ? Secret(secret) : new(ValidateValue(literal, literal.Text())));
        }, optional: relay);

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
        if (string.IsNullOrWhiteSpace(value) || value.Length > 8192 || value.Any(c => c is < ' ' or > '~'))
            throw field.Error("invalid header value");
        return value;
    }

    internal ProtectedValue Secret(Field reference)
    {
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
