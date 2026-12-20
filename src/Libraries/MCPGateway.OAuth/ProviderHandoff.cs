using MCPGateway.Configuration;
using MCPGateway.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using static MCPGateway.OAuth.InteractionStore;

namespace MCPGateway.OAuth;

// Only top-level HTTPS navigation carries a handle. Correlate both hosts before
// visiting either provider so a copied first hop cannot initiate sign-in in another browser.
internal sealed class ProviderHandoff(InteractionStore store)
{
    internal const string Prefix = "/signin-entra";
    private const string Setup = "/entra/setup";
    private const string Confirm = "/entra/confirm";
    private const string Challenge = "/entra/challenge";
    private const string Resume = "/entra/resume";
    private const string BackendSetup = "/backend/setup";
    private const string BackendConfirm = "/backend/confirm";
    private const string BackendChallenge = "/backend/challenge";
    internal const string BackendResume = "/backend/resume";
    private const string PortalCookie = "__Host-portal.return.";
    private const string CallbackCookie = "__Host-callback.return.";

    internal static bool IsRoute(HttpRequest request) =>
        request.Path.StartsWithSegments(Prefix) || request.Path.StartsWithSegments("/entra") || IsBackend(request);

    internal static bool IsBackend(HttpRequest request) =>
        request.Path.StartsWithSegments(BackendReturn.Prefix) || request.Path.StartsWithSegments("/backend");

    internal static bool OnCallbackHost(string path) =>
        path is Setup or Challenge or BackendSetup or BackendChallenge ||
        path.StartsWith(Prefix, StringComparison.Ordinal) || path.StartsWith(BackendReturn.Prefix, StringComparison.Ordinal);

    internal async Task StartEntraAsync(HttpContext http, PortalDefinition portal, string? clientId)
    {
        var now = await store.NowAsync(http.RequestAborted);
        var flow = store.Start(portal, new(http.Request.QueryString.Value!, clientId,
            now + OAuthProxy.InteractionLifetime, Started: now));
        await StartAsync(http, portal, flow);
    }

    internal async Task StartAsync(HttpContext http, PortalDefinition portal, Return flow)
    {
        if (portal.EntraReturn!.Authority == portal.Origin.Authority)
        {
            if (flow.Backend != null)
                flow = flow with { CallbackCookie = Bind(http, flow, CallbackCookie) };
            await ChallengeAsync(http, portal, flow);
        }
        else
            await NavigateAsync(http, portal, flow with { PortalCookie = Bind(http, flow, PortalCookie) },
                flow.Backend == null ? Setup : BackendSetup);
    }

    private static string Bind(HttpContext http, Return flow, string prefix)
    {
        var value = RandomValue();
        http.Response.Cookies.Append(prefix + flow.Transaction, value, new CookieOptions
        {
            Path = "/",
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Expires = flow.Pending.Deadline
        });
        return value;
    }

    internal async Task NavigateAsync(HttpContext http, PortalDefinition portal, Return flow, string stage)
    {
        var origin = OnCallbackHost(stage) ? portal.EntraReturn! : portal.Origin;
        if (await store.IssueReturnAsync(portal, flow, stage, false, http.RequestAborted) is not { } handle)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        http.Response.Redirect(new Uri(origin, stage + "?handoff=" + handle).AbsoluteUri);
    }

    // Let ASP.NET generate its PKCE verifier, nonce, correlation and protected
    // properties. Keep those properties server-side behind the one-use state.
    private async Task ChallengeAsync(HttpContext http, PortalDefinition portal, Return flow)
    {
        if (flow.Backend != null)
        {
            await http.RequestServices.GetRequiredService<BackendWizard>().ChallengeAsync(http, portal, flow);
            return;
        }
        await http.ChallengeAsync(EntraSignIn.Scheme(portal), new AuthenticationProperties
        {
            RedirectUri = flow.Pending.ClientId is null ? "/connections" : "/finish"
        });
        var location = new Uri(http.Response.Headers.Location.ToString());
        var query = QueryHelpers.ParseQuery(location.Query);
        var cookies = http.Response.GetTypedHeaders().SetCookie
            .Where(c => c.Name.ToString().StartsWith("__Host-entra.", StringComparison.Ordinal))
            .ToDictionary(c => c.Name.ToString(), c => c.Value.ToString());
        if (cookies.Count != 2 || query["state"] is not [string oidc] ||
            query["redirect_uri"] != portal.EntraReturn!.AbsoluteUri ||
            await store.IssueReturnAsync(portal, flow with { Oidc = oidc, Correlation = cookies },
                portal.EntraReturn.AbsolutePath, true, http.RequestAborted) is not { } state)
            throw new InvalidOperationException("Incomplete challenge.");
        query["state"] = state;
        http.Response.Headers.Location = QueryHelpers.AddQueryString(location.GetLeftPart(UriPartial.Path), query);
    }

    internal sealed record Resolved(Return Flow, string Handle);

    internal async Task<bool> ResolveAsync(HttpContext http, PortalConfiguration graph)
    {
        var request = http.Request;
        var path = request.Path.Value!;
        var query = request.Query;
        var backendReturn = request.Path.StartsWithSegments(BackendReturn.Prefix, StringComparison.Ordinal);
        var provider = backendReturn || path.StartsWith(Prefix, StringComparison.Ordinal);
        if (!HttpMethods.IsGet(request.Method) || request.Headers.ContainsKey("Authorization") ||
            query[provider ? "state" : "handoff"] is not [string handle] || handle.Length != 43 ||
            !handle.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            (!provider && query.Count != 1))
            return false;
        var flow = await store.ResolveAsync(handle, http.RequestAborted);
        // A wrong backend callback path in a correlated browser must retire that
        // login, so defer its exact path check to the wizard after admission.
        if (flow == null || IsBackend(request) != (flow.Backend != null) ||
            (backendReturn ? !flow.Stage.StartsWith(BackendReturn.Prefix, StringComparison.Ordinal) : flow.Stage != path) ||
            !graph.Portals.TryGetValue(flow.Authority, out var portal) ||
            portal.EntraReturn == null || flow.Backend != null && !BackendWizard.Enabled(portal) || portal.Origin.Authority != flow.Authority ||
            (OnCallbackHost(path) ? portal.EntraReturn : portal.Origin).Authority != request.Host.Value)
            return false;
        var cookies = request.Cookies;
        if (path is Confirm or Resume or BackendConfirm or BackendResume &&
                (flow.PortalCookie == null || cookies[PortalCookie + flow.Transaction] != flow.PortalCookie) ||
            (path is Challenge or BackendChallenge || backendReturn) &&
                (flow.CallbackCookie == null || cookies[CallbackCookie + flow.Transaction] != flow.CallbackCookie) ||
            provider && !backendReturn && (path != portal.EntraReturn.AbsolutePath || !ValidResponse(query, portal) ||
                flow.Correlation == null || flow.Correlation.Any(pair => cookies[pair.Key] != pair.Value)))
            return false;
        http.Features.Set(portal);
        http.Features.Set(new Resolved(flow, handle));
        return true;
    }

    internal static bool ValidFields(IQueryCollection query, bool entra) =>
        query.All(pair => pair.Value is [string value] && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl) &&
            (pair.Key is "state" or "code" or "error" or "error_description" or "error_uri" or "iss" ||
                entra && pair.Key is "session_state" or "client_info")) &&
        query.ContainsKey("code") != query.ContainsKey("error") &&
        (query.ContainsKey("error") || !query.ContainsKey("error_description") && !query.ContainsKey("error_uri"));

    private static bool ValidResponse(IQueryCollection query, PortalDefinition portal) =>
        ValidFields(query, entra: true) &&
        (!query.TryGetValue("iss", out var issuer) || portal.Policy.AnyOf.Where(rule => !rule.IsApplication)
            .SelectMany(rule => rule.Tenants).Any(tenant => issuer == $"https://{EntraClaims.Environment}/{tenant}/v2.0"));

    internal async Task HandleAsync(HttpContext http, PortalDefinition portal, Resolved resolved)
    {
        var flow = resolved.Flow;
        if (!await store.ConsumeAsync(portal, flow, resolved.Handle, http.RequestAborted))
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var clear = new CookieOptions { Path = "/", Secure = true };
        switch (flow.Stage)
        {
            case Setup:
            case BackendSetup:
                await NavigateAsync(http, portal, flow with { CallbackCookie = Bind(http, flow, CallbackCookie) },
                    flow.Backend == null ? Confirm : BackendConfirm);
                break;
            case Confirm:
            case BackendConfirm:
                await NavigateAsync(http, portal, flow, flow.Backend == null ? Challenge : BackendChallenge);
                break;
            case BackendChallenge:
                await ChallengeAsync(http, portal, flow);
                break;
            case Challenge:
                http.Response.Cookies.Delete(CallbackCookie + flow.Transaction, clear);
                await ChallengeAsync(http, portal, flow);
                break;
            case Resume:
                http.Response.Cookies.Delete(PortalCookie + flow.Transaction, clear);
                await EntraSignIn.ShowWizardAsync(http, portal, flow.Pending);
                break;
            case var _ when flow.Backend != null:
                var prefix = flow.Stage == BackendResume ? PortalCookie : CallbackCookie;
                http.Response.Cookies.Delete(prefix + flow.Transaction, clear);
                await http.RequestServices.GetRequiredService<BackendWizard>().HandleAsync(http, portal, null, flow);
                break;
            default:
                // Multiple OIDC schemes can have the same path. Invoke only the
                // handler selected by the authenticated record, never the first match.
                var query = new Dictionary<string, StringValues>(http.Request.Query) { ["state"] = flow.Oidc };
                http.Request.Query = new QueryCollection(query);
                http.Features.Set(flow.Pending);
                var handlers = http.RequestServices.GetRequiredService<IAuthenticationHandlerProvider>();
                if (await handlers.GetHandlerAsync(http, EntraSignIn.Scheme(portal)) is not IAuthenticationRequestHandler handler ||
                    !await handler.HandleRequestAsync())
                    http.Response.StatusCode = StatusCodes.Status400BadRequest;
                break;
        }
    }

    internal Task CompleteAsync(HttpContext http, PortalDefinition portal)
    {
        var pending = http.Features.GetRequiredFeature<Pending>();
        var flow = http.Features.GetRequiredFeature<Resolved>().Flow;
        return flow.PortalCookie == null ? EntraSignIn.ShowWizardAsync(http, portal, pending) :
            NavigateAsync(http, portal, flow with { Pending = pending, Oidc = null, Correlation = null }, Resume);
    }
}
