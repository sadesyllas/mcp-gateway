using MCPGateway.Observability;
using MCPGateway.Configuration;
using MCPGateway.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Identity.Web;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace MCPGateway.Identity;

/// <summary>Registers independent bearer validation and current portal authorization for MCP requests.</summary>
public static class DirectEntra
{
    /// <summary>Named authorization policy. Apply only after trusted portal routing.</summary>
    public const string Policy = "DirectEntra";
    internal const string PortalScope = "mcp.access";

    /// <summary>Bind the validation scheme to the routed portal before considering any token claims.</summary>
    public static void AddDirectEntra(this IServiceCollection services, PortalConfiguration graph,
        Func<HttpContext, string?>? referenceScheme = null)
    {
        var authentication = services.AddAuthentication().AddPolicyScheme(Policy, null, options =>
            options.ForwardDefaultSelector = context => referenceScheme?.Invoke(context) ?? Scheme(context.Features.GetRequiredFeature<PortalDefinition>()));

        foreach (var portal in graph.Portals.Values.DistinctBy(p => p.Id))
        {
            var scheme = Scheme(portal);
            authentication.AddMicrosoftIdentityWebApi(options =>
            {
                options.MapInboundClaims = false;
                options.SaveToken = false;
                options.IncludeErrorDetails = false;
                options.BackchannelHttpHandler = new EntraBackchannel();
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidAudiences = portal.ApiAudiences.Select(id => id.ToString("D")),
                    IgnoreTrailingSlashWhenValidatingAudience = false,
                    IssuerValidatorUsingConfiguration = (issuer, token, _, configuration) =>
                        EntraClaims.ValidateIssuer(portal, issuer, token, configuration),
                    TryAllIssuerSigningKeys = false,
                    ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                    ValidTypes = ["JWT"],
                    ValidateIssuerSigningKey = true,
                    ClockSkew = TimeSpan.Zero
                };
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = Receive,
                    OnTokenValidated = context =>
                    {
                        if (context.SecurityToken is JsonWebToken token &&
                            EntraClaims.Read(token) is { } caller && portal.ApiAudiences.Contains(caller.ApiAudience) &&
                            caller.ExpiresAt > context.Options.TimeProvider!.GetUtcNow())
                        {
                            using var authentication = PortalTelemetry.Begin(Operation.DirectAuthentication);
                            authentication?.Complete(Outcome.Success);
                            context.HttpContext.Features.Set(caller);
                        }
                        else
                            context.Fail("Invalid Entra access token.");
                        return Task.CompletedTask;
                    },
                    OnChallenge = Challenge,
                    OnForbidden = Forbidden
                };
            }, identity =>
            {
                identity.Instance = $"https://{EntraClaims.Environment}/";
                identity.TenantId = "organizations";
                identity.ClientId = portal.ApiAudiences[0].ToString("D");
                // The policy, including denial of role-less workloads, runs after authentication.
                identity.AllowWebApiToBeAuthorizedByACL = true;
            }, scheme);
        }

        services.AddAuthorizationBuilder().AddPolicy(Policy, policy => policy.AddAuthenticationSchemes(Policy)
            .RequireAuthenticatedUser().RequireAssertion(context =>
            {
                if (context.Resource is not HttpContext http || http.Features.Get<CallerContext>() is not { } caller)
                    return false;
                var access = PortalAccess.Evaluate(http.Features.GetRequiredFeature<PortalDefinition>(), caller);
                http.Features.Set(access);
                return access.Allowed;
            }));
    }

    // Only the code exchange can supply this feature. Never bind front-channel credentials here.
    private sealed record ExchangedToken(string Value);

    internal static async Task<CallerContext?> ValidateExchangeAsync(HttpContext context, string token)
    {
        context.Features.Set(new ExchangedToken(token));
        var result = await context.AuthenticateAsync(Scheme(context.Features.GetRequiredFeature<PortalDefinition>()));
        return result.Succeeded ? context.Features.Get<CallerContext>() : null;
    }

    private static string Scheme(PortalDefinition portal) => $"{Policy}:{portal.Id}";

    private static Task Receive(MessageReceivedContext context)
    {
        if (context.HttpContext.Features.Get<ExchangedToken>() is { } exchanged)
        {
            context.Token = exchanged.Value;
            return Task.CompletedTask;
        }
        var headers = context.Request.Headers.Authorization;
        if (context.Request.Query.ContainsKey("access_token") ||
            (headers.Count > 0 && (headers is not [string value] || !CompactBearer(value))))
            context.Fail("Expected one compact bearer token.");
        return Task.CompletedTask;
    }

    private static bool CompactBearer(string value) =>
        value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) &&
        value.Count(c => c == '.') == 2 &&
        !value.AsSpan(7).TrimStart(' ').ContainsAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_.");

    private static Task Challenge(JwtBearerChallengeContext context)
    {
        using var authentication = PortalTelemetry.Begin(Operation.DirectAuthentication);
        authentication?.Complete(context.AuthenticateFailure is SecurityTokenExpiredException
            ? Outcome.Expired : Outcome.Unauthorized);
        context.HandleResponse();
        return Challenge(context.HttpContext, context.AuthenticateFailure is not null);
    }

    internal static Task Challenge(HttpContext context, bool invalid)
    {
        var portal = context.Features.GetRequiredFeature<PortalDefinition>();
        var metadata = new Uri(portal.Origin, "/.well-known/oauth-protected-resource/mcp");
        var error = !invalid ? "" : ", error=\"invalid_token\"";
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{metadata}\", scope=\"{PortalScope}\"{error}";
        return Task.CompletedTask;
    }

    private static Task Forbidden(ForbiddenContext context) => Forbidden(context.HttpContext);

    internal static Task Forbidden(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        if (context.Features.Get<PortalAccess>() is { ScopeHint.IsEmpty: false } access &&
            access.ScopeHint.All(scope => scope.All(c => c is >= '!' and <= '~' and not '"' and not '\\')))
            context.Response.Headers.WWWAuthenticate =
                $"Bearer error=\"insufficient_scope\", scope=\"{string.Join(' ', access.ScopeHint)}\"";
        return Task.CompletedTask;
    }
}
