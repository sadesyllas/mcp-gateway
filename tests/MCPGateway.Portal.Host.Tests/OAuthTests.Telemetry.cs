using System.Net;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;
using static MCPGateway.Portal.Host.Tests.OtlpReceiver;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task BackendReturnReportsLinkOnlyOnTerminalRequest(bool shared, bool denied)
    {
        const string handoffTrace = "afbb61fe5cd443d5a03687ac2ed6a3d8";
        const string terminalTrace = "7f24fbc59bc4487ea4df8a7aeefcb739";
        if (shared)
            SharedBackends();
        else
            BackendGraph();
        using var oauth = new IndependentProvider { ExpectedCallback = shared ? SharedBackend : BackendRedirect };
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        var markers = new List<string> { "seeded-" };
        await using (var app = await StartAsync(graph, provider, endpoint: receiver.Endpoint))
        {
            oauth.Attach(app);
            using var http = Http(app);
            string terminalUrl;
            string cookies;
            if (shared)
            {
                var tab = await BackendStart(http, http, oauth);
                using var callback = Http(app);
                callback.DefaultRequestHeaders.Add("traceparent", $"00-{handoffTrace}-882eb6b57db724b3-01");
                using var redirect = await Hop(callback, ProviderResponse(tab.Callback), tab.Auth);
                using var replay = await Hop(http, tab.Callback, tab.Auth, 400);
                Assert.Equal(0, oauth.Exchanges);
                var resume = redirect.Headers.Location!;
                Assert.StartsWith(Origin + "backend/resume?handoff=", resume.AbsoluteUri);
                markers.Add(QueryHelpers.ParseQuery(resume.Query)["handoff"].ToString());
                terminalUrl = resume.AbsoluteUri;
                cookies = tab.Portal;
            }
            else
            {
                var tab = await Connect(http, http, oauth);
                terminalUrl = ProviderResponse(new Uri(new Uri(Origin), tab.Path).AbsoluteUri);
                cookies = tab.Cookies;
            }

            using var terminal = Http(app);
            terminal.DefaultRequestHeaders.Add("traceparent", $"00-{terminalTrace}-882eb6b57db724b3-01");
            using var result = await Hop(terminal, terminalUrl, cookies);
            using var spent = await Hop(http, terminalUrl, cookies, 400);
            using var page = await Receipt(http, result, cookies);
            Assert.Contains(denied ? "declined" : "Connected.", await page.Content.ReadAsStringAsync(Ct));
            Assert.Equal(denied ? 0 : 1, oauth.Exchanges);
            Assert.Equal(denied, await SearchGrant(app).ReadAsync(Ct) == null);
        }

        Assert.All(markers, marker => Assert.DoesNotContain(marker, receiver.Raw));
        foreach (var (signal, traceField, tagsField) in new[] { ("traces", 1, 9), ("logs", 9, 6) })
        {
            var records = receiver.Records(signal).Where(row => Fields(row, traceField).Any())
                .Select(row => (Trace: Convert.ToHexStringLower(Assert.Single(Fields(row, traceField))), Tags: Attributes(row, tagsField)))
                .ToArray();
            if (shared)
            {
                var handoff = records.Where(r => r.Trace == handoffTrace).ToArray();
                Assert.Equal("Success", Assert.Single(handoff, r => r.Tags["operation"] == "Callback").Tags["outcome"]);
                Assert.DoesNotContain(handoff, r => r.Tags["operation"] == "Link");
            }
            var link = Assert.Single(records, r => r.Tags["operation"] == "Link" && r.Tags.ContainsKey("backend"));
            Assert.Equal(terminalTrace, link.Trace);
            Assert.Equal("search", link.Tags["backend"]);
            Assert.Equal(denied ? "Rejected" : "Success", link.Tags["outcome"]);
        }

        string ProviderResponse(string callback)
        {
            markers.Add(QueryHelpers.ParseQuery(new Uri(callback).Query)["state"].ToString());
            return denied ? callback.Replace("code=seeded-independent-code", "error=denied&error_description=seeded-error") : callback;
        }
    }

    [Fact]
    public async Task StoreLossAndOAuthExchangeAreVisibleWithoutCredentials()
    {
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        var code = await Code(Document);
        string reference;
        await using (var app = await StartAsync(graph, provider, endpoint: receiver.Endpoint))
        {
            using var client = Http(app);
            reference = await Redeem(client, code, Document);
            await List(client, reference, HttpStatusCode.OK);
            await DisableDatabaseAsync();
            await List(client, reference, HttpStatusCode.ServiceUnavailable);
            await List(client, provider.AccessToken!, HttpStatusCode.OK);
            await database.AllowConnectionsAsync(db.Database, true, Ct);
        }
        foreach (var secret in new[] { "seeded-", code, reference, provider.AccessToken!, provider.IdToken!,
            provider.UserId, Tenant, Document, Redirect, Host, Pkce(Verifier), db.Database })
            Assert.DoesNotContain(secret, receiver.Raw);

        var spans = receiver.Records("traces").Select(row => Attributes(row, 9)).ToArray();
        foreach (var (operation, outcome) in new[] { ("ClientMetadata", "Success"), ("Token", "Success"),
            ("ReferenceAuthentication", "Success"), ("Store", "Unavailable"), ("Http", "Unavailable"),
            ("DirectAuthentication", "Success") })
            Assert.Contains(spans, tags => tags["operation"] == operation && tags["outcome"] == outcome);
    }
}
