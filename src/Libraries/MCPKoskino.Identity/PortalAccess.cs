using MCPKoskino.Observability;
using System.Collections.Immutable;
using MCPKoskino.Configuration;
using MCPKoskino.Core;

namespace MCPKoskino.Identity;

/// <summary>Decision for one request. A scope hint is appropriate only if added scopes alone could grant access.</summary>
public sealed record PortalAccess(bool Allowed, ImmutableArray<string> ScopeHint)
{
    /// <summary>Requires a trusted portal audience and one complete alternative for an authenticated caller.</summary>
    public static PortalAccess Evaluate(PortalDefinition portal, CallerContext caller)
    {
        using var scope = PortalTelemetry.Begin(Operation.Policy);
        var decision = Decide(portal, caller);
        scope?.Complete(decision.Allowed ? Outcome.Success : Outcome.Forbidden);
        return decision;
    }

    private static PortalAccess Decide(PortalDefinition portal, CallerContext caller)
    {
        ImmutableArray<string> hint = [];
        if (!portal.ApiAudiences.Contains(caller.ApiAudience))
            return new(false, hint);

        foreach (var rule in portal.Policy.AnyOf)
        {
            if (rule.IsApplication != caller.Identity.IsApplication ||
                !rule.Tenants.Contains(caller.Identity.TenantId) ||
                !Matches(rule.Audiences, caller.ApiAudience) ||
                !Matches(rule.ClientIds, caller.EntraApplicationId) ||
                (!rule.AnyRole.IsEmpty && !rule.AnyRole.Any(caller.Roles.Contains)) ||
                (!rule.AnyGroup.IsEmpty && !rule.AnyGroup.Any(caller.Groups.Contains)))
                continue;

            if (rule.RequiredScopes.All(caller.Scopes.Contains))
                return new(true, []);
            if (hint.IsEmpty)
                hint = rule.RequiredScopes;
        }
        return new(false, hint);
    }

    private static bool Matches(ImmutableArray<Guid> filter, Guid value) => filter.IsEmpty || filter.Contains(value);
}
