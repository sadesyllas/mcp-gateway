using System.Net;
using Xunit;
using static MCPGateway.Portal.Host.Tests.OtlpReceiver;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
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
