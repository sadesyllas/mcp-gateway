using System.Collections.Immutable;
using System.Text.Json;
using MCPKoskino.Configuration;
using MCPKoskino.Core;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace MCPKoskino.Identity;

internal static class EntraClaims
{
    internal const string Environment = "login.microsoftonline.com";
    private static string Issuer(Guid tenant) => $"https://{Environment}/{tenant:D}/v2.0";

    // Restrict validation to this portal's tenant set without issuer-driven metadata lookup.
    internal static string ValidateIssuer(PortalDefinition portal, string issuer) =>
        portal.Policy.AnyOf.Any(rule => rule.Tenants.Any(tenant => Issuer(tenant) == issuer))
            ? issuer : throw new SecurityTokenInvalidIssuerException("Untrusted Entra issuer.");

    // Read exact JSON types from the signed payload. A ClaimsPrincipal flattens arrays
    // and maps claim names, losing the distinction between e.g. a scope string and a list.
    internal static CallerContext? Read(JsonWebToken token)
    {
        try
        {
            using var document = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(token.EncodedPayload),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            var claims = document.RootElement;
            string? Text(string name) => claims.TryGetProperty(name, out var item) ? item.GetString() : null;
            Guid Id(string name) => Text(name) is { Length: 36 } value && Guid.TryParseExact(value, "D", out var id)
                ? id : Guid.Empty;

            var tenant = Id("tid");
            var audience = Id("aud");
            var client = Id("azp");
            var subject = Id("oid");
            if (Text("ver") != "2.0" || Text("iss") != Issuer(tenant) ||
                audience == Guid.Empty || subject == Guid.Empty || client == Guid.Empty ||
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
            var groups = overage ? [] : Strings(claims, "groups")
                .Select(group => Guid.ParseExact(group, "D")).ToImmutableArray();

            return new(new(Environment, application, tenant, subject), audience, client, null,
                token.ValidTo, [.. scopes], roles, groups);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static ImmutableArray<string> Strings(JsonElement claims, string name) =>
        claims.TryGetProperty(name, out var values)
            ? [.. values.EnumerateArray().Select(value => value.GetString() ?? throw new JsonException())]
            : [];
}
