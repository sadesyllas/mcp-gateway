using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MCPKoskino.Configuration;
using MCPKoskino.Core;
using MCPKoskino.Connections;
using MCPKoskino.Observability;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using RefreshStatus = MCPKoskino.Connections.IRefreshProvider.Status;

namespace MCPKoskino.Backends;

/// <summary>Separate browser authorization from token exchange. All provider HTTP runs on the server.</summary>
public sealed class BackendOAuth(IHttpClientFactory clients, TimeProvider time, IBackendRegistrationStore registrations)
    : IRefreshProvider
{
    /// <summary>Server-held metadata for one transaction. Never accept these fields from a callback.</summary>
    public sealed record Provider(Uri Authorization, Uri Token, string Method, string ClientId, bool RequiresIssuer);

    /// <summary>Configure a dedicated public backchannel, independent of the MCP endpoint's private network opt-in.</summary>
    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<BackendOAuth>();
        services.AddHttpClient(nameof(BackendOAuth), client =>
        {
            client.MaxResponseContentBufferSize = 65536;
            client.Timeout = TimeSpan.FromSeconds(10);
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => GuardedTransport.Create());
    }

    /// <summary>Use the exact same configured URI for registration, authorization and redemption.</summary>
    public static Uri Callback(PortalDefinition portal, BackendDefinition backend) =>
        new(portal.Origin, "/signin-backend/" + backend.Id);

    // RFC 9728 and RFC 8414 both insert the well-known segment before the configured path.
    private static Uri Metadata(Uri target, string name) =>
        new(target, "/.well-known/" + name + (target.AbsolutePath == "/" ? "" : target.AbsolutePath));

    private static string Text(JsonElement json, string key) =>
        json.TryGetProperty(key, out var item) && item.GetString() is { Length: > 0 } value &&
        !value.Any(char.IsControl) ? value : throw new InvalidDataException();

    private static Uri Endpoint(JsonElement server, Uri issuer, string key)
    {
        var value = Text(server, key);
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsWellFormedOriginalString() &&
            value == issuer.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath &&
            uri.GetLeftPart(UriPartial.Authority) == issuer.GetLeftPart(UriPartial.Authority)
            ? uri : throw new InvalidDataException();
    }

    private static bool Includes(JsonElement json, string name, string value, bool fallback = false) =>
        json.TryGetProperty(name, out var items) ? items.EnumerateArray().Any(v => v.GetString() == value) : fallback;

    private static async Task<JsonElement> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        using (request)
        using (var response = await client.SendAsync(request, ct))
        {
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created) ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                throw new HttpRequestException("Provider request failed.");
            var result = ParseObject(await response.Content.ReadAsByteArrayAsync(ct));
            return result.TryGetProperty("error", out _) ? throw new InvalidDataException() : result;
        }
    }

    private static JsonElement ParseObject(byte[] body)
    {
        using var json = JsonDocument.Parse(body,
            new() { AllowDuplicateProperties = false, MaxDepth = 16 });
        return json.RootElement.ValueKind == JsonValueKind.Object ? json.RootElement.Clone() : throw new InvalidDataException();
    }

    /// <summary>Verify resource and issuer before registering or redirecting. Never fall back to origin metadata.</summary>
    public Task<Provider> DiscoverAsync(PortalDefinition portal, BackendDefinition backend, CancellationToken ct) =>
        DiscoverAsync(portal, backend, true, ct);

    private async Task<Provider> DiscoverAsync(PortalDefinition portal, BackendDefinition backend, bool register,
        CancellationToken ct)
    {
        using var operation = PortalTelemetry.Begin(Operation.BackendOAuth, backend: backend);
        var auth = (BackendAuthentication.OAuth)backend.Auth;
        using var client = clients.CreateClient(nameof(BackendOAuth));
        var resource = await SendAsync(client, new(HttpMethod.Get,
            Metadata(backend.Endpoint, "oauth-protected-resource")), ct);
        if (Text(resource, "resource") != backend.Endpoint.AbsoluteUri ||
            !Includes(resource, "authorization_servers", auth.Issuer.OriginalString) ||
            !Includes(resource, "bearer_methods_supported", "header", true) ||
            auth.Scopes.Any(s => s != "offline_access" && !Includes(resource, "scopes_supported", s, true)))
            throw new InvalidDataException();

        var server = await SendAsync(client, new(HttpMethod.Get,
            Metadata(auth.Issuer, "oauth-authorization-server")), ct);
        if (Text(server, "issuer") != auth.Issuer.OriginalString ||
            !Includes(server, "response_types_supported", "code") ||
            !Includes(server, "grant_types_supported", "authorization_code", true) ||
            !register && !Includes(server, "grant_types_supported", "refresh_token", true) ||
            !Includes(server, "code_challenge_methods_supported", "S256") ||
            !Includes(server, "protected_resources", backend.Endpoint.AbsoluteUri, true) ||
            // Refresh permission may be advertised solely by the issuer. If the issuer omits
            // scope metadata, retain only previously declared resource permission for this scope.
            auth.Scopes.Any(s => !Includes(server, "scopes_supported", s,
                s != "offline_access" || Includes(resource, "scopes_supported", s))) ||
            auth.Registration == "clientMetadata" &&
                !(server.TryGetProperty("client_id_metadata_document_supported", out var supported) && supported.GetBoolean()))
            throw new InvalidDataException();
        var authorization = Endpoint(server, auth.Issuer, "authorization_endpoint");
        var token = Endpoint(server, auth.Issuer, "token_endpoint");
        var requiresIssuer = server.TryGetProperty("authorization_response_iss_parameter_supported", out var iss) && iss.GetBoolean();
        const string methods = "token_endpoint_auth_methods_supported";
        var method = auth.ClientSecret == null ? "none" :
            Includes(server, methods, "client_secret_basic", true) ? "client_secret_basic" : "client_secret_post";
        if (!Includes(server, methods, method, method == "client_secret_basic"))
            throw new InvalidDataException();

        var id = auth.ClientId;
        if (auth.Registration == "dynamic")
        {
            var registration = Endpoint(server, auth.Issuer, "registration_endpoint");
            var redirect = Callback(portal, backend).AbsoluteUri;
            var binding = JsonSerializer.Serialize(new
            {
                Portal = portal.Id,
                backend.Id,
                backend.Endpoint,
                backend.AllowPrivate,
                auth,
                registration,
                authorization,
                token,
                redirect
            });
            id = !register ? await registrations.ReadAsync(binding, ct) :
                await registrations.GetOrRegisterAsync(binding, RegisterAsync, ct);

            async Task<string> RegisterAsync(CancellationToken cancellation)
            {
                var response = await SendAsync(client, new(HttpMethod.Post, registration)
                {
                    Content = JsonContent.Create(new
                    {
                        client_name = Product.Name,
                        redirect_uris = new[] { redirect },
                        grant_types = Includes(server, "grant_types_supported", "refresh_token") ?
                            new[] { "authorization_code", "refresh_token" } : ["authorization_code"],
                        response_types = new[] { "code" },
                        token_endpoint_auth_method = "none"
                    })
                }, cancellation);
                // Some providers include an unsolicited secret even for public registrations.
                // Require the negotiated method and keep only the ID. Never use a secret as a fallback.
                if (Text(response, "token_endpoint_auth_method") != "none" ||
                    !Includes(response, "redirect_uris", redirect) || response.GetProperty("redirect_uris").GetArrayLength() != 1)
                    throw new InvalidDataException();
                return Text(response, "client_id");
            }
        }
        operation?.Complete(Outcome.Success);
        return new(authorization, token, method, id!, requiresIssuer);
    }

    /// <summary>Build a code flow with fresh state and a server-held high-entropy verifier.</summary>
    public static string Authorize(PortalDefinition portal, BackendDefinition backend, Provider provider, string state, string verifier)
    {
        var auth = (BackendAuthentication.OAuth)backend.Auth;
        return QueryHelpers.AddQueryString(provider.Authorization.AbsoluteUri, new Dictionary<string, string?>
        {
            ["client_id"] = provider.ClientId,
            ["redirect_uri"] = Callback(portal, backend).AbsoluteUri,
            ["response_type"] = "code",
            ["scope"] = auth.Scopes.IsEmpty ? null : string.Join(' ', auth.Scopes),
            ["resource"] = backend.Endpoint.AbsoluteUri,
            ["state"] = state,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
        });
    }

    /// <summary>Redeem a consumed transaction once. Accept no implicit scope expansion or unknown lifetime.</summary>
    public async Task<(BackendTokens Tokens, ImmutableArray<string> Scopes)> ExchangeAsync(PortalDefinition portal,
        BackendDefinition backend, Provider provider, string code, IGrantTransaction login, CancellationToken ct)
    {
        using var operation = PortalTelemetry.Begin(Operation.BackendOAuth, backend: backend);
        var auth = (BackendAuthentication.OAuth)backend.Auth;
        using var client = clients.CreateClient(nameof(BackendOAuth));
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["redirect_uri"] = Callback(portal, backend).AbsoluteUri,
            ["code"] = code,
            ["resource"] = backend.Endpoint.AbsoluteUri,
            ["code_verifier"] = login.Verifier()
        };
        var request = TokenRequest(provider, auth, form);
        var started = time.GetUtcNow();
        var result = await SendAsync(client, request, ct);
        return ParseTokens(backend, auth.Scopes, result, started, null, operation);
    }

    private static HttpRequestMessage TokenRequest(Provider provider, BackendAuthentication.OAuth auth,
        Dictionary<string, string> form)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, provider.Token);
        if (provider.Method == "client_secret_basic")
        {
            var pair = WebUtility.UrlEncode(provider.ClientId) + ":" + WebUtility.UrlEncode(auth.ClientSecret!.Reveal());
            request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(pair)));
        }
        else
        {
            form["client_id"] = provider.ClientId;
            if (provider.Method == "client_secret_post")
                form["client_secret"] = auth.ClientSecret!.Reveal();
        }
        request.Content = new FormUrlEncodedContent(form);
        return request;
    }

    private static (BackendTokens Tokens, ImmutableArray<string> Scopes) ParseTokens(BackendDefinition backend,
        ImmutableArray<string> approved, JsonElement result, DateTimeOffset started, string? priorRefresh,
        PortalTelemetry.Scope? operation)
    {
        var auth = (BackendAuthentication.OAuth)backend.Auth;
        var access = Text(result, "access_token");
        if (!Text(result, "token_type").Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
            !result.TryGetProperty("expires_in", out var lifetime) || !lifetime.TryGetInt32(out var seconds) || seconds <= 0 ||
            !BackendAccess.ValidBearer(access))
        {
            operation?.Complete(Outcome.InvalidBearer);
            throw new InvalidDataException();
        }
        if (result.TryGetProperty("resource", out var resource) && resource.GetString() != backend.Endpoint.AbsoluteUri ||
            result.TryGetProperty("iss", out var issuer) && issuer.GetString() != auth.Issuer.OriginalString)
        {
            operation?.Complete(Outcome.InvalidBinding);
            throw new InvalidDataException();
        }
        var scopes = result.TryGetProperty("scope", out _) ?
            Text(result, "scope").Split(' ').ToImmutableArray() : approved;
        if (scopes.Distinct().Count() != scopes.Length || scopes.Except(approved).Any() ||
            priorRefresh != null && scopes.Length != approved.Length)
        {
            operation?.Complete(Outcome.InvalidScope);
            throw new InvalidDataException();
        }
        // RFC 6749 §6 permits omission on a successful refresh. A malformed replacement
        // is not an omission and may already have consumed the old token.
        var refresh = result.TryGetProperty("refresh_token", out _) ? Text(result, "refresh_token") : priorRefresh;
        if (refresh != null && string.IsNullOrWhiteSpace(refresh))
            throw new InvalidDataException();
        operation?.Complete(Outcome.Success);
        return (new BackendTokens(access, started.AddSeconds(seconds), refresh), scopes);
    }

    /// <inheritdoc/>
    public async Task<(RefreshStatus Result, BackendTokens? Tokens)> RefreshAsync(PortalDefinition portal,
        BackendDefinition backend, GrantSnapshot current, IRefreshLease lease, CancellationToken ct)
    {
        RefreshForm? submission = null;
        try
        {
            var provider = await DiscoverAsync(portal, backend, false, ct);
            if (current.Refresh(time.GetUtcNow()) is not { } refresh)
                return (RefreshStatus.Stale, null);
            using var client = clients.CreateClient(nameof(BackendOAuth));
            using var request = TokenRequest(provider, (BackendAuthentication.OAuth)backend.Auth, new()
            {
                ["grant_type"] = "refresh_token",
                ["resource"] = backend.Endpoint.AbsoluteUri,
                ["refresh_token"] = refresh
            });
            submission = new RefreshForm(request.Content!);
            request.Content = submission;
            if (!await lease.StartExchangeAsync(ct))
                return (RefreshStatus.Stale, null);
            var started = time.GetUtcNow();
            if (started >= lease.ExpiresAt)
                return (RefreshStatus.Stale, null);
            ct.ThrowIfCancellationRequested();
            using var response = await client.SendAsync(request, ct);
            var body = await response.Content.ReadAsByteArrayAsync(ct);
            if (body.Length == 0 && IsRejection(response.StatusCode))
                return (RefreshStatus.Unavailable, null);
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                return (RefreshStatus.Uncertain, null);
            var result = ParseObject(body);
            if (response.StatusCode != HttpStatusCode.OK || result.TryGetProperty("error", out _))
                return (RefreshFailure(response.StatusCode, result), null);
            using var validation = PortalTelemetry.Begin(Operation.BackendOAuth, backend: backend);
            var (tokens, _) = ParseTokens(backend, current.Scopes, result, started, refresh, validation);
            return (RefreshStatus.Success, tokens);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Only the live owner can prove that the token never left the form.
            // A crash leaves the durable dispatch marker for the next replica.
            var unsent = submission == null || submission.TryClaim();
            return (unsent ? RefreshStatus.Unavailable : RefreshStatus.Uncertain, null);
        }
    }

    // The refresh credential exists only in the form body. Setup failures and
    // lost replies can have identical error codes. Let the writer or the failure
    // handler claim the body once, before any bytes can reach the transport.
    private sealed class RefreshForm : HttpContent
    {
        private readonly HttpContent form;
        private int claimed;

        internal RefreshForm(HttpContent form)
        {
            this.form = form;
            Headers.ContentType = form.Headers.ContentType;
        }

        internal bool TryClaim() => Interlocked.Exchange(ref claimed, 1) == 0;

        protected override bool TryComputeLength(out long length)
        {
            var size = form.Headers.ContentLength;
            length = size.GetValueOrDefault();
            return size.HasValue;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            if (!TryClaim())
                throw new HttpRequestException("Refresh form already claimed.");
            return form.CopyToAsync(stream, context, ct);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                form.Dispose();
            base.Dispose(disposing);
        }
    }

    private static bool IsRejection(HttpStatusCode status) =>
        status is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests;

    private static RefreshStatus RefreshFailure(HttpStatusCode status, JsonElement result)
    {
        // An error status does not rule out rotation. Never permit reuse when
        // a response carries credentials, including alongside an OAuth error.
        if (result.TryGetProperty("access_token", out _) || result.TryGetProperty("refresh_token", out _))
            return RefreshStatus.Uncertain;
        var error = result.TryGetProperty("error", out _) ? Text(result, "error") : null;
        if (error == "invalid_grant")
            return RefreshStatus.InvalidGrant;
        if (IsRejection(status) ||
            status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized && error != null ||
            (int)status >= 400 && error is "temporarily_unavailable" or "server_error")
            return RefreshStatus.Unavailable;
        return RefreshStatus.Uncertain;
    }
}
