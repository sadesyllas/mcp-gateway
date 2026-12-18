using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MCPKoskino.Configuration;
using MCPKoskino.Core;
using MCPKoskino.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace MCPKoskino.OAuth;

internal sealed class ConnectionsPage(InteractionStore interactions, DirectRequests requests, OAuthStore database,
    IDataProtectionProvider protection, TimeProvider time, IOpenIddictAuthorizationManager authorizations,
    IOpenIddictTokenManager tokens)
{
    private const string SessionCookie = "__Host-koskino.";
    private sealed record Session(string Subject, string ClientId, CallerContext.Principal User, DateTimeOffset ExpiresAt);

    private IDataProtector SessionProtector(PortalDefinition portal) =>
        protection.CreateProtector("portal-session-v1", portal.Id, portal.Resource.AbsoluteUri,
            portal.OAuth!.ClientId.ToString(), portal.OAuth.Audience.ToString());

    // Each authorization has a distinct random subject. The cookie only identifies which
    // session to sign out after fresh OIDC. It never authenticates the user or an MCP request.
    internal void Remember(HttpContext http, PortalDefinition portal, CallerContext owner, string subject)
    {
        var session = new Session(subject, owner.OAuthClientId!, owner.Identity, owner.ExpiresAt);
        http.Response.Cookies.Append(SessionCookie + subject, SessionProtector(portal).Protect(JsonSerializer.Serialize(session)),
            new CookieOptions { Secure = true, HttpOnly = true, Path = "/", SameSite = SameSiteMode.Lax, Expires = owner.ExpiresAt });
    }

    private Session? Read(HttpContext http, PortalDefinition portal, string key, CallerContext.Principal user)
    {
        if (!key.StartsWith(SessionCookie, StringComparison.Ordinal) || http.Request.Cookies[key] is not { } cookie)
            return null;
        try
        {
            var session = JsonSerializer.Deserialize<Session>(SessionProtector(portal).Unprotect(cookie));
            return session is not null && key == SessionCookie + session.Subject && session.User == user &&
                session.ExpiresAt > time.GetUtcNow() ? session : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    internal async Task ShowAsync(HttpContext http, PortalDefinition portal, InteractionStore.Pending pending)
    {
        var user = pending.Caller!.Identity;
        var body = new StringBuilder("<p>No backends are connected.</p>");
        foreach (var key in http.Request.Cookies.Keys)
        {
            if (Read(http, portal, key, user) is not { } session)
                continue;
            var csrf = await interactions.IssueFormAsync(http, portal, "connections", pending with { Session = session.Subject });
            body.Append($"""
                <form method="post" action="/connections">
                <input type="hidden" name="csrf" value="{csrf}">
                <button name="logout" value="yes">Sign out {HtmlEncoder.Default.Encode(session.ClientId)}</button>
                </form>
                """);
        }
        var clients = await requests.FindAsync(portal, user, http.RequestAborted);
        if (clients.Count > 0)
        {
            var csrf = await interactions.IssueFormAsync(http, portal, "connections", pending);
            body.Append($"""
                <form method="post" action="/connections">
                <input type="hidden" name="csrf" value="{csrf}">
                <fieldset><legend>Select a direct Entra application you recognize</legend>
                """);
            foreach (var client in clients)
                body.Append($"""
                    <label><input type="radio" name="client" value="{client.Handle}" required>
                    {client.Caller.EntraApplicationId:D}</label>
                    """);
            body.Append("</fieldset><button type=\"submit\">Confirm selection</button></form>");
        }
        else
            body.Append("<p>No pending direct clients. List tools in your client and revisit this page.</p>");
        await PageAsync(http, body.ToString());
    }

    internal async Task SubmitAsync(HttpContext http, PortalDefinition portal, IFormCollection form)
    {
        var ct = http.RequestAborted;
        http.Response.StatusCode = StatusCodes.Status400BadRequest;
        if (form.Count != 2)
            return;

        // Roll back ticket consumption on storage failure so sign-out can be retried.
        await using var transaction = await database.Database.BeginTransactionAsync(ct);
        var pending = await interactions.TakeFormAsync(http, portal, "connections", form);
        if (pending?.Caller is not { } caller || !PortalSession.MatchesBrowser(caller, portal, time.GetUtcNow()) ||
            !PortalAccess.Evaluate(portal, caller).Allowed)
            return;

        string summary;
        if (pending.Session is { } subject)
        {
            if (form["logout"] != "yes" || Read(http, portal, SessionCookie + subject, caller.Identity) is null)
                return;
            await authorizations.RevokeBySubjectAsync(subject, ct);
            await tokens.RevokeBySubjectAsync(subject, ct);
            summary = "Signed out of this portal session. Direct Entra credentials keep their own expiry.";
        }
        else
        {
            if (form["client"] is not [string handle] || handle.Length != 43 ||
                await requests.FindAsync(portal, caller.Identity, ct, handle) is not [var client])
                return;
            summary = $"Selected {client.Caller.EntraApplicationId:D}. No backends are connected. List tools again in your client.";
        }
        await transaction.CommitAsync(ct);
        InteractionStore.ClearForm(http, "connections", form);
        if (pending.Session is not null)
            http.Response.Cookies.Delete(SessionCookie + pending.Session, new CookieOptions { Secure = true, Path = "/" });
        await PageAsync(http, $"<p>{summary}</p><a href=\"/connections\">Manage connections</a>");
    }

    private static Task PageAsync(HttpContext http, string body)
    {
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.Headers["Referrer-Policy"] = "strict-origin";
        http.Response.ContentType = "text/html; charset=utf-8";
        return http.Response.WriteAsync($"""
            <!doctype html>
            <html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>MCPKoskino connections</title>
            <main><h1>MCPKoskino connections</h1>{body}</main></html>
            """, http.RequestAborted);
    }
}
