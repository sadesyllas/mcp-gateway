using MCPGateway.Configuration;
using MCPGateway.Core;
using static MCPGateway.OAuth.PortalPage;

namespace MCPGateway.OAuth;

// Build the visible impact from the same snapshot bound into the one-use form.
// Neither the browser nor the feedback controls supply a backend or a client.
internal static class ConnectionView
{
    private static string Title(BackendDefinition backend)
    {
        var name = backend.Id == "cloudflare" ? "Cloudflare" : Encode(backend.Id);
        return $"<h2>{name} · {Encode(backend.Connection)}</h2>";
    }

    internal static string Heading(BackendDefinition backend) => $"""
        <section class="connection">
        {Title(backend)}
        <div class="identity"><code>{Key(backend)}</code>
        <span>Connection <code>{Encode(backend.Connection)}</code></span>
        <span>Tool prefix <code>{Encode(backend.Prefix)}__</code></span></div>
        """;

    private static string Key(BackendDefinition backend) => $"{Encode(backend.Id)}/{Encode(backend.Connection)}";

    private static string Describe(ConnectionStatus status, DateTimeOffset now)
    {
        if (status.Grant is not { } current)
            return status.Expired ? "Expired. Needs sign-in." : "Disconnected.";
        if (current.RefreshPending)
            return "Temporarily unverifiable. A refresh is pending.";
        return current.AccessExpiresAt <= now ? "Access token expired. Refreshes on next use." : "Connected.";
    }

    internal static string ToolAccess(BackendDefinition backend)
    {
        if (backend.HasPatterns)
        {
            string Group(IEnumerable<string> patterns) => string.Join(", ", patterns.Select(p => $"<code>{Encode(p)}</code>"));
            return "Match " + Group(backend.Options.Allow) +
                (backend.Options.MappingAllow is { } filter ? " and match " + Group(filter) : "") +
                (backend.Options.Deny.IsEmpty ? "" : " except " + Group(backend.Options.Deny));
        }
        var names = string.Join(", ", backend.PolicyNames().Select(name => $"<code>{Encode(name)}</code>"));
        if (backend.Options.AllowAll)
            return "All current and future tools" + (names.Length == 0 ? "" : " except " + names);
        return names.Length == 0 ? "No tools" : "Only " + names;
    }

    internal static bool CanManage(ConnectionStatus status) => status.Grant != null || status.LoginPending;

    internal static (string Header, string Controls) Card(PortalDefinition portal, BackendDefinition backend,
        ConnectionStatus status, DateTimeOffset now, InteractionStore.Pending visit, string? issuer)
    {
        var auth = (BackendAuthentication.OAuth)backend.Auth;
        var current = status.Grant;
        var account = current?.Account == null ? "Unknown. The provider hasn’t reported an account." : Encode(current.Account);
        var identity = current == null ? "" : $"<div><dt>Provider account</dt><dd><bdi>{account}</bdi></dd></div>";
        var granted = current == null ? "" : $"""
            <div><dt>Granted scopes</dt><dd><code>{Encode(string.Join(' ', current.Scopes))}</code></dd></div>
            <div><dt>Connected since</dt><dd>{current.AuthorizedAt:u}</dd></div>
            """;
        var origin = auth.DiscoverIssuer
            ? $"<div><dt>Trusted origin</dt><dd><bdi>{Encode(auth.Issuer.OriginalString)}</bdi></dd></div>" : "";
        var provider = $"""
            <div><dt>Destination</dt><dd><bdi>{Encode(backend.Endpoint.AbsoluteUri)}</bdi></dd></div>
            {origin}<div><dt>Sign-in issuer</dt><dd><bdi>{Encode(issuer ?? "Unavailable")}</bdi></dd></div>
            <div><dt>Requested scopes</dt><dd><code>{Encode(string.Join(' ', auth.Scopes))}</code></dd></div>
            """;
        var badge = $"""<p class="badge {(current == null || current.RefreshPending ? "inactive" : "available")}">{Describe(status, now)}</p>""";
        var pending = status.LoginPending ? "<p class=notice>A connection attempt is pending.</p>" : "";
        if (visit.Management)
        {
            var count = Local(portal, status)?.Approvals.Count ?? 0;
            var header = $"""
                <section class="connection">
                <div class="record">
                <div class="title">{Title(backend)}{badge}</div>
                <div class="identity"><code>{Key(backend)}</code><span>Tool prefix <code>{Encode(backend.Prefix)}__</code></span>
                <span>Approved clients on this portal <strong>{count}</strong></span></div>
                </div>
                {pending}
                """;
            var fields = $"""
                <dl><div><dt>Tools</dt><dd>{ToolAccess(backend)}</dd></div>{identity}{provider}{granted}</dl>
                """;
            return (header, DashboardControls(portal, backend, status, fields));
        }
        var consent = $"""
            {Heading(backend)}
            {badge}
            {(current == null ? "" : pending)}
            <dl>
            <div><dt>Tools</dt><dd>{ToolAccess(backend)}. Availability also depends on the provider account.</dd></div>
            {provider}{identity}{granted}
            </dl>
            <p>This connection is shared by name across portals. Each client needs approval on each portal.
            Different names can use the same provider account.</p>
            """;
        return (consent, Actions(portal, backend, visit, status, issuer != null));
    }

    private static string DashboardControls(PortalDefinition portal, BackendDefinition backend, ConnectionStatus status, string fields)
    {
        var manage = CanManage(status);
        return $"""
            <div class="card-controls">
            <details class="inspect">
            <summary aria-label="Manage {Key(backend)}">Manage</summary>
            <div class="snapshot">{fields}{(manage ? Impact(status) : "")}</div>
            {(manage ? Removals(portal, backend, status) : "")}
            </details>
            </div>
            """;
    }

    private static ConnectionStatus.Access? Local(PortalDefinition portal, ConnectionStatus status) =>
        status.Portals.SingleOrDefault(p => p.Authority == portal.Origin.Authority);

    private static IEnumerable<string> Clients(ConnectionStatus.Access entry) =>
        entry.Approvals.Keys.Union(entry.PendingClients, StringComparer.Ordinal);

    internal static string Confirmation(PortalDefinition portal, BackendWizard.Selection selection, string result, bool global)
    {
        // The confirmed scope is an upper bound. An approval or attempt may
        // already have ended between opening the form and submitting it.
        var reviewed = string.Concat(selection.Displayed
            .Where(p => (global || p.Authority == portal.Origin.Authority) && (p.Approvals.Count != 0 || p.Pending))
            .Select(p =>
            {
                var clients = Clients(p).Order(StringComparer.Ordinal).Select(id => $"<bdi>{Encode(id)}</bdi>");
                return $"<li><strong>{Encode(p.Authority)}</strong> · {string.Join(", ", clients)}</li>";
            }));
        var scope = reviewed.Length == 0 ? "" : $"""
            <div class="reviewed"><strong>Clients in the confirmed scope</strong><ul>{reviewed}</ul></div>
            """;
        var impact = global
            ? "Approvals and pending sign-ins ended on every portal. Other named connections are unchanged."
            : selection.Generation == null
                ? "Pending sign-ins here were cancelled. There was no saved connection. Other portals are unchanged."
                : "Pending sign-ins here were cancelled. The saved connection and access on other portals are unchanged.";
        return $"""
            <div class="confirmation" role="status" aria-labelledby="outcome">
            <h2 id="outcome"><bdi>{Encode(selection.Backend)}/{Encode(selection.Connection)}</bdi> · Access updated</h2>
            <p>{Encode(result)} {impact}</p>
            {scope}
            </div>
            """;
    }

    private static string Impact(ConnectionStatus status, string? authority = null)
    {
        var portals = status.Portals.Where(p => (authority == null || p.Authority == authority) &&
            (p.Approvals.Count != 0 || p.Pending)).ToArray();
        if (portals.Length == 0)
            return authority == null ? "<p>No approved clients or pending sign-ins on any portal.</p>" :
                "<p>No approved clients or pending sign-ins on this portal.</p>";

        var groups = portals.Select(p =>
        {
            var clients = p.Approvals.Count == 0 ? "<bdi>No approved clients</bdi>" :
                string.Concat(p.Approvals.Keys.Order(StringComparer.Ordinal).Select(id => $"<bdi>Approved · {Encode(id)}</bdi>"));
            var pending = string.Concat(p.PendingClients.Select(id => $"<bdi>Sign-in pending for {Encode(id)}.</bdi>"));
            return $"<li><strong>{Encode(p.Authority)}</strong>{clients}{pending}</li>";
        });
        return $"""
            <div class="impact">
            <h3>{(authority == null ? "Access across portals" : "Access on this portal")}</h3>
            <p>{(authority == null ? $"Portals with activity <strong>{portals.Length}</strong> · " : "")}Client approvals <strong>{portals.Sum(p => p.Approvals.Count)}</strong>
            · Clients with pending sign-ins <strong>{portals.Sum(p => p.PendingClients.Length)}</strong></p>
            <ul>{string.Concat(groups)}</ul>
            <small>oauth = portal client · entra = direct application</small>
            </div>
            """;
    }

    private const string Arrow = """
        <svg aria-hidden="true" width="72" height="18" viewBox="0 0 72 18" fill="none" stroke="currentColor" stroke-width="2">
        <circle cx="5" cy="9" r="4"/><path d="M9 9H69M62 2l7 7-7 7"/>
        <path class="pulse" d="M9 9H68" stroke-width="6" opacity="0" stroke-linecap="round"/>
        </svg>
        """;

    internal static string Review(PortalDefinition portal, InteractionStore.Pending pending)
    {
        var steps = pending.Review ?? [];
        var branches = string.Concat(steps.Where(s => s.Approved).Select(s => $"""
            <li>{Arrow}<div class="node"><strong><bdi>{Encode(s.Name)}</bdi></strong>
            <span>{Encode(s.Message)}</span></div></li>
            """));
        var destinations = branches.Length == 0 ? "" : $"""
            <ul aria-label="Connections approved or kept during this login">{branches}</ul>
            """;
        var other = pending.Step == 0 ? "No backends will be connected." :
            steps.Length == 0 ? pending.Summary :
            string.Join('\n', steps.Where(s => !s.Approved).Select(s => $"{s.Name} — {s.Message}"));
        return $"""
            <div class="review" role="status">
            <h3>Access requested for this login</h3>
            <div class="route">
            <div class="node"><span>Client</span> <strong><bdi>{Encode(pending.ClientId!)}</bdi></strong></div>
            {Arrow}
            <div class="node"><span>Portal</span> <strong><bdi>{Encode(portal.Origin.Authority)}</bdi></strong></div>
            {destinations}
            </div>
            {Summary(other)}
            </div>
            """;
    }

    private static string Consent(PortalDefinition portal, InteractionStore.Pending pending, BackendDefinition backend, ConnectionStatus status)
    {
        var current = status.Grant;
        var description = status.LoginPending ? """ aria-describedby="pending-effect" """ : "";
        var approve = current == null ? $"""<button name="action" value="connect"{description}>Allow and connect</button>""" :
            current.Approved ? """<button name="action" value="keep">Keep access</button>""" :
            """<button name="action" value="approve">Allow this client to use the existing connection</button>""";
        if (pending.Selection?.Preference is { } choice && choice.Name != backend.Connection)
        {
            var switching = choice.Name != null;
            var clients = choice.Impact?.Approvals.Keys.Order(StringComparer.Ordinal).Select(Encode) ?? [];
            var affected = string.Join(", ", clients);
            var pendingClients = string.Join(", ", (choice.Pending ?? []).Select(Encode));
            var change = switching ? "Switch from " + Encode(choice.Name!) : "Select this connection";
            var effectText = switching
                ? $"Clients losing approval here · {(affected.Length == 0 ? "None" : affected)}. The previous connection stays saved."
                : "This mapping remembers the connection for your other clients too.";
            var provider = choice.Creating ? "Open provider sign-in to choose an account independently." : "Use the saved account shown above.";
            var prefix = switching ? "switch-" : "";
            var action = choice.Creating ? "connect" : "approve";
            var label = switching ? (choice.Creating ? "Switch, allow and sign in" : "Switch and allow")
                : choice.Creating ? "Allow this client and sign in" : "Allow this client";
            return $"""
                <div class="decision">
                <h3 class="flow"><bdi>{Client(portal, pending)}</bdi>{Arrow}<bdi>{Key(backend)}</bdi></h3>
                <h3>{change}</h3>
                <p>{effectText} Only this client gets approval. Other portals keep their access.</p>
                {(pendingClients.Length == 0 ? "" : $"<p>Pending sign-ins cancelled on this mapping · {pendingClients}</p>")}
                <p>{provider} Nothing changes if you cancel or sign-in fails.</p>
                <div class="actions"><button name="action" value="{prefix}{action}">{label}</button></div>
                </div>
                """;
        }
        var skip = current?.Approved == true ? "" : """<button name="action" value="skip">Skip</button>""";
        var effect = current == null ? "Allow and connect opens provider sign-in. Choose the account you want to use." :
            current.Approved ? "Already approved. Choose Keep access to let this client continue using the permitted tools." :
            "This connection is saved. This client still needs your approval to use the permitted tools.";
        var warning = current == null && status.LoginPending ? $"""
            <p class="notice" id="pending-effect"><strong>Every portal</strong> · A successful sign-in cancels the other
            pending sign-ins for <bdi>{Key(backend)}</bdi> listed below. Skip leaves them unchanged.</p>
            {Impact(status)}
            """ : "";
        return $"""
            <div class="decision">
            <h3 class="flow"><bdi>{Client(portal, pending)}</bdi>
            {Arrow}
            <bdi>{Key(backend)}</bdi></h3>
            <p>Only allow a client you recognize. {effect}</p>
            {warning}
            <div class="actions">{approve}{skip}</div>
            </div>
            """;
    }

    private static string Removals(PortalDefinition portal, BackendDefinition backend, ConnectionStatus status)
    {
        var authority = portal.Origin.Authority;
        var local = Local(portal, status);
        var saved = status.Grant != null;
        var here = local is not { Approvals.Count: > 0 } && local?.Pending != true
            ? "No approvals or pending sign-ins here."
            : saved ? "End access here and keep the saved connection." : "Cancel pending sign-ins here.";
        var everywhere = saved ? "Delete this saved connection and end client access." : "Cancel all pending sign-ins.";
        var delete = saved ? "Delete your saved connection and end its approvals and pending sign-ins on all portals."
            : "Cancel pending sign-ins for this name on all portals.";
        var keep = saved ? "Your connection stays saved." : "No connection is saved yet.";
        var revoke = saved ? "We’ll try to revoke provider access. This does not sign you out of the provider."
            : "No connection is saved yet. There is no provider credential to revoke.";

        return Removal(backend, "remove-portal", "Remove portal access", "This portal only", here,
            $"End approvals and cancel pending sign-ins on <bdi>{Encode(authority)}</bdi> only. {keep} Other portals are unaffected.",
            Impact(status, authority)) +
            Removal(backend, "disconnect", "Disconnect everywhere", "Every portal", everywhere,
                $"{delete} Other named connections are unchanged.",
                Impact(status), revoke);
    }

    // Only the final button submits the enclosing one-use form. The browser
    // opens and dismisses the modal locally, even without the stylesheet.
    private static string Removal(BackendDefinition backend, string action, string label, string scope,
        string description, string effect, string impact, string? provider = null)
    {
        var key = Key(backend);
        var id = $"{action}-{key}";
        return $"""
            <div class="effect{(provider == null ? "" : " danger")}">
            <p><strong>{scope}</strong> · {description}</p>
            <button type="button" commandfor="{id}" command="show-modal" aria-haspopup="dialog">{label}</button>
            </div>
            <dialog id="{id}" aria-labelledby="title-{id}">
            <h2 tabindex="-1" autofocus id="title-{id}">{label}? <bdi>{key}</bdi></h2>
            <p>{effect}</p>
            {impact}
            {(provider == null ? "" : $"<p>{provider}</p>")}
            <div class="confirm">
            <button type="button" commandfor="{id}" command="close">Cancel</button>
            <button type="submit" name="action" value="{action}">{label}</button>
            </div>
            </dialog>
            """;
    }

    private static string Actions(PortalDefinition portal, BackendDefinition backend, InteractionStore.Pending pending, ConnectionStatus status, bool verified)
    {
        var current = status.Grant;
        var choices = verified ? Consent(portal, pending, backend, status) :
            "<p class=notice>Sign-in issuer unavailable. Restart authorization to try again.</p>" +
            (current?.Approved == true || pending.Selection?.Preference is { Name: not null } ? "" :
                """<button name="action" value="skip">Skip</button>""");
        if (current?.Approved == true)
            choices += $"""
                <div class="effect">
                <p id="revoke-effect"><strong>This client only</strong> · Revoke access to this connection for
                <bdi>{Client(portal, pending)}</bdi> across all its sessions on this portal.
                This cancels its pending sign-ins for this connection. Other clients keep access.</p>
                <button name="action" value="withdraw" aria-describedby="revoke-effect">Revoke access</button>
                </div>
                """;
        if (CanManage(status) && (pending.Selection?.Preference is not { } choice || choice.Name == backend.Connection))
        {
            var replace = current == null || !verified ? "" : $"""
                <div class="effect">
                <p><strong>Replace everywhere</strong> · A successful sign-in replaces <code>{Key(backend)}</code>
                across every portal. All existing approvals and pending sign-ins end.
                Only <bdi>{Client(portal, pending)}</bdi> on this portal gets access.</p>
                <button name="action" value="connect">Allow and replace</button>
                </div>
                """;
            choices += $"""
                <details class="manage">
                <summary>Manage connection</summary>
                {(current == null ? "" : Impact(status))}
                {replace}
                {Removals(portal, backend, status)}
                </details>
                """;
        }
        return choices + """
            <div class="effect">
            <p>Cancelling ends this request. Completed changes stay in place.</p>
            <button name="action" value="cancel">Cancel</button>
            </div>
            """;
    }
}
