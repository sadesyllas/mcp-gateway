using System.Collections.Immutable;
using System.Security.Cryptography;
using static MCPGateway.OAuth.PortalPage;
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

internal sealed partial class BackendWizard(InteractionStore interactions, BackendOAuth provider, IGrantStore grants,
    IDataProtectionProvider protection, TimeProvider time, OAuthStore database, ProviderHandoff handoff, ConnectionsPage connections)
{
    internal sealed record Selection(string Backend, string Connection, string Binding, Guid? Generation, Guid? Approval,
        IReadOnlyList<ConnectionStatus.Access> Displayed, Guid? Version, BackendOAuth.Provider? Provider = null,
        string? Summary = null, DateTimeOffset? Completed = null, ConnectionChoices.Preference? Preference = null, bool Picking = false, DateTimeOffset? Switched = null,
        string? ReviewedIssuer = null)
    {
        internal bool Approved => Approval.HasValue;
    }

    // Presentation only. These describe decisions at each step, never authority
    // to use a grant or evidence that the client has redeemed a code.
    internal sealed record ReviewStep(string Name, string Message, bool Approved);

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
        var mapping = selection.Preference?.Mapping ?? selection.Connection;
        var backend = pending.Management ? Steps(portal).SingleOrDefault(b => b.Id == selection.Backend && b.Connection == mapping)
            : Steps(portal).ElementAtOrDefault(pending.Step);
        if (backend?.Id != selection.Backend || backend.Connection != mapping || selection.Binding != Binding(backend))
            return null;
        return backend with { Connection = selection.Connection };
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
    internal async Task BindAsync(HttpContext http, PortalDefinition portal, Pending pending)
    {
        var caller = pending.Caller!;
        var ct = http.RequestAborted;
        var previous = http.Request.Cookies[PrincipalCookie];
        var cookie = MatchingCookie(http, portal, caller);
        if (previous != null && cookie == null)
            await interactions.RetireDashboardAsync(previous, ct);
        if (cookie != null && pending.Management &&
            !await interactions.ReuseDashboardAsync(portal, cookie, pending, ct))
            cookie = null;
        if (cookie == null)
        {
            cookie = Principal(portal).Protect(JsonSerializer.Serialize(caller.Identity));
            if (pending.Management)
                await interactions.RegisterDashboardAsync(portal, cookie, pending, ct);
        }
        http.Response.Cookies.Append(PrincipalCookie, cookie, Cookie(caller.ExpiresAt));
    }

    internal bool Matches(HttpContext http, PortalDefinition portal, CallerContext caller) =>
        MatchingCookie(http, portal, caller) != null;

    internal string? MatchingCookie(HttpContext http, PortalDefinition portal, CallerContext caller)
    {
        try
        {
            return http.Request.Cookies[PrincipalCookie] is { } value &&
                Principal(portal).Unprotect(value) == JsonSerializer.Serialize(caller.Identity) ? value : null;
        }
        catch (CryptographicException)
        {
            return null;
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
        return store.Open(portal.Id, backend.Id, client with { ExpiresAt = limit }, backend.Connection,
            backend.Choice == null ? null : pending.Selection?.Preference ?? new(backend.Choice.Key, null, null));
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

    // Management visits can inspect or remove a shared grant, never authorize a client.
    internal async Task<string> ManagementAsync(HttpContext http, PortalDefinition portal, Pending pending, List<Form>? forms)
    {
        var body = new System.Text.StringBuilder("""
            <h2 class=division>Backend connections</h2>
            <p class="sharing">Named connections are shared across portals. Each client needs approval per portal.
            Different names can use the same provider account. Available tools depend on that account.</p>
            """);
        var shown = new HashSet<(string, string)>();
        foreach (var backend in Steps(portal))
        {
            if (backend.Choice == null)
                body.Append(await ControlsAsync(http, portal, backend, pending, forms));
            else
                body.Append(await ManageChoicesAsync(http, portal, backend, pending, forms, shown));
        }
        return body.ToString();
    }

    private async Task<string> ControlsAsync(HttpContext http, PortalDefinition portal, BackendDefinition backend, Pending pending,
        List<Form>? forms = null, ConnectionChoices.Preference? preference = null)
    {
        if (backend.Choice != null && preference == null)
            return await PickerAsync(http, portal, backend, pending);
        if (preference != null)
            pending = pending with { Selection = new(backend.Id, backend.Connection, Binding(backend), null, null, [], null, Preference: preference) };
        var grant = Open(portal, backend, pending) ?? throw new InvalidDataException();
        ConnectionStatus status;
        try
        {
            status = await grant.InspectAsync(http.RequestAborted) ?? throw new InvalidDataException();
        }
        catch (GrantStoreException)
        {
            if (pending.Management)
                return ConnectionView.Heading(backend) + "<p class=notice>Temporarily unverifiable. Try again later.</p></section>";
            throw;
        }
        var current = status.Grant;
        if (!pending.Management && preference != null && (current == null) != preference.Creating)
            return "<section><h2>Connection changed</h2>Restart login to review the latest choices.</section>";
        var auth = (BackendAuthentication.OAuth)backend.Auth;
        var issuer = auth.DiscoverIssuer ? current?.DiscoveredIssuer : auth.Issuer.OriginalString;
        if (auth.DiscoverIssuer && current == null && !pending.Management)
        {
            try
            {
                issuer = await provider.ReviewIssuerAsync(backend, http.RequestAborted);
            }
            catch (Exception ex) when (ProviderFailure(ex, http.RequestAborted))
            {
                // Leave Skip and Cancel available when public metadata is unavailable.
            }
        }
        var (details, choices) = ConnectionView.Card(portal, backend, status, time.GetUtcNow(), pending, issuer);
        if (pending.Management && !ConnectionView.CanManage(status))
            return details + choices + "</section>";
        var csrf = await interactions.IssueFormAsync(http, portal, "backend", pending with
        {
            Selection = new(backend.Id, backend.Connection, Binding(backend), current?.Generation, current?.Approval, status.Portals, current?.Version, Preference: preference, ReviewedIssuer: issuer)
        }, forms);
        return $"""
            {details}
            <form method="post" action="/connections/backend">
            <input type="hidden" name="csrf" value="{csrf}">
            {choices}
            </form></section>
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
        var stage = pending.Step % 2 == 0 ? Step.Consent : Step.Additional;
        var step = pending.Direct == null ? "Portal client" : "Direct application";
        var title = $"Requested by <bdi>{Client(portal, pending)}</bdi>";
        await RenderAsync(http, stage, $"{step} · Connection {pending.Step + 1} of {Steps(portal).Count()}",
            "Review access", $"<p class=client>{title}</p>" + Summary(pending.Summary) +
            await ControlsAsync(http, portal, backend, pending), status, form: true);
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
            await PortalPage.RestartAsync(http);
    }

    private async Task ChooseAsync(HttpContext http, PortalDefinition portal, IFormCollection form)
    {
        var ct = http.RequestAborted;
        if (form.Count is not (2 or 3) || await interactions.TakeFormAsync(http, portal, "backend", form)
            is not { Selection: { } selection } pending || Selected(portal, pending) is not { } backend ||
            !Matches(http, portal, pending.Caller!) || Open(portal, backend, pending) is not { } displayed)
            return;
        ClearForm(http, "backend", form);
        var action = form["action"].ToString();
        if (form.Count == 3 && (!selection.Picking || !form.ContainsKey("name")))
            return;
        if (selection.Picking && action != "cancel")
        {
            await PickAsync(http, portal, backend, pending, form, action);
            return;
        }
        if (selection.Preference is { } choice && choice.Name != backend.Connection && !pending.Management)
        {
            var confirm = choice.Creating ? "connect" : "approve";
            if (action == "switch-" + confirm && choice.Name != null)
                action = confirm;
            else if (action != "cancel" && (choice.Name != null || action != confirm))
                return;
        }
        if (pending.Management && action is not ("disconnect" or "remove-portal"))
            return;
        if (action == "cancel")
        {
            await RenderAsync(http, Step.Cancelled, "Access request", "Login cancelled",
                $"<section><p>Return to your client. Completed changes stay in place.</p>{Summary(pending.Summary)}{Manage}</section>");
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

        if (action is "connect" or "approve" or "keep" && backend.Auth is BackendAuthentication.OAuth { DiscoverIssuer: true } &&
            selection.ReviewedIssuer == null)
            return;

        BackendOAuth.Provider? discovered = null;
        if (action == "connect")
        {
            try
            {
                discovered = await provider.DiscoverAsync(portal, backend, ct, selection.ReviewedIssuer);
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
                    summary = "Kept access.";
                    break;
                case "approve" when !selection.Approved:
                    if (selection.Generation is not { } generation || !await grant.ApproveAsync(generation, ct))
                        return;
                    summary = "Existing connection approved.";
                    if (selection.Preference is { } old && old.Name != selection.Connection)
                    {
                        if (!await interactions.CurrentAsync(portal, pending, ct))
                            return;
                        var stamp = await interactions.SwitchAsync(portal, pending, ct);
                        pending = pending with { Selection = selection with { Switched = stamp } };
                        summary = ChoiceResult(old);
                    }
                    break;
                case "withdraw" when selection.Approved:
                    if (!await grant.WithdrawAsync(selection.Generation!.Value, ct))
                        return;
                    cancellation = Removal.Client;
                    summary = "Revoked access for this client.";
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
        else if (removed != null)
            summary += " No saved credential to revoke.";
        if (pending.Management)
        {
            await connections.ResultAsync(http, portal, pending, summary, removed != null);
            return;
        }
        await AdvanceAsync(http, portal, pending, summary, approved: action is "keep" or "approve");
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
                await AdvanceAsync(http, portal, finished, result, approved: finished.Selection.Completed.HasValue);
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
                await PortalPage.RestartAsync(http);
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
        var valid = resuming || ValidResponse(http.Request, discovered, discovered.DiscoveredIssuer ?? auth.Issuer);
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
                if (selection.Preference is { } previous && previous.Name != selection.Connection)
                {
                    selection = selection with { Switched = await interactions.SwitchAsync(portal, pending, ct) };
                    summary = ChoiceResult(previous);
                }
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

    private async Task AdvanceAsync(HttpContext http, PortalDefinition portal, Pending pending, string result,
        int status = 200, bool approved = false)
    {
        var selection = pending.Selection!;
        var name = selection.Picking && selection.Preference?.Name == null
            ? $"{selection.Backend} · mapping {selection.Preference!.Mapping[1..]}"
            : $"{selection.Backend}/{selection.Connection}";
        var summary = $"{pending.Summary}\n{name} — {result}".Trim();
        var next = pending with { Step = pending.Step + 1, Selection = null, Summary = summary };
        // Keep the text receipt for older replicas. Never infer approvals
        // from its wording if a previous step had no structured result.
        if (pending.Direct == null && (pending.Review?.Length ?? 0) == pending.Step)
            next = next with { Review = [.. pending.Review ?? [], new(name, result, approved)] };
        if (Steps(portal).ElementAtOrDefault(next.Step) != null)
            await ShowAsync(http, portal, next, status);
        else if (pending.Direct == null)
            await EntraSignIn.FinishPageAsync(http, portal, next, status);
        else
            await RenderAsync(http, Step.Direct, "Direct application", "Review complete",
                $"<section><h2>{Client(portal, pending)}</h2>{Summary(summary)}<p>List tools again in your client.</p>{Manage}</section>", status);
    }
}
