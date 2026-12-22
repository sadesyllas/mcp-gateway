using MCPGateway.Observability;
using System.Security.Cryptography;
using System.Text;
using static MCPGateway.OAuth.PortalPage;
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
    private const string SessionCookie = "__Host-mcpgateway.";
    // Existing sessions on unchanged bindings can still be selected for logout.
    private static readonly string[] SessionPrefixes = [SessionCookie, "__Host-koskino."];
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
        if (SessionPrefixes.FirstOrDefault(prefix => key.StartsWith(prefix, StringComparison.Ordinal)) is not { } prefix ||
            http.Request.Cookies[key] is not { } cookie)
            return null;
        try
        {
            var session = JsonSerializer.Deserialize<Session>(SessionProtector(portal).Unprotect(cookie));
            return session is not null && key == prefix + session.Subject && session.User == user &&
                revisions.Owns(portal.Id, session.ClientId, session.Subject) && session.ExpiresAt > time.GetUtcNow() ? session : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private async Task AppendSessionsAsync(HttpContext http, PortalDefinition portal, InteractionStore.Pending pending,
        StringBuilder body, List<InteractionStore.Form>? forms)
    {
        var sessions = http.Request.Cookies.Keys.Select(key => Read(http, portal, key, pending.Caller!.Identity))
            .OfType<Session>().DistinctBy(session => session.Subject).ToDictionary(session => session.Subject);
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
            SignedIn = entry.Type == OpenIddictConstants.TokenTypeIdentifiers.AccessToken
        }).OrderByDescending(item => item.Started).ThenBy(item => item.Session.Subject, StringComparer.Ordinal);
        foreach (var group in active.GroupBy(item => item.Session.ClientId))
        {
            var position = 0;
            var client = Encode(group.Key);
            foreach (var item in group)
            {
                var csrf = await interactions.IssueFormAsync(http, portal, "connections", pending with { Session = item.Session.Subject }, forms);
                var label = ++position == 1 ? "newest" : $"session {position}";
                var state = item.SignedIn
                    ? $"""<strong><bdi>{client}</bdi></strong> <span class="badge">active</span>"""
                    : $"""<span class="badge waiting">Waiting for <bdi>{client}</bdi> to finish signing in</span>""";
                var action = item.SignedIn ? "Sign out" : "Cancel sign-in";
                body.Append($"""
                    <form method="post" action="/connections">
                    <input type="hidden" name="csrf" value="{csrf}">
                    <div class="session">
                    <div>{state}
                    <p>{label} · {item.Started:u}</p></div>
                    <button name="logout" value="yes" aria-label="{action} {client} — {label}, {item.Started:u}" aria-describedby="session-effect">{action}</button>
                    </div>
                    </form>
                    """);
            }
        }
    }

    private async Task<(Step Stage, string Body)> DashboardAsync(HttpContext http, PortalDefinition portal,
        InteractionStore.Pending pending, List<InteractionStore.Form>? forms)
    {
        var user = pending.Caller!.Identity;
        var body = new StringBuilder();
        var degraded = health.IsDegraded(portal);
        if (degraded)
            body.Append("<p class=notice>This replica recently had trouble listing tools for this portal. Some tools may be missing. Try listing again.</p>");
        var sessions = new StringBuilder();
        await AppendSessionsAsync(http, portal, pending, sessions, forms);
        body.Append("<div class=overview><section><h2>Portal sessions</h2>");
        if (sessions.Length == 0)
            body.Append("<p>No active or pending sessions in this browser.</p>");
        else
            body.Append(sessions).Append("""
                <p id="session-effect">This ends the selected session and cancels all your pending requests on this portal.
                Other sessions and backend connections stay.</p>
                """);
        body.Append("</section>");
        var review = BackendWizard.Enabled(portal);
        var clients = review ? await requests.FindAsync(portal, user, http.RequestAborted) : [];
        if (review)
        {
            body.Append("<section><h2>Applications requesting access</h2>");
            if (clients.Count > 0)
            {
                var csrf = await interactions.IssueFormAsync(http, portal, "connections", pending, forms);
                body.Append($"""
                    <form method="post" action="/connections">
                    <input type="hidden" name="csrf" value="{csrf}">
                    <fieldset><legend>These applications used your Entra identity to discover this portal’s
                    capabilities or list tools. Select one you recognize and check its ID against the
                    application ID from your administrator.</legend>
                    """);
                foreach (var client in clients)
                    body.Append($"""
                        <label><input type="radio" name="client" value="{client.Handle}" required>
                        <bdi>{DirectApplication(portal, client.Caller.EntraApplicationId)}</bdi></label>
                        """);
                body.Append("""
                    </fieldset><p>Opening review grants no access. You decide separately which connections this application may use.</p>
                    <div class="actions"><button type="submit">Review access</button></div></form>
                    """);
            }
            else
                body.Append("""
                    <p>No pending direct clients. List tools in your app, then
                    <a href="/connections">reopen Connections</a>.</p>
                    """);
            body.Append("</section>");
        }
        body.Append("</div>");
        if (review)
            body.Append(await http.RequestServices.GetRequiredService<BackendWizard>().ManagementAsync(http, portal, pending, forms));
        else
            body.Append("<section><h2>Backend connections</h2><p>No backends are connected.</p></section>");
        var stage = degraded ? Step.Recovery : clients.Count > 0 ? Step.Selection : Step.Dashboard;
        return (stage, body.ToString());
    }

    internal async Task ShowAsync(HttpContext http, PortalDefinition portal, InteractionStore.Pending pending)
    {
        var (stage, body) = await DashboardAsync(http, portal, pending, null);
        await RenderAsync(http, stage, "Access overview", "Your connections", body, form: true);
    }

    // The change already committed. A failed refresh must not turn it into
    // a failed action or reveal the previous user's dashboard.
    internal async Task ResultAsync(HttpContext http, PortalDefinition portal, InteractionStore.Pending pending,
        string result, bool global)
    {
        try
        {
            var updated = await RefreshAsync(http, portal, pending);
            if (updated != null)
            {
                var notice = ConnectionView.Confirmation(portal, pending.Selection!, result, global);
                await RenderAsync(http, updated.Value.Stage, "Access overview", "Your connections",
                    notice + updated.Value.Body, form: true);
                return;
            }
        }
        catch (Exception ex) when (!http.Response.HasStarted && !http.RequestAborted.IsCancellationRequested &&
            (OAuthStore.IsUnavailable(ex) || ex is InvalidDataException or CryptographicException or JsonException or InvalidOperationException))
        {
            // Only the standalone confirmation below is safe to show.
        }
        await RenderAsync(http, Step.Updated, "Backend connections", "Access updated",
            $"<section>{Summary(result)}<p>Reopen Connections to check current access.</p>{Manage}</section>");
    }

    private async Task<(Step Stage, string Body)?> RefreshAsync(HttpContext http, PortalDefinition portal,
        InteractionStore.Pending pending)
    {
        var wizard = http.RequestServices.GetRequiredService<BackendWizard>();
        var ct = http.RequestAborted;
        // The submitted selection was fenced by its own removal. The original
        // management visit is still subject to the portal logout cutoff.
        var visit = pending with { Selection = null };
        if (!visit.Management || visit.Session != null || visit.Caller is not { OAuthClientId: null } caller ||
            wizard.MatchingCookie(http, portal, caller) is not { } cookie ||
            !PortalSession.MatchesBrowser(caller, portal, time.GetUtcNow()) || !PortalAccess.Evaluate(portal, caller).Allowed ||
            !await interactions.DashboardCurrentAsync(cookie, ct) || !await interactions.CurrentAsync(portal, visit, ct))
            return null;

        // Date fresh confirmations from this read, never extend the visit.
        var snapshot = visit with
        {
            Started = await interactions.NowAsync(ct),
            Deadline = visit.VisitDeadline
        };
        var forms = new List<InteractionStore.Form>();
        var dashboard = await DashboardAsync(http, portal, snapshot, forms);
        return await interactions.PublishDashboardAsync(http, portal, visit, cookie, forms) ? dashboard : null;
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

        if (pending.Session is { } subject)
        {
            if (form["logout"] != "yes" || SessionPrefixes.Select(prefix =>
                Read(http, portal, prefix + subject, caller.Identity)).FirstOrDefault(item => item != null) is not { } session)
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
        }
        else
        {
            if (!BackendWizard.Enabled(portal) || form["client"] is not [string handle] || handle.Length != 43 ||
                await requests.FindAsync(portal, caller.Identity, ct, handle) is not [var client])
                return;
            pending = pending with { Direct = client.Caller, Deadline = client.Deadline < pending.Deadline ? client.Deadline : pending.Deadline };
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
            foreach (var prefix in SessionPrefixes)
                if (http.Request.Cookies.ContainsKey(prefix + pending.Session))
                    http.Response.Cookies.Delete(prefix + pending.Session, new CookieOptions { Secure = true, Path = "/" });
        if (pending.Direct != null)
        {
            await http.RequestServices.GetRequiredService<BackendWizard>().ShowAsync(http, portal, pending);
            return;
        }
        const string summary = "Signed out of this portal session. Pending connections cancelled. Backend grants were kept. Direct Entra credentials keep their own expiry.";
        await RenderAsync(http, Step.Logout, "Portal session", "Session ended",
            $"<section>{Summary(summary)}{Manage}</section>");
    }
}
