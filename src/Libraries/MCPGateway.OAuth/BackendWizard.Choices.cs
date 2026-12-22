using System.Text;
using MCPGateway.Configuration;
using MCPGateway.Core;
using MCPGateway.Observability;
using Microsoft.AspNetCore.Http;
using static MCPGateway.OAuth.InteractionStore;
using static MCPGateway.OAuth.PortalPage;

namespace MCPGateway.OAuth;

internal sealed partial class BackendWizard
{
    private Task<ConnectionChoices> CatalogAsync(PortalDefinition portal, BackendDefinition backend, Pending pending, CancellationToken ct) =>
        grants.ChoicesAsync(portal.Id, backend.Id, pending.Direct ?? pending.Caller!, backend.Choice!.Key, ct);

    private async Task<string> ManageChoicesAsync(HttpContext http, PortalDefinition portal, BackendDefinition backend,
        Pending pending, List<Form>? forms, HashSet<(string, string)> shown)
    {
        try
        {
            var catalog = await CatalogAsync(portal, backend, pending, http.RequestAborted);
            var body = new StringBuilder($"<h3>{Encode(backend.Choice!.Id)}</h3>");
            body.Append(catalog.Current.Name == null ? "<p>No connection selected.</p>" :
                $"<p>Selected <strong>{Encode(catalog.Current.Name)}</strong></p>");
            foreach (var name in catalog.Available.Union(catalog.PendingNames).OrderByDescending(n => n == catalog.Current.Name))
                if (shown.Add((backend.Id, name)))
                    body.Append(await ControlsAsync(http, portal, backend with { Connection = name }, pending, forms, catalog.Current));
            return body.ToString();
        }
        catch (GrantStoreException)
        {
            return $"<p class=notice>{Encode(backend.Id)} · Temporarily unverifiable. Try again later.</p>";
        }
    }

    private async Task<string> PickerAsync(HttpContext http, PortalDefinition portal, BackendDefinition backend, Pending pending)
    {
        var policy = backend.Choice!;
        var catalog = await CatalogAsync(portal, backend, pending, http.RequestAborted);
        var selected = catalog.Current.Name;
        var list = new StringBuilder();
        var approved = false;
        foreach (var name in catalog.Available.OrderByDescending(n => n == selected))
        {
            var grant = grants.Open(portal.Id, backend.Id, pending.Direct ?? pending.Caller!, name, catalog.Current);
            if ((await grant.InspectAsync(http.RequestAborted))?.Grant is not { } current)
                continue;
            var saved = name == selected;
            approved |= saved && current.Approved;
            var account = Encode(current.Account ?? "Unknown provider account");
            list.Append($"""
                <p><button name="action" value="choose:{Encode(name)}">Review {Encode(name)}</button>
                {(saved ? "<strong>Selected</strong> · " : "")}<bdi>{account}</bdi></p>
                """);
        }

        var create = "";
        if (policy.AllowCreate)
        {
            var names = policy.Names.IsEmpty ? "Use letters A–Z or a–z, digits, hyphens or underscores. Start with a letter or digit. Maximum 64 characters. Avoid doubled or trailing underscores."
                : "Allowed names · " + Encode(string.Join(", ", policy.Names));
            var field = catalog.Used >= backend.MaxUserConnections
                ? "<p class=notice>Connection limit reached. Reuse a saved connection or manage your connections.</p>"
                : $"""
                    <p id="name-help">{names} Fixed names are reserved. Do not enter credentials.</p>
                    <label class="new-name">New connection name
                    <input type="text" name="name" maxlength="64" autocomplete="off" spellcheck="false" aria-describedby="name-help"></label>
                    <button name="action" value="create">Review new connection</button>
                    """;
            create = $"""
                <div class="effect"><h3>Create a connection</h3>
                <p>{catalog.Used} of {backend.MaxUserConnections} slots used across portals, including pending sign-ins.</p>
                {field}</div>
                """;
        }

        var csrf = await interactions.IssueFormAsync(http, portal, "backend", pending with
        {
            Selection = new(backend.Id, selected ?? backend.Connection, Binding(backend), null, null, [], null,
                Preference: catalog.Current, Picking: true)
        });
        return $"""
            <section class="connection"><h2>Choose a connection</h2>
            <p><strong>{Encode(backend.Id)}</strong> · Mapping {Encode(policy.Id)} · Default prefix {Encode(backend.Code)}__ · Other names use name_{Encode(backend.Code)}__</p>
            <p>{ConnectionView.ToolAccess(backend)}. Each client needs approval. Reviewing a name changes nothing.</p>
            <form method="post" action="/connections/backend">
            <input type="hidden" name="csrf" value="{csrf}">
            {create}
            {(list.Length == 0 ? "<p>No eligible connections saved.</p>" : list)}
            <div class="actions">
            {(approved ? "" : """<button name="action" value="skip">Skip</button>""")}
            <button name="action" value="cancel">Cancel</button></div></form></section>
            """;
    }

    private async Task PickAsync(HttpContext http, PortalDefinition portal, BackendDefinition backend, Pending pending,
        IFormCollection form, string action)
    {
        var ct = http.RequestAborted;
        var catalog = await CatalogAsync(portal, backend, pending, ct);
        var prior = catalog.Current;
        if (pending.Selection!.Preference is not { } expected || expected.Name != prior.Name || expected.Stamp != prior.Stamp)
            return;
        ConnectionStatus? original = null;
        if (prior.Name != null)
        {
            original = await grants.Open(portal.Id, backend.Id, pending.Direct ?? pending.Caller!, prior.Name, prior).InspectAsync(ct);
            if (original?.Grant == null)
                return;
        }
        if (action == "skip")
        {
            if (original?.Grant?.Approved == true)
                return;
            using var skip = PortalTelemetry.Begin(Operation.Skip, backend: backend);
            skip?.Complete(Outcome.Success);
            await AdvanceAsync(http, portal, pending, "Skipped. No permissions changed.");
            return;
        }
        var creating = action == "create";
        var name = creating ? form["name"].ToString() :
            action.StartsWith("choose:", StringComparison.Ordinal) ? action[7..] : "";
        var policy = backend.Choice!;
        if (!portal.Eligible(backend, name) || catalog.OccupiedPrefixes.Contains(backend.PrefixFor(name)) ||
            (creating ? !policy.AllowCreate || catalog.Reserved.Contains(name) || catalog.Available.Contains(name) ||
                catalog.Used >= backend.MaxUserConnections : !catalog.Available.Contains(name)))
        {
            await RenderAsync(http, Step.Recovery, "Connection unavailable", "Choose another name",
                "<section><p>This name is unavailable or your limit has been reached. Restart login to review eligible connections. No permissions changed.</p></section>", 400);
            return;
        }
        var preference = prior with
        {
            Creating = creating,
            Version = original?.Grant?.Version,
            Impact = original?.Portals.SingleOrDefault(p => p.Authority == portal.Origin.Authority)
        };
        var body = await ControlsAsync(http, portal, backend with { Connection = name }, pending, preference: preference);
        await RenderAsync(http, Step.Consent, "Mapping " + policy.Id, "Review access",
            $"<p class=client>Requested by <bdi>{Client(portal, pending)}</bdi></p>" + body, form: true);
    }

    private static string ChoiceResult(ConnectionChoices.Preference prior) => prior.Name == null
        ? "Selected and approved for this client."
        : $"Switched from {prior.Name}. Other clients need fresh approval. The previous connection is still saved.";
}
