using MCPGateway.Configuration;
using MCPGateway.Core;
using MCPGateway.Identity;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed class PolicyTests
{
    private static readonly Guid Tenant = Guid.NewGuid(), OtherTenant = Guid.NewGuid();
    private static readonly Guid Api = Guid.NewGuid(), Client = Guid.NewGuid(), Group = Guid.NewGuid();
    private static readonly CallerContext User = new(new("login.microsoftonline.com", false, Tenant, Guid.NewGuid()),
        Api, Client, null, DateTimeOffset.MaxValue, ["read", "write"], ["Engineer"], [Group]);

    private static readonly AccessPolicy.Alternative First = new(false, [Tenant], [Api], [Client],
        ["read", "write"], ["Operator", "Engineer"], [Guid.NewGuid(), Group]);
    private static readonly AccessPolicy.Alternative Second = new(false, [OtherTenant], [], [],
        ["read"], ["Auditor"], []);

    private static PortalAccess Evaluate(CallerContext caller)
    {
        var portal = new PortalDefinition("east", new Uri("https://east.example.org"), [], [Api, Client],
            new AccessPolicy("staff", [First, Second]), []);
        return PortalAccess.Evaluate(portal, caller);
    }

    [Fact]
    public void EveryConditionBelongsToTheSameAlternative()
    {
        Assert.True(Evaluate(User).Allowed);
        Assert.True(Evaluate(User with
        {
            Identity = User.Identity with { TenantId = OtherTenant },
            Groups = [],
            Roles = ["Auditor"],
            Scopes = ["read"]
        }).Allowed);

        foreach (var caller in new[]
        {
            User with { Identity = User.Identity with { TenantId = OtherTenant } },
            User with { Identity = User.Identity with { IsApplication = true } },
            User with { Roles = ["Auditor", "engineer"] },
            User with { Groups = [] },
            User with { ApiAudience = Client },
            User with { EntraApplicationId = Api, OAuthClientId = Client.ToString() },
            User with { Scopes = ["read"], Groups = [] }
        })
        {
            var decision = Evaluate(caller);
            Assert.False(decision.Allowed);
            Assert.Empty(decision.ScopeHint);
        }
    }

    [Fact]
    public void MissingScopeOnlySuggestsOneCompleteAlternative()
    {
        var decision = Evaluate(User with { Scopes = ["read", "Write"] });
        Assert.False(decision.Allowed);
        Assert.Equal(["read", "write"], decision.ScopeHint);
    }

    [Fact]
    public void InteractiveOwnershipAndClientIdentityAreIndependent()
    {
        var proxied = User with { OAuthClientId = Client.ToString() };
        Assert.True(Evaluate(proxied).Allowed);
        Assert.NotEqual(User.ClientKey, proxied.ClientKey);
        Assert.Equal(User.Identity, proxied.InteractivePrincipal);
        var application = User with { Identity = User.Identity with { IsApplication = true } };
        Assert.Null(application.InteractivePrincipal);
    }
}
