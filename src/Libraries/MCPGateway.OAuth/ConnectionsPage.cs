using MCPGateway.Observability;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MCPGateway.Configuration;
using MCPGateway.Core;
using MCPGateway.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;

namespace MCPGateway.OAuth;

internal sealed class ConnectionsPage(InteractionStore interactions, DirectRequests requests, OAuthStore database,
    IDataProtectionProvider protection, TimeProvider time, IOpenIddictAuthorizationManager authorizations,
    IOpenIddictTokenManager tokens, CatalogHealth health, IMappingRevisions revisions)
{
    // Stable wire prefix for existing browser sessions, including logout.
    private const string SessionCookie = "__Host-koskino.";
    private sealed record Session(string Subject, string ClientId, CallerContext.Principal User, DateTimeOffset ExpiresAt,
        DateTimeOffset? StartedAt);

    private IDataProtector SessionProtector(PortalDefinition portal) =>
        protection.CreateProtector("portal-session-v1", portal.Id, portal.Resource.AbsoluteUri,
            portal.OAuth!.ClientId.ToString(), portal.OAuth.Audience.ToString());

    // Each authorization has a distinct random subject. The cookie only identifies which
    // session to sign out after fresh OIDC. It never authenticates the user or an MCP request.
    internal void Remember(HttpContext http, PortalDefinition portal, CallerContext owner, string subject)
    {
        var session = new Session(subject, owner.OAuthClientId!, owner.Identity, owner.ExpiresAt, time.GetUtcNow());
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
                revisions.Owns(portal.Id, session.ClientId, session.Subject) && session.ExpiresAt > time.GetUtcNow() ? session : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private async Task AppendSessionsAsync(HttpContext http, PortalDefinition portal, InteractionStore.Pending pending,
        StringBuilder body)
    {
        var sessions = http.Request.Cookies.Keys.Select(key => Read(http, portal, key, pending.Caller!.Identity))
            .OfType<Session>().ToDictionary(session => session.Subject);
        if (sessions.Count == 0)
            return;

        // A cookie can outlive an abandoned code or a revoked token. Read both entry statuses
        // together so a code being exchanged cannot disappear between two separate queries.
        var subjects = sessions.Keys.ToArray();
        var now = time.GetUtcNow().UtcDateTime;
        var entries = await database.Set<OpenIddictEntityFrameworkCoreToken>()
            .Where(token => subjects.Contains(token.Subject!) && token.Authorization!.Status == OpenIddictConstants.Statuses.Valid &&
                token.Status == OpenIddictConstants.Statuses.Valid && token.ExpirationDate > now &&
                (token.Type == OpenIddictConstants.TokenTypeIdentifiers.AccessToken ||
                 token.Type == OpenIddictConstants.TokenTypeIdentifiers.Private.AuthorizationCode))
            .Select(token => new { Subject = token.Subject!, token.Type, token.CreationDate })
            .ToListAsync(http.RequestAborted);

        // Older cookies lack the precise completion time. Use the store's timestamp for those.
        var active = entries.Select(entry => new
        {
            Session = sessions[entry.Subject],
            Started = sessions[entry.Subject].StartedAt?.UtcDateTime ?? entry.CreationDate,
            State = entry.Type == OpenIddictConstants.TokenTypeIdentifiers.AccessToken ? "active" : "awaiting redemption"
        }).OrderByDescending(item => item.Started).ThenBy(item => item.Session.Subject, StringComparer.Ordinal);
        foreach (var group in active.GroupBy(item => item.Session.ClientId))
        {
            var position = 0;
            foreach (var item in group)
            {
                var csrf = await interactions.IssueFormAsync(http, portal, "connections", pending with { Session = item.Session.Subject });
                var label = ++position == 1 ? "newest" : $"session {position}";
                body.Append($"""
                    <form method="post" action="/connections">
                    <input type="hidden" name="csrf" value="{csrf}">
                    <button name="logout" value="yes">Sign out {HtmlEncoder.Default.Encode(group.Key)} — {label}, {item.Started:u}, {item.State}</button>
                    </form>
                    """);
            }
        }
    }

    internal async Task ShowAsync(HttpContext http, PortalDefinition portal, InteractionStore.Pending pending)
    {
        var user = pending.Caller!.Identity;
        var body = new StringBuilder(BackendWizard.Enabled(portal)
            ? "<p>Select a pending client to review backend access.</p>" : "<p>No backends are connected.</p>");
        if (health.IsDegraded(portal))
            body.Append("<p>This replica recently had trouble listing tools for this portal. Some tools may be missing. Try listing again.</p>");
        await AppendSessionsAsync(http, portal, pending, body);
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
        if (BackendWizard.Enabled(portal))
            body.Append(await http.RequestServices.GetRequiredService<BackendWizard>().ManagementAsync(http, portal, pending));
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
            if (form["logout"] != "yes" || Read(http, portal, SessionCookie + subject, caller.Identity) is not { } session)
                return;
            interactions.RequireBefore(session.ExpiresAt);
            // Match redemption order. Do not retain any connection login row
            // while waiting for an in-flight token exchange on this session.
            await authorizations.RevokeBySubjectAsync(subject, ct);
            await tokens.RevokeBySubjectAsync(subject, ct);
            if (!await interactions.CurrentAsync(portal, pending, ct) ||
                BackendWizard.Enabled(portal) &&
                !await http.RequestServices.GetRequiredService<BackendWizard>().LogoutAsync(http, portal, pending))
                return;
            await interactions.CancelAsync(portal, caller, null, ct);
            summary = "Signed out of this portal session. Pending connections cancelled. Backend grants were kept. Direct Entra credentials keep their own expiry.";
        }
        else
        {
            if (form["client"] is not [string handle] || handle.Length != 43 ||
                await requests.FindAsync(portal, caller.Identity, ct, handle) is not [var client])
                return;
            pending = pending with { Direct = client.Caller, Deadline = client.Deadline < pending.Deadline ? client.Deadline : pending.Deadline };
            summary = $"Selected {client.Caller.EntraApplicationId:D}. No backends are connected. List tools again in your client.";
        }
        if (!await interactions.TryCommitAsync(pending, ct))
            return;
        if (pending.Session is not null)
        {
            if (BackendWizard.Enabled(portal))
                BackendWizard.ClearPrincipal(http, pending);
            using var logout = PortalTelemetry.Begin(Operation.Logout);
            logout?.Complete(Outcome.Success);
        }
        InteractionStore.ClearForm(http, "connections", form);
        if (pending.Session is not null)
            http.Response.Cookies.Delete(SessionCookie + pending.Session, new CookieOptions { Secure = true, Path = "/" });
        if (pending.Direct != null && BackendWizard.Enabled(portal))
        {
            await http.RequestServices.GetRequiredService<BackendWizard>().ShowAsync(http, portal, pending);
            return;
        }
        await PageAsync(http, $"<p>{summary}</p><a href=\"/connections\">Manage connections</a>");
    }

    internal static Task RestartAsync(HttpContext http) =>
        PageAsync(http, "<p>This request is no longer available. Restart login in your client or visit " +
            "<a href='/connections'>Connections</a>. Completed connections are retained.</p>", 400, hasForm: false);

    internal static Task PageAsync(HttpContext http, string body, int status = 200, bool hasForm = true)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "text/html; charset=utf-8";
        return http.Response.WriteAsync($"""
            <!doctype html>
            <html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="referrer" content="{(hasForm ? "strict-origin" : "no-referrer")}">
            <title>MCPGateway connections</title>
            <main><h1>MCPGateway connections</h1>{body}</main></html>
            """, http.RequestAborted);
    }
}
