using System.Collections.Immutable;
using System.Text.Json;
using MCPGateway.Configuration;
using MCPGateway.Core;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace MCPGateway.Identity;

internal static class EntraClaims
{
    internal const string Environment = "login.microsoftonline.com";
    private static string Issuer(Guid tenant) => $"https://{Environment}/{tenant:D}/v2.0";

    // Validate the discovery and key issuers independently. IdentityModel also supports
    // v1 tokens and can accept a key matching discovery alone or lacking an issuer.
    internal static string ValidateIssuer(PortalDefinition portal, string issuer, SecurityToken token,
        BaseConfiguration configuration)
    {
        bool CoversIssuer(string? value) =>
            value == issuer || value == $"https://{Environment}/{{tenantid}}/v2.0";

        if (portal.Policy.AnyOf.Any(rule => rule.Tenants.Any(tenant => Issuer(tenant) == issuer)) &&
            configuration is OpenIdConnectConfiguration { JsonWebKeySet: { } jwks } &&
            CoversIssuer(configuration.Issuer) && token.SigningKey?.KeyId is { Length: > 0 } keyId)
        {
            // Work from the snapshot that validated the signature, including during rollover.
            var matches = jwks.Keys.Where(key => key.Kid == keyId).Take(2).ToArray();
            if (matches is [var key] && key.AdditionalData.TryGetValue("issuer", out var scope) &&
                scope is string keyIssuer && CoversIssuer(keyIssuer))
                return issuer;
        }
        throw new SecurityTokenInvalidIssuerException("Untrusted Entra issuer.");
    }

    // Read exact JSON types from the signed payload. A ClaimsPrincipal flattens arrays
    // and maps claim names, losing the distinction between e.g. a scope string and a list.
    internal static CallerContext? Read(JsonWebToken token)
    {
        try
        {
            using var document = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(token.EncodedPayload),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            var claims = document.RootElement;
            // IdentityModel performs lifetime validation but also accepts quoted timestamps.
            if (!claims.TryGetProperty("exp", out var expiry) || expiry.ValueKind != JsonValueKind.Number ||
                (claims.TryGetProperty("nbf", out var start) && start.ValueKind != JsonValueKind.Number))
                return null;

            string? Text(string name) => claims.TryGetProperty(name, out var item) ? item.GetString() : null;
            var tenant = Id(Text("tid"));
            var audience = Id(Text("aud"));
            var client = Id(Text("azp"));
            var subject = Id(Text("oid"));
            if (Text("ver") != "2.0" || Text("iss") != Issuer(tenant) ||
                claims.TryGetProperty("nonce", out _))
                return null;

            var application = Text("idtyp") == "app";
            if (claims.TryGetProperty("idtyp", out _) && !application && Text("idtyp") != "user")
                return null;
            var scopes = Text("scp")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
            if (application ? claims.TryGetProperty("scp", out _) : scopes.Length == 0)
                return null;

            var roles = Strings(claims, "roles");
            // Overage is not evidence of membership. Never dereference a claim source.
            var overage = claims.TryGetProperty("hasgroups", out _) ||
                (claims.TryGetProperty("_claim_names", out var names) && names.TryGetProperty("groups", out _));
            var groups = overage ? [] : Strings(claims, "groups").Select(Id).ToImmutableArray();

            return new(new(Environment, application, tenant, subject), audience, client, null,
                token.ValidTo, [.. scopes], roles, groups);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    // TryParseExact also accepts legacy numeric prefixes and surrounding whitespace.
    private static Guid Id(string? value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty &&
        string.Equals(id.ToString("D"), value, StringComparison.OrdinalIgnoreCase)
            ? id : throw new JsonException();

    private static ImmutableArray<string> Strings(JsonElement claims, string name) =>
        claims.TryGetProperty(name, out var values)
            ? [.. values.EnumerateArray().Select(value => value.GetString() ?? throw new JsonException())]
            : [];
}
