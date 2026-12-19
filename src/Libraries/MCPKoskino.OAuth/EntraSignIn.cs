using System.Text.Encodings.Web;
using MCPKoskino.Configuration;
using MCPKoskino.Core;
using MCPKoskino.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace MCPKoskino.OAuth;

internal static class EntraSignIn
{
    internal static string Callback(PortalDefinition portal) => "/signin-entra/" + portal.Id;
    private static string Scheme(PortalDefinition portal) => "EntraSignIn:" + portal.Id;

    internal static void Configure(AuthenticationBuilder builder, PortalDefinition portal)
    {
        var config = portal.OAuth!;
        var tenants = portal.Policy.AnyOf.Where(rule => !rule.IsApplication).SelectMany(r => r.Tenants).Distinct().ToArray();
        var tenant = tenants.Length == 1 ? tenants[0].ToString() : "organizations";
        var authority = $"https://{EntraClaims.Environment}/{tenant}";
        builder.AddOpenIdConnect(Scheme(portal), options =>
        {
            options.Authority = authority + "/v2.0";
            options.ClientId = config.ClientId.ToString();
            options.ClientSecret = config.ClientSecret.Reveal();
            options.CallbackPath = Callback(portal);
            options.ResponseType = OpenIdConnectResponseType.Code;
            options.ResponseMode = OpenIdConnectResponseMode.Query;
            options.PushedAuthorizationBehavior = PushedAuthorizationBehavior.Disable;
            options.UsePkce = true;
            options.MapInboundClaims = false;
            options.SaveTokens = false;
            options.SignInScheme = "Browser";
            options.Scope.Clear();
            options.Scope.Add("openid");
            options.Scope.Add("profile");
            var prefix = config.ApplicationIdUri ?? portal.Resource.AbsoluteUri;
            foreach (var scope in config.Scopes)
                options.Scope.Add($"{prefix}/{scope}");
            options.BackchannelHttpHandler = new EntraBackchannel(tenant);
            options.BackchannelTimeout = TimeSpan.FromSeconds(15);
            options.RemoteAuthenticationTimeout = OAuthProxy.InteractionLifetime;
            options.ProtocolValidator.NonceLifetime = OAuthProxy.InteractionLifetime;
            options.CorrelationCookie.Name = "__Host-entra.correlation.";
            options.NonceCookie.Name = "__Host-entra.nonce.";
            foreach (var cookie in new[] { options.CorrelationCookie, options.NonceCookie })
            {
                cookie.Path = "/";
                cookie.SameSite = SameSiteMode.Lax;
                cookie.SecurePolicy = CookieSecurePolicy.Always;
            }
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidAudience = options.ClientId,
                IgnoreTrailingSlashWhenValidatingAudience = false,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                ValidateIssuerSigningKey = true,
                TryAllIssuerSigningKeys = false,
                ClockSkew = TimeSpan.Zero,
                IssuerValidatorUsingConfiguration = (issuer, token, _, configuration) =>
                    EntraClaims.ValidateIssuer(portal, issuer, token, configuration)
            };
            options.Events = new OpenIdConnectEvents
            {
                OnRedirectToIdentityProvider = context =>
                {
                    if (context.ProtocolMessage.IssuerAddress != authority + "/oauth2/v2.0/authorize")
                        throw new InvalidOperationException("Untrusted sign-in endpoint.");
                    return Task.CompletedTask;
                },
                OnAccessDenied = async context =>
                {
                    if (context.Properties?.Items["interaction"] is { } key)
                        await context.HttpContext.RequestServices.GetRequiredService<InteractionStore>()
                            .TakeAsync(portal, "entra", key, context.HttpContext.RequestAborted);
                    context.HandleResponse();
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                },
                OnAuthorizationCodeReceived = async context =>
                {
                    var http = context.HttpContext;
                    var store = http.RequestServices.GetRequiredService<InteractionStore>();
                    if (http.Features.Get<PortalDefinition>() != portal ||
                        context.Properties?.Items["interaction"] is not { } key ||
                        await store.TakeAsync(portal, "entra", key, http.RequestAborted) is not { } pending)
                        context.Fail("Invalid transaction.");
                    else
                        http.Features.Set(pending);
                },
                OnTokenValidated = async context =>
                {
                    var http = context.HttpContext;
                    var pending = http.Features.GetRequiredFeature<InteractionStore.Pending>();
                    if (context.TokenEndpointResponse?.AccessToken is not { Length: > 0 } token ||
                        await DirectEntra.ValidateExchangeAsync(http, token) is not { } caller ||
                        caller.Identity.IsApplication || caller.EntraApplicationId != config.ClientId ||
                        caller.ApiAudience != config.Audience ||
                        context.SecurityToken.Issuer != $"https://{EntraClaims.Environment}/{caller.Identity.TenantId}/v2.0" ||
                        (http.Request.Query.TryGetValue("iss", out var issuer) && issuer != context.SecurityToken.Issuer) ||
                        !SameId(context.Principal?.FindFirst("tid")?.Value, caller.Identity.TenantId) ||
                        !SameId(context.Principal?.FindFirst("oid")?.Value, caller.Identity.ObjectId))
                        context.Fail("Invalid identity.");
                    else
                        http.Features.Set(pending with { Caller = caller with { OAuthClientId = pending.ClientId } });
                },
                // TicketReceived runs after OIDC has validated the nonce. Never issue an ambient login cookie.
                OnTicketReceived = context =>
                {
                    context.HandleResponse();
                    return ShowWizardAsync(context.HttpContext, portal);
                },
                OnRemoteFailure = async context =>
                {
                    context.HandleResponse();
                    if (OAuthStore.IsUnavailable(context.Failure))
                    {
                        OAuthEndpoints.Unavailable(context.Response);
                        return;
                    }

                    // OIDC can discard the exception when a cold replica cannot unprotect
                    // state. Check key storage without loading key material. PrepareAsync
                    // maps a failed read to 503. Bad state with a reachable store stays 400.
                    if (context.Properties is null)
                    {
                        var http = context.HttpContext;
                        var store = http.RequestServices.GetRequiredService<OAuthStore>();
                        _ = await store.DataProtectionKeys.AnyAsync(http.RequestAborted);
                    }
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                }
            };
        });
    }

    private static bool SameId(string? value, Guid expected) =>
        string.Equals(value, expected.ToString(), StringComparison.OrdinalIgnoreCase);

    internal static async Task StartAsync(HttpContext http, PortalDefinition portal, string? clientId)
    {
        var key = InteractionStore.RandomValue();
        var store = http.RequestServices.GetRequiredService<InteractionStore>();
        var started = await store.NowAsync(http.RequestAborted);
        await store.SaveAsync(portal, "entra", key, new(http.Request.QueryString.Value!, clientId,
            started + OAuthProxy.InteractionLifetime, Started: started), http.RequestAborted);
        await http.ChallengeAsync(Scheme(portal), new AuthenticationProperties
        {
            RedirectUri = clientId is null ? "/connections" : "/finish",
            Items = { ["interaction"] = key }
        });
    }

    private static async Task ShowWizardAsync(HttpContext http, PortalDefinition portal)
    {
        var pending = http.Features.GetRequiredFeature<InteractionStore.Pending>();
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        if (pending.Deadline <= now || pending.Caller is not { } caller ||
            !await http.RequestServices.GetRequiredService<InteractionStore>().CurrentAsync(portal, pending, http.RequestAborted) ||
            caller.OAuthClientId != pending.ClientId || !PortalSession.MatchesBrowser(caller, portal, now) ||
            !PortalAccess.Evaluate(portal, caller).Allowed)
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (BackendWizard.Enabled(portal))
        {
            var wizard = http.RequestServices.GetRequiredService<BackendWizard>();
            wizard.Bind(http, portal, caller);
            if (pending.ClientId != null)
            {
                await wizard.ShowAsync(http, portal, pending);
                return;
            }
        }
        if (pending.ClientId is null)
        {
            await http.RequestServices.GetRequiredService<ConnectionsPage>().ShowAsync(http, portal, pending);
            return;
        }
        await FinishPageAsync(http, portal, pending, "No backends will be connected.");
    }

    internal static async Task FinishPageAsync(HttpContext http, PortalDefinition portal, InteractionStore.Pending pending,
        string summary, int status = 200)
    {
        http.Response.StatusCode = status;
        var csrf = await http.RequestServices.GetRequiredService<InteractionStore>()
            .IssueFormAsync(http, portal, "wizard", pending);
        // A no-referrer document posts Origin: null. Keep the same-origin form verifiable
        // without ever sending the callback path, authorization code or state as a referrer.
        http.Response.Headers["Referrer-Policy"] = "strict-origin";
        http.Response.ContentType = "text/html; charset=utf-8";
        await http.Response.WriteAsync($"""
            <!doctype html>
            <html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Authorize MCPKoskino</title>
            <main><h1>Authorize MCPKoskino</h1>
            <p>Allow <strong>{HtmlEncoder.Default.Encode(pending.ClientId!)}</strong> to access this portal?</p>
            <p>{HtmlEncoder.Default.Encode(summary)} Return to your client after finishing.</p>
            <p>If your client stopped waiting, cancel and restart login in the client.
            You can manage this session later at <a href="/connections">Connections</a>.</p>
            <form method="post" action="/finish">
            <input type="hidden" name="csrf" value="{csrf}">
            <button name="action" value="finish">Finish</button>
            <button name="action" value="cancel">Cancel</button>
            </form></main></html>
            """, http.RequestAborted);
    }
}
