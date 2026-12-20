using System.Security.Claims;
using System.Text.Json;
using MCPGateway.Configuration;
using MCPGateway.Core;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace MCPGateway.OAuth;

// Only verified policy inputs go into the encrypted code and token payloads. A random subject
// also avoids writing the user's directory identifiers into OpenIddict's searchable columns.
internal static class PortalSession
{
    private const string CallerClaim = "mcp_caller";
    private const string PortalClaim = "mcp_portal";

    internal static ClaimsPrincipal Create(CallerContext caller, PortalDefinition portal, IMappingRevisions revisions)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity("portal"));
        principal.SetClaim(Claims.Subject, revisions.Session(portal.Id, caller.OAuthClientId!) + "." + Guid.NewGuid().ToString("N"));
        principal.SetClaim(PortalClaim, portal.Id);
        principal.SetClaim(CallerClaim, JsonSerializer.Serialize(caller));
        principal.SetScopes(OAuthProxy.Scope);
        principal.SetResources(portal.Resource.AbsoluteUri);
        principal.SetDestinations(_ => [Destinations.AccessToken]);
        return principal;
    }

    internal static CallerContext? Read(ClaimsPrincipal principal, PortalDefinition portal, DateTimeOffset now, IMappingRevisions revisions, bool access)
    {
        if (principal.GetClaim(PortalClaim) != portal.Id ||
            principal.GetClaim(CallerClaim) is not { } value || !principal.HasScope(OAuthProxy.Scope) ||
            principal.GetAuthorizationId() is null ||
            !(access ? principal.HasAudience(portal.Resource.AbsoluteUri) : principal.HasResource(portal.Resource.AbsoluteUri)))
            return null;

        var caller = JsonSerializer.Deserialize<CallerContext>(value);
        return caller is not null && Matches(caller, portal, now) &&
            revisions.Owns(portal.Id, caller.OAuthClientId!, principal.GetClaim(Claims.Subject) ?? "") ? caller : null;
    }

    internal static bool MatchesBrowser(CallerContext caller, PortalDefinition portal, DateTimeOffset now) =>
        caller.InteractivePrincipal is not null && caller.ExpiresAt > now && portal.OAuth is { } config &&
        caller.ApiAudience == config.Audience && caller.EntraApplicationId == config.ClientId &&
        (caller.OAuthClientId is null || config.Clients.ContainsKey(caller.OAuthClientId));

    internal static bool Matches(CallerContext caller, PortalDefinition portal, DateTimeOffset now) =>
        caller.OAuthClientId is not null && MatchesBrowser(caller, portal, now);
}
