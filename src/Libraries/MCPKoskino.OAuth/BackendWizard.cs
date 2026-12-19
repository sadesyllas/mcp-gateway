using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using MCPKoskino.Backends;
using MCPKoskino.Configuration;
using MCPKoskino.Core;
using MCPKoskino.Identity;
using MCPKoskino.Observability;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using static MCPKoskino.OAuth.InteractionStore;

namespace MCPKoskino.OAuth;

internal sealed class BackendWizard(InteractionStore interactions, BackendOAuth provider, IGrantStore grants,
    IDataProtectionProvider protection, TimeProvider time)
{
    internal sealed record Selection(string Binding, Guid? Generation, BackendOAuth.Provider? Provider = null,
        string? Summary = null);

    private const string PrincipalCookie = "__Host-portal-user";
    private const string Complete = "/connections/complete/";
    private static BackendDefinition? First(PortalDefinition portal) =>
        portal.Backends.FirstOrDefault(b => b.Auth is BackendAuthentication.OAuth);
    internal static bool Enabled(PortalDefinition portal) => First(portal) != null;

    private static string Binding(BackendDefinition backend) =>
        JsonSerializer.Serialize(new { backend.Id, backend.Endpoint, backend.AllowPrivate, Auth = (BackendAuthentication.OAuth)backend.Auth });

    private static CookieOptions Cookie(DateTimeOffset deadline) => new()
    {
        Secure = true,
        HttpOnly = true,
        Path = "/",
        SameSite = SameSiteMode.Lax,
        Expires = deadline
    };

    // This cookie can only invalidate a stale tab after an account switch. Authentication still
    // requires the fresh OIDC exchange and the per-operation one-use browser transaction.
    private IDataProtector Principal(PortalDefinition portal) => protection.CreateProtector("portal-user-v1", portal.Id);
    internal void Bind(HttpContext http, PortalDefinition portal, CallerContext caller) =>
        http.Response.Cookies.Append(PrincipalCookie, Principal(portal).Protect(JsonSerializer.Serialize(caller.Identity)),
            Cookie(caller.ExpiresAt));

    internal bool Matches(HttpContext http, PortalDefinition portal, CallerContext caller)
    {
        try
        {
            return http.Request.Cookies[PrincipalCookie] is { } value &&
                Principal(portal).Unprotect(value) == JsonSerializer.Serialize(caller.Identity);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private IBackendGrant? Open(PortalDefinition portal, BackendDefinition backend, Pending pending)
    {
        var now = time.GetUtcNow();
        if (pending.Deadline <= now || pending.Caller is not { } browser || pending.ClientId != browser.OAuthClientId ||
            !PortalSession.MatchesBrowser(browser, portal, now) || !PortalAccess.Evaluate(portal, browser).Allowed ||
            (pending.Direct == null) != (pending.ClientId != null))
            return null;
        var client = pending.Direct ?? browser;
        if (client.Identity != browser.Identity || client.OAuthClientId != pending.ClientId ||
            client.ExpiresAt <= now || !PortalAccess.Evaluate(portal, client).Allowed)
            return null;
        var limit = new[] { pending.Deadline, browser.ExpiresAt, client.ExpiresAt }.Min();
        return grants.Open(portal.Id, backend.Id, client with { ExpiresAt = limit });
    }

    internal async Task ShowAsync(HttpContext http, PortalDefinition portal, Pending pending)
    {
        var backend = First(portal)!;
        if (Open(portal, backend, pending) is not { } grant ||
            pending.Direct != null && !Matches(http, portal, pending.Caller!))
        {
            http.Response.StatusCode = 403;
            return;
        }
        var auth = (BackendAuthentication.OAuth)backend.Auth;
        var current = await grant.ReadAsync(http.RequestAborted);
        var csrf = await interactions.IssueFormAsync(http, portal, "backend", pending with
        {
            Selection = new(Binding(backend), current?.Generation)
        });
        var encode = HtmlEncoder.Default;
        var client = pending.ClientId ?? $"Entra application {pending.Direct!.EntraApplicationId:D}";
        var retained = current == null ? "" : $"""
            <p>Existing connection from {current.AuthorizedAt:u}. Provider account {encode.Encode(current.Account ?? "not reported")}.
            Granted scopes <code>{encode.Encode(string.Join(' ', current.Scopes))}</code>.</p>
            <p>Replacing this connection removes access for all other clients. Skipping keeps existing permissions.</p>
            <button name="action" value="approve">Allow this client to use the existing connection</button>
            """;
        await ConnectionsPage.PageAsync(http, $"""
            <p>Only allow <strong>{encode.Encode(client)}</strong> if you recognize it.</p>
            <p>Connecting lets this client use permitted tools on {encode.Encode(backend.Endpoint.AbsoluteUri)}.
            Sign in at {encode.Encode(auth.Issuer.OriginalString)} with the account you want to use.
            Requested scopes <code>{encode.Encode(string.Join(' ', auth.Scopes))}</code>.</p>
            <form method="post" action="/connections/backend">
            <input type="hidden" name="csrf" value="{csrf}">
            {retained}
            <button name="action" value="connect">{(current == null ? "Allow and connect" : "Allow and replace")}</button>
            <button name="action" value="skip">Skip</button>
            <button name="action" value="cancel">Cancel login</button>
            </form>
            """);
    }

    internal async Task ChooseAsync(HttpContext http, PortalDefinition portal, IFormCollection form)
    {
        http.Response.StatusCode = 400;
        var backend = First(portal)!;
        var ct = http.RequestAborted;
        if (form.Count != 2 || await interactions.TakeFormAsync(http, portal, "backend", form)
            is not { Selection: { } selection } pending || selection.Binding != Binding(backend) ||
            !Matches(http, portal, pending.Caller!) || Open(portal, backend, pending) is not { } grant)
            return;
        ClearForm(http, "backend", form);
        switch (form["action"].ToString())
        {
            case "cancel":
                await ConnectionsPage.PageAsync(http, "<p>Login cancelled. Return to your client.</p>");
                return;
            case "skip":
                using (var skip = PortalTelemetry.Begin(Operation.Skip, backend: backend))
                    skip?.Complete(Outcome.Success);
                await SummaryAsync(http, portal, pending, "Skipped. No permissions changed.");
                return;
            case "approve":
                if (selection.Generation is { } generation && await grant.ApproveAsync(generation, ct))
                    await SummaryAsync(http, portal, pending, "Existing connection approved.");
                return;
            case "connect":
                var discovered = await provider.DiscoverAsync(portal, backend, ct);
                var browser = RandomValue();
                var verifier = RandomValue();
                if (await grant.BeginIfCurrentAsync(selection.Generation, browser, verifier, ct) is not { } state)
                    return;
                await interactions.SaveAsync(portal, "backend-callback", state + browser,
                    pending with { Selection = selection with { Provider = discovered } }, ct);
                http.Response.Cookies.Append("__Host-backend." + state, browser, Cookie(pending.Deadline));
                http.Response.Redirect(BackendOAuth.Authorize(portal, backend, discovered, state, verifier));
                return;
        }
    }

    internal async Task ReturnAsync(HttpContext http, PortalDefinition portal)
    {
        http.Response.StatusCode = 400;
        var backend = First(portal)!;
        var request = http.Request;
        var path = request.Path.Value!;
        var ct = http.RequestAborted;
        if (path.StartsWith(Complete, StringComparison.Ordinal))
        {
            var handle = path[Complete.Length..];
            if (!request.QueryString.HasValue && handle.Length == 43 &&
                request.Cookies["__Host-result." + handle] is { Length: 43 } cookie &&
                await interactions.TakeAsync(portal, "backend-result", handle + cookie, ct)
                    is { Selection.Summary: { } result } finished && Matches(http, portal, finished.Caller!) &&
                Open(portal, backend, finished) != null)
            {
                http.Response.Cookies.Delete("__Host-result." + handle, Cookie(finished.Deadline));
                await SummaryAsync(http, portal, finished, result);
            }
            return;
        }

        var query = request.Query;
        if (path != BackendOAuth.Callback(portal, backend).AbsolutePath || query.Any(pair => pair.Value.Count != 1) ||
            query["state"] is not [string state] || state.Length != 43 ||
            request.Cookies["__Host-backend." + state] is not { Length: 43 } browser ||
            await interactions.TakeAsync(portal, "backend-callback", state + browser, ct)
                is not { Selection: { Provider: { } discovered } selection } pending ||
            !Matches(http, portal, pending.Caller!) || selection.Binding != Binding(backend) ||
            Open(portal, backend, pending) is not { } grant ||
            await grant.TakeAsync(browser, state, ct) is not { } transaction)
            return;

        http.Response.Cookies.Delete("__Host-backend." + state, Cookie(pending.Deadline));
        var auth = (BackendAuthentication.OAuth)backend.Auth;
        if ((discovered.RequiresIssuer || query.ContainsKey("iss")) && query["iss"] != auth.Issuer.OriginalString ||
            query.ContainsKey("code") == query.ContainsKey("error"))
            return;

        using var link = PortalTelemetry.Begin(Operation.Link, backend: backend);
        var summary = "Connection declined. No permissions changed.";
        if (query["code"] is [string code])
        {
            if (string.IsNullOrWhiteSpace(code) || code.Any(char.IsControl))
                return;
            var (tokens, scopes) = await provider.ExchangeAsync(portal, backend, discovered, code, transaction, ct);
            if (!await transaction.CommitAsync(tokens, scopes, null, ct))
                return;
            summary = "Connected.";
            link?.Complete(Outcome.Success);
        }
        else
            link?.Complete(Outcome.Rejected);

        // Strip provider parameters before rendering a form. Each tab gets an independent receipt.
        var receipt = RandomValue();
        var secret = RandomValue();
        await interactions.SaveAsync(portal, "backend-result", receipt + secret,
            pending with { Selection = selection with { Summary = summary, Provider = null } }, ct);
        http.Response.Cookies.Append("__Host-result." + receipt, secret, Cookie(pending.Deadline));
        http.Response.Redirect(Complete + receipt);
    }

    private static Task SummaryAsync(HttpContext http, PortalDefinition portal, Pending pending, string summary)
    {
        http.Response.StatusCode = 200;
        return pending.Direct == null
            ? EntraSignIn.FinishPageAsync(http, portal, pending with { Selection = null }, summary + " List tools again after finishing.")
            : ConnectionsPage.PageAsync(http, $"<p>{HtmlEncoder.Default.Encode(summary)} List tools again in your client.</p>");
    }
}
