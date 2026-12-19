using MCPKoskino.Observability;
using System.Text.Json;
using MCPKoskino.Configuration;
using Client = MCPKoskino.Configuration.InteractiveAuthorization.Client;

namespace MCPKoskino.OAuth;

internal sealed class ClientMetadata(IHttpClientFactory factory)
{
    internal async Task<bool> AllowsAsync(Client client, string redirect, CancellationToken ct)
    {
        if (Client.RegistrationUri(redirect, preRegistered: !client.UsesMetadata) is not { } registered || !client.Redirects.Contains(registered))
            return false;
        if (!client.UsesMetadata)
            return true;

        // Only a URL from the immutable deployment graph can reach the outbound transport.
        using var http = factory.CreateClient(nameof(ClientMetadata));
        using var response = await PortalTelemetry.SendAsync(Operation.ClientMetadata, () => http.GetAsync(client.Id, ct));
        if (response.StatusCode != System.Net.HttpStatusCode.OK ||
            response.Content.Headers.ContentType?.MediaType is not ("application/json" or "application/client-id+json"))
            return false;

        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct),
                new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
            var root = document.RootElement;
            if (root.GetProperty("client_id").GetString() != client.Id ||
                string.IsNullOrWhiteSpace(root.GetProperty("client_name").GetString()) ||
                root.GetProperty("token_endpoint_auth_method").GetString() != "none" ||
                !Supports("grant_types", "authorization_code") || !Supports("response_types", "code"))
                return false;

            var redirects = root.GetProperty("redirect_uris").EnumerateArray()
                .Select(uri => Client.RegistrationUri(uri.GetString() ?? "")).ToArray();
            return !redirects.Contains(null) && redirects.Contains(registered);

            bool Supports(string name, string expected) => !root.TryGetProperty(name, out var values) ||
                values.EnumerateArray().Select(value => value.GetString()).ToArray().Contains(expected);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return false;
        }
    }
}
