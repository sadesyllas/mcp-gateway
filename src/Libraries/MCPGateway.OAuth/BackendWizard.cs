using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using MCPGateway.Backends;
using MCPGateway.Configuration;
using MCPGateway.Core;
using MCPGateway.Identity;
using MCPGateway.Grants;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MCPGateway.Observability;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using static MCPGateway.OAuth.InteractionStore;

namespace MCPGateway.OAuth;

internal sealed class BackendWizard(InteractionStore interactions, BackendOAuth provider, IGrantStore grants,
    IDataProtectionProvider protection, TimeProvider time, OAuthStore database, ProviderHandoff handoff)
{
    internal sealed record Selection(string Backend, string Connection, string Binding, Guid? Generation, Guid? Approval,
        IReadOnlyList<ConnectionStatus.Access> Displayed, Guid? Version, BackendOAuth.Provider? Provider = null,
        string? Summary = null, DateTimeOffset? Completed = null)
    {
        internal bool Approved => Approval.HasValue;
    }

    private const string PrincipalCookie = "__Host-portal-user";
    private const string Complete = "/connections/complete/";
    private const string Failure = "Provider unavailable. No permissions changed. Restart authorization to try again.";
    private static IEnumerable<BackendDefinition> Steps(PortalDefinition portal) =>
        portal.Backends.Where(b => b.Auth is BackendAuthentication.OAuth);
    internal static bool Enabled(PortalDefinition portal) => Steps(portal).Any();

    private static BackendDefinition? Selected(PortalDefinition portal, Pending pending)
    {
        if (pending.Selection is not { Displayed: not null } selection || selection.Generation.HasValue != selection.Version.HasValue)
            return null;
        var backend = pending.Management ? Steps(portal).SingleOrDefault(b => b.Id == selection.Backend && b.Connection == selection.Connection)
            : Steps(portal).ElementAtOrDefault(pending.Step);
        return backend?.Id == selection.Backend && backend.Connection == selection.Connection && selection.Binding == Binding(backend) ? backend : null;
    }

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

    private GrantStorage.Confirmation Confirmation(Pending pending) =>
        new(pending.Selection?.Displayed ?? [], pending.Selection?.Version, interactions.RequireBefore);

    private IBackendGrant? Open(PortalDefinition portal, BackendDefinition backend, Pending pending)
    {
        var now = time.GetUtcNow();
        if (pending.Deadline <= now || pending.Caller is not { } browser || pending.ClientId != browser.OAuthClientId ||
            !PortalSession.MatchesBrowser(browser, portal, now) || !PortalAccess.Evaluate(portal, browser).Allowed ||
            pending.Direct != null && pending.ClientId != null)
            return null;
        var client = pending.Direct ?? browser;
        if (client.Identity != browser.Identity || client.OAuthClientId != pending.ClientId ||
            client.ExpiresAt <= now || !PortalAccess.Evaluate(portal, client).Allowed)
            return null;
        var limit = new[] { pending.Deadline, browser.ExpiresAt, client.ExpiresAt }.Min();
        var store = database.Database.CurrentTransaction is { } tx
            ? GrantStorage.Enlist(grants, tx.GetDbTransaction(), Confirmation(pending)) : grants;
        return store.Open(portal.Id, backend.Id, client with { ExpiresAt = limit }, backend.Connection);
    }

    internal async Task<bool> LogoutAsync(HttpContext http, PortalDefinition portal, Pending pending)
    {
        if (!Matches(http, portal, pending.Caller!))
            return false;
        // Portals can present shared connections in different orders.
        foreach (var backend in Steps(portal).OrderBy(b => b.Id, StringComparer.Ordinal).ThenBy(b => b.Connection, StringComparer.Ordinal))
            if (Open(portal, backend, pending) is not { } grant ||
                !await grant.CancelLoginsAsync(http.RequestAborted))
                return false;
        return true;
    }

    internal static void ClearPrincipal(HttpContext http, Pending pending) =>
        http.Response.Cookies.Delete(PrincipalCookie, Cookie(pending.Deadline));

    private static string Describe(ConnectionStatus status, DateTimeOffset now)
    {
        if (status.Grant is not { } current)
            return status.Expired ? "Expired. Needs sign-in." : "Disconnected.";
        if (current.RefreshPending)
            return "Temporarily unverifiable. A refresh is pending.";
        return current.AccessExpiresAt <= now ? "Access token expired. Refreshes on next use." : "Connected.";
    }

    private static string Encode(string text) => HtmlEncoder.Default.Encode(text);

    private static string ToolAccess(BackendDefinition backend)
    {
        var names = string.Join(", ", backend.PolicyNames().Select(name => $"<code>{Encode(name)}</code>"));
        if (backend.Options.AllowAll)
            return "All current and future tools" + (names.Length == 0 ? "" : " except " + names);
        return names.Length == 0 ? "No tools" : "Only " + names;
    }

    // Management visits can inspect or remove a shared grant, never authorize a client.
    internal async Task<string> ManagementAsync(HttpContext http, PortalDefinition portal, Pending pending)
    {
        var body = new System.Text.StringBuilder("<h2>Backend connections</h2>");
        foreach (var backend in Steps(portal))
            body.Append(await ControlsAsync(http, portal, backend, pending));
        return body.ToString();
    }

    private async Task<string> ControlsAsync(HttpContext http, PortalDefinition portal, BackendDefinition backend, Pending pending)
    {
        var heading = $"""
            <h2>{Encode(backend.Id)} · {Encode(backend.Code)}</h2>
            <p>Connection <code>{Encode(backend.Connection)}</code>. Different names can use the same provider account.</p>
            <p>Portal <code>{Encode(portal.Origin.Authority)}</code>. Tool prefix <code>{Encode(backend.Code)}__</code>.</p>
            <p>{ToolAccess(backend)}. Availability also depends on the provider account.</p>
            """;
        var grant = Open(portal, backend, pending) ?? throw new InvalidDataException();
        ConnectionStatus status;
        try
        {
            status = await grant.InspectAsync(http.RequestAborted) ?? throw new InvalidDataException();
        }
        catch (GrantStoreException)
        {
            if (pending.Management)
                return heading + "<p>Temporarily unverifiable. Try again later.</p>";
            throw;
        }
        var current = status.Grant;
        var details = heading + $"<p>{Describe(status, time.GetUtcNow())}</p>";
        if (current != null)
            details += $"""
                <p>Connection from {current.AuthorizedAt:u}. Provider account {Encode(current.Account ?? "not reported")}.
                Granted scopes <code>{Encode(string.Join(' ', current.Scopes))}</code>.</p>
                """;
        if (status.LoginPending)
            details += "<p>A connection attempt is pending.</p>";
        details += "<p>This connection is shared by name across portals. Each client needs approval on each portal.</p>";
        foreach (var access in status.Portals)
        {
            if (access.Approvals.Count == 0 && !access.Pending && access.Authority != portal.Origin.Authority)
                continue;
            var clients = access.Approvals.Count == 0 ? "no approved clients" : string.Join(", ", access.Approvals.Keys.Order(StringComparer.Ordinal).Select(Encode));
            var pendingClients = access.Pending ? $" Sign-in pending for {string.Join(", ", access.PendingClients.Select(Encode))}." : "";
            details += $"<p>{Encode(access.Authority)} — {clients}.{pendingClients}</p>";
        }
        var choices = "";
        if (!pending.Management)
        {
            var auth = (BackendAuthentication.OAuth)backend.Auth;
            var client = pending.ClientId is { } id ? $"OAuth client {id}" : $"Entra application {pending.Direct!.EntraApplicationId:D}";
            details += $"""
                <p>Only allow <strong>{Encode(client)}</strong> if you recognize it.</p>
                <p>Connecting lets this client use permitted tools on {Encode(backend.Endpoint.AbsoluteUri)}.
                Sign in at {Encode(auth.Issuer.OriginalString)} with the account you want to use.
                Requested scopes <code>{Encode(string.Join(' ', auth.Scopes))}</code>.</p>
                """;
            if (current != null)
            {
                details += "<p>Reconnecting cancels pending sign-ins and replaces access across every portal. Only this client here will be approved.</p>";
                choices = current.Approved ? """
                    <p>Removing access also cancels this client's pending sign-ins for this connection.</p>
                    <button name="action" value="keep">Keep this client's access</button>
                    <button name="action" value="withdraw">Remove access for this client across all its sessions</button>
                    """ : """<button name="action" value="approve">Allow this client to use the existing connection</button>""";
            }
            choices += $"""<button name="action" value="connect">{(current == null ? "Allow and connect" : "Allow and replace (reconnect)")}</button>""";
            if (current?.Approved != true)
                choices += """<button name="action" value="skip">Skip</button>""";
            choices += """<button name="action" value="cancel">Cancel login</button>""";
        }
        if (current != null || status.LoginPending)
        {
            details += """
                <p>Removing portal access cancels approvals and pending attempts for all clients here. Other portals keep access.</p>
                <p>Disconnect deletes this connection, approvals and pending attempts for every client on every portal.
                We will try to revoke provider access. This does not sign you out of the provider.</p>
                """;
            choices += $"""
                <button name="action" value="remove-portal">Remove portal access for {Encode(backend.Id)}/{Encode(backend.Connection)}</button>
                <button name="action" value="disconnect">Disconnect all clients from {Encode(backend.Id)}/{Encode(backend.Connection)} globally</button>
                """;
        }
        if (choices.Length == 0)
            return details;
        var csrf = await interactions.IssueFormAsync(http, portal, "backend", pending with
        {
            Selection = new(backend.Id, backend.Connection, Binding(backend), current?.Generation, current?.Approval, status.Portals, current?.Version)
        });
        return $"""
            {details}
            <form method="post" action="/connections/backend">
            <input type="hidden" name="csrf" value="{csrf}">
            {choices}
            </form>
            """;
    }

    internal async Task ShowAsync(HttpContext http, PortalDefinition portal, Pending pending, int status = 200)
    {
        if (pending.Direct != null && !Matches(http, portal, pending.Caller!))
        {
            http.Response.StatusCode = 403;
            return;
        }
        var backend = Steps(portal).ElementAt(pending.Step);
        await ConnectionsPage.PageAsync(http, $"<p>{Encode(pending.Summary)}</p>" +
            await ControlsAsync(http, portal, backend, pending), status);
    }

    private static bool ProviderFailure(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or IOException
            or InvalidOperationException or JsonException or InvalidDataException or FormatException;

    internal async Task HandleAsync(HttpContext http, PortalDefinition portal, IFormCollection? choice, Return? flow = null)
    {
        http.Response.StatusCode = StatusCodes.Status400BadRequest;
        if (flow != null)
            await ProcessReturnAsync(http, portal, flow);
        else if (choice == null)
            await ReceiptAsync(http, portal);
        else
            await ChooseAsync(http, portal, choice);

        // A failed precondition can be detected inside a transaction. Render recovery
        // after rollback, leaving deliberate provider error pages and redirects intact.
        if (!http.Response.HasStarted && http.Response.StatusCode == StatusCodes.Status400BadRequest)
            await ConnectionsPage.RestartAsync(http);
    }

    private async Task ChooseAsync(HttpContext http, PortalDefinition portal, IFormCollection form)
    {
        var ct = http.RequestAborted;
        if (form.Count != 2 || await interactions.TakeFormAsync(http, portal, "backend", form)
            is not { Selection: { } selection } pending || Selected(portal, pending) is not { } backend ||
            !Matches(http, portal, pending.Caller!) || Open(portal, backend, pending) is not { } displayed)
            return;
        ClearForm(http, "backend", form);
        var action = form["action"].ToString();
        if (pending.Management && action is not ("disconnect" or "remove-portal"))
            return;
        if (action == "cancel")
        {
            await ConnectionsPage.PageAsync(http, "<p>Login cancelled. Return to your client.</p>");
            return;
        }
        if (action == "skip" && !selection.Approved)
        {
            if ((await displayed.ReadAsync(ct))?.Approved == true)
                return;
            using var skip = PortalTelemetry.Begin(Operation.Skip, backend: backend);
            skip?.Complete(Outcome.Success);
            await AdvanceAsync(http, portal, pending, "Skipped. No permissions changed.");
            return;
        }

        BackendOAuth.Provider? discovered = null;
        if (action == "connect")
        {
            try
            {
                discovered = await provider.DiscoverAsync(portal, backend, ct);
            }
            catch (Exception ex) when (ProviderFailure(ex, ct))
            {
                await FailedAsync(http, portal, pending, ex);
                return;
            }
        }

        DisconnectedGrant? removed = null;
        string summary;
        Removal? cancellation = null;
        await using (var tx = await database.Database.BeginTransactionAsync(ct))
        {
            if (Open(portal, backend, pending) is not { } grant)
                return;
            switch (action)
            {
                case "keep" when selection.Approved:
                    // Keep never writes permissions. A credential rotation is harmless, but
                    // even the same client cannot keep a withdrawn and recreated consent.
                    if (await grant.ReadAsync(ct) is not { } live || live.Generation != selection.Generation ||
                        live.Approval != selection.Approval)
                        return;
                    summary = "Kept.";
                    break;
                case "approve" when !selection.Approved:
                    if (selection.Generation is not { } generation || !await grant.ApproveAsync(generation, ct))
                        return;
                    summary = "Existing connection approved.";
                    break;
                case "withdraw" when selection.Approved:
                    if (!await grant.WithdrawAsync(selection.Generation!.Value, ct))
                        return;
                    cancellation = Removal.Client;
                    summary = "Access removed for this client.";
                    break;
                case "remove-portal":
                    if (!await grant.RemovePortalAsync(selection.Generation, ct))
                        return;
                    cancellation = Removal.Portal;
                    summary = "Access removed for all clients on this portal.";
                    break;
                case "disconnect":
                    removed = await grant.DisconnectAsync(selection.Generation, ct);
                    if (removed == null)
                        return;
                    cancellation = Removal.Global;
                    summary = "Disconnected locally for all clients.";
                    break;
                case "connect":
                    var browser = RandomValue();
                    var verifier = RandomValue();
                    if (await grant.BeginIfCurrentAsync(selection.Generation, discovered!.Registration, browser, verifier, ct) is not { } state)
                        return;
                    var flow = interactions.StartBackend(portal, pending with { Selection = selection with { Provider = discovered } },
                        state, browser, verifier);
                    // Start stages the one-use return and redirect headers only.
                    await handoff.StartAsync(http, portal, flow);
                    if (http.Response.StatusCode != StatusCodes.Status302Found ||
                        !await interactions.TryCommitReturnAsync(portal, pending, ct))
                    {
                        http.Response.Headers.Remove("Location");
                        http.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return;
                    }
                    return;
                default:
                    return;
            }
            // The grant store still holds the named connection lock. Recheck all
            // cancellation scopes before publishing any change or its own cutoff.
            if (!await interactions.CurrentAsync(portal, pending, ct))
                return;
            if (cancellation is { } scope)
                await interactions.CancelAsync(portal, pending.Direct ?? pending.Caller!, selection, ct, scope);
            if (!await interactions.TryCommitAsync(pending, ct))
                return;
        }
        using (var audit = PortalTelemetry.Begin(action switch
        {
            "disconnect" => Operation.Disconnect,
            "withdraw" or "remove-portal" => Operation.Withdraw,
            _ => Operation.Link
        }, backend: backend))
            audit?.Complete(Outcome.Success);
        if (removed?.Credentials is { } tokens)
            summary += await provider.RevokeAsync(portal, backend, tokens)
                ? " Provider accepted revocation." : " Provider revocation unavailable. Check access at the provider.";
        await AdvanceAsync(http, portal, pending, summary);
    }

    private async Task ReceiptAsync(HttpContext http, PortalDefinition portal)
    {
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
                Selected(portal, finished) is { } previous && Open(portal, previous, finished) != null)
            {
                http.Response.Cookies.Delete("__Host-result." + handle, Cookie(finished.Deadline));
                await AdvanceAsync(http, portal, finished, result);
            }
        }
    }

    internal async Task ChallengeAsync(HttpContext http, PortalDefinition portal, Return flow)
    {
        // After the challenge only the one-use grant login contains the verifier.
        if (flow.Backend is not { Verifier: { } verifier } step || flow.Pending.Selection?.Provider is not { } discovered ||
            Selected(portal, flow.Pending) is not { } backend || Open(portal, backend, flow.Pending) == null ||
            await interactions.IssueReturnAsync(portal, flow with { Backend = step with { Verifier = null } },
                discovered.Redirect.AbsolutePath, true, http.RequestAborted) is not { } state)
        {
            // The same-origin path can still be staging a login. Let HandleAsync
            // render the failure after rollback, with no locks held during output.
            if (database.Database.CurrentTransaction == null)
                await ConnectionsPage.RestartAsync(http);
            return;
        }

        http.Response.Redirect(BackendOAuth.Authorize(backend, discovered, state, verifier));
    }

    private static bool ValidResponse(HttpRequest request, BackendOAuth.Provider discovered, Uri issuer)
    {
        var query = request.Query;
        return request.Path.Value == discovered.Redirect.AbsolutePath &&
            ProviderHandoff.ValidFields(query, entra: false) &&
            (query.TryGetValue("iss", out var returned) ? returned == issuer.OriginalString : !discovered.RequiresIssuer);
    }

    private async Task ProcessReturnAsync(HttpContext http, PortalDefinition portal, Return flow)
    {
        var pending = flow.Pending;
        var ct = http.RequestAborted;
        if (pending.Selection is not { Provider: { } discovered } selection || flow.Backend is not { } step ||
            Selected(portal, pending) is not { } backend || Open(portal, backend, pending) is not { } grant)
            return;

        var auth = (BackendAuthentication.OAuth)backend.Auth;
        var resuming = flow.Stage == ProviderHandoff.BackendResume;
        var valid = resuming || ValidResponse(http.Request, discovered, auth.Issuer);
        var code = resuming ? step.Code : http.Request.Query["code"].FirstOrDefault();
        if (valid && !resuming && flow.PortalCookie != null)
        {
            if (!await provider.IsCurrentAsync(discovered, ct))
                return;
            // Carry no response fields through the browser. Defer exchange and all
            // permission changes until the originating portal also proves correlation.
            await handoff.NavigateAsync(http, portal, flow with { Backend = step with { Code = code } },
                ProviderHandoff.BackendResume);
            return;
        }

        // Callback covers the redirect. Only the terminal request can report a link outcome.
        using var link = PortalTelemetry.Begin(Operation.Link, backend: backend);
        if (await grant.TakeAsync(step.Browser, step.Login, ct) is not { } transaction)
            return;
        var receipt = RandomValue();
        var secret = RandomValue();
        var committed = false;
        try
        {
            if (!valid || !Matches(http, portal, pending.Caller!) || !await provider.IsCurrentAsync(discovered, ct))
            {
                link?.Complete(Outcome.Rejected);
                return;
            }

            var summary = "Connection declined. No permissions changed.";
            (BackendTokens Tokens, ImmutableArray<string> Scopes)? replacement = null;
            if (code != null)
            {
                try
                {
                    replacement = await provider.ExchangeAsync(backend, discovered, code, transaction, ct);
                }
                catch (Exception ex) when (ProviderFailure(ex, ct))
                {
                    link?.Complete(Outcome.Unavailable);
                    if (ex is InvalidDataException or JsonException)
                    {
                        await FailedAsync(http, portal, pending, ex);
                        return;
                    }
                    summary = Failure;
                }
            }
            else
                link?.Complete(Outcome.Rejected);

            await using var tx = await database.Database.BeginTransactionAsync(ct);
            interactions.RequireBefore(flow.Expires);
            if (replacement is { } result)
            {
                var claim = GrantStorage.Enlist(transaction, tx.GetDbTransaction(), Confirmation(pending));
                if (!await claim.CommitAsync(result.Tokens, result.Scopes, null, ct))
                {
                    link?.Complete(Outcome.Stale);
                    return;
                }
            }
            if (!await interactions.CurrentAsync(portal, pending, ct))
                return;
            if (replacement != null)
            {
                var fence = await interactions.CancelAsync(portal, pending.Caller!, selection, ct, Removal.Global);
                selection = selection with { Completed = fence };
                summary = "Connected.";
            }
            // The receipt insert can also wait. Publish it with the replacement
            // and cutoff only if every deadline still holds after that insert.
            await interactions.SaveAsync(portal, "backend-result", receipt + secret,
                pending with { Selection = selection with { Summary = summary, Provider = null } }, ct);
            if (!await interactions.TryCommitAsync(pending, ct))
            {
                link?.Complete(Outcome.Stale);
                return;
            }
            if (replacement != null)
            {
                committed = true;
                link?.Complete(Outcome.Success);
            }
        }
        finally
        {
            if (!committed)
                await RetireAsync(transaction);
        }

        // Strip provider parameters before rendering a form. Each tab gets an independent receipt.
        http.Response.Cookies.Append("__Host-result." + receipt, secret, Cookie(pending.Deadline));
        http.Response.Redirect(Complete + receipt);
    }

    private static async Task RetireAsync(IGrantTransaction claim)
    {
        // The enlisted transaction has been disposed. Use the original claim
        // and a separate, bounded cleanup budget even after request cancellation.
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            await claim.AbandonAsync(cleanup.Token);
        }
        catch (Exception ex) when (ex is GrantStoreException or OperationCanceledException)
        {
            // Preserve the original failure. A store outage leaves an expiring
            // claim with no reusable verifier, never another provider exchange.
        }
    }

    private async Task FailedAsync(HttpContext http, PortalDefinition portal, Pending pending, Exception error)
    {
        // Malformed provider data stays a failed HTTP request. A valid transaction can still
        // continue at the next backend without trusting any part of the failed response.
        await AdvanceAsync(http, portal, pending, Failure, error is InvalidDataException or JsonException ? 400 : 200);
    }

    private async Task AdvanceAsync(HttpContext http, PortalDefinition portal, Pending pending, string result, int status = 200)
    {
        var summary = $"{pending.Summary} {pending.Selection!.Backend}/{pending.Selection.Connection} — {result}".Trim();
        if (pending.Management)
        {
            await ConnectionsPage.PageAsync(http, $"<p>{Encode(summary)}</p><a href='/connections'>Manage connections</a>");
            return;
        }
        var next = pending with { Step = pending.Step + 1, Selection = null, Summary = summary };
        if (Steps(portal).ElementAtOrDefault(next.Step) != null)
            await ShowAsync(http, portal, next, status);
        else if (pending.Direct == null)
            await EntraSignIn.FinishPageAsync(http, portal, next, summary + " List tools again after finishing.", status);
        else
            await ConnectionsPage.PageAsync(http, $"<p>{Encode(summary)} List tools again in your client.</p>", status);
    }
}
