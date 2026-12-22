using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MCPGateway.Configuration;
using MCPGateway.Core;
using MCPGateway.Connections;
using MCPGateway.Observability;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using RefreshStatus = MCPGateway.Connections.IRefreshProvider.Status;

namespace MCPGateway.Backends;

/// <summary>Separate browser authorization from token exchange. All provider HTTP runs on the server.</summary>
public sealed class BackendOAuth(IHttpClientFactory clients, TimeProvider time, IBackendRegistrationStore registrations)
    : IRefreshProvider
{
    /// <summary>Server-held metadata for one transaction. Never accept these fields from a callback.</summary>
    public sealed record Provider(Uri Authorization, Uri Token, string Method, BackendRegistration Registration,
        Uri Redirect, bool RequiresIssuer, Uri? DiscoveredIssuer = null);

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

    private enum Purpose { Connect, Refresh, Revoke }
    private sealed class RegistrationChanged : InvalidOperationException;

    /// <summary>Read public metadata only. Never register or initiate sign-in during review.</summary>
    public async Task<string> ReviewIssuerAsync(BackendDefinition backend, CancellationToken ct)
    {
        using var client = clients.CreateClient(nameof(BackendOAuth));
        var (auth, _) = await MetadataAsync(client, backend, Purpose.Connect, ct);
        return auth.Issuer.OriginalString;
    }

    private static async Task<(BackendAuthentication.OAuth Auth, JsonElement Server)> MetadataAsync(
        HttpClient client, BackendDefinition backend, Purpose purpose, CancellationToken ct)
    {
        var auth = (BackendAuthentication.OAuth)backend.Auth;
        var resource = await SendAsync(client, new(HttpMethod.Get,
            Metadata(backend.Endpoint, "oauth-protected-resource")), ct);
        if (auth.DiscoverIssuer)
        {
            if (!resource.TryGetProperty("authorization_servers", out var servers))
                throw new InvalidDataException();
            var value = servers.GetArrayLength() == 1 ? servers[0].GetString() : null;
            if (!Uri.TryCreate(value, UriKind.Absolute, out var selected) || !selected.IsWellFormedOriginalString() ||
                selected.GetLeftPart(UriPartial.Authority) != auth.Issuer.OriginalString ||
                value != auth.Issuer.OriginalString && value != auth.Issuer.OriginalString + selected.AbsolutePath)
                throw new InvalidDataException();
            auth = auth with { Issuer = selected };
        }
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
            purpose == Purpose.Refresh && !Includes(server, "grant_types_supported", "refresh_token", true) ||
            !Includes(server, "code_challenge_methods_supported", "S256") ||
            !Includes(server, "protected_resources", backend.Endpoint.AbsoluteUri, true) ||
            // Refresh permission may be advertised solely by the issuer. If the issuer omits
            // scope metadata, retain only previously declared resource permission for this scope.
            auth.Scopes.Any(s => !Includes(server, "scopes_supported", s,
                s != "offline_access" || Includes(resource, "scopes_supported", s))) ||
            auth.Registration == "clientMetadata" &&
                !(server.TryGetProperty("client_id_metadata_document_supported", out var supported) && supported.GetBoolean()))
            throw new InvalidDataException();
        return (auth, server);
    }

    /// <summary>Verify resource and issuer before registering or redirecting. Never fall back to origin metadata.</summary>
    public Task<Provider> DiscoverAsync(PortalDefinition portal, BackendDefinition backend, CancellationToken ct, string? reviewedIssuer = null) =>
        DiscoverAsync(portal, backend, Purpose.Connect, null, ct, reviewedIssuer);

    private async Task<Provider> DiscoverAsync(PortalDefinition portal, BackendDefinition backend, Purpose purpose,
        BackendRegistration? expected, CancellationToken ct, string? reviewedIssuer = null)
    {
        using var operation = PortalTelemetry.Begin(Operation.BackendOAuth, backend: backend);
        var key = BackendReturn.Key(portal, backend);
        var observed = await registrations.ReadAsync(key, ct);
        if (purpose != Purpose.Connect && (expected == null || observed != expected))
            throw new InvalidDataException();
        using var client = clients.CreateClient(nameof(BackendOAuth));
        var (auth, server) = await MetadataAsync(client, backend, purpose, ct);
        if (purpose == Purpose.Connect && auth.DiscoverIssuer && reviewedIssuer != auth.Issuer.OriginalString)
            throw new InvalidDataException();
        var authorization = Endpoint(server, auth.Issuer, "authorization_endpoint");
        var token = Endpoint(server, auth.Issuer, "token_endpoint");
        var requiresIssuer = server.TryGetProperty("authorization_response_iss_parameter_supported", out var iss) && iss.GetBoolean();
        var revoke = purpose == Purpose.Revoke;
        string Method(string methods, bool revoking)
        {
            var method = auth.ClientSecret == null ? "none" :
                Includes(server, methods, "client_secret_basic", true) ? "client_secret_basic" : "client_secret_post";
            return Includes(server, methods, method, method == "client_secret_basic" || revoking && method == "none")
                ? method : throw new InvalidDataException();
        }

        var method = Method("token_endpoint_auth_methods_supported", false);
        var registration = auth.Registration == "dynamic" ? Endpoint(server, auth.Issuer, "registration_endpoint") : null;
        // Only validated metadata can supersede an existing registration, even for
        // an optional endpoint that this request won't contact.
        var revocation = server.TryGetProperty("revocation_endpoint", out _)
            ? Endpoint(server, auth.Issuer, "revocation_endpoint") : null;
        var redirect = BackendReturn.Redirect(portal, auth.Issuer, requiresIssuer).AbsoluteUri;
        var binding = JsonSerializer.Serialize(new
        {
            registration,
            authorization,
            token,
            method,
            redirect,
            Revocation = revocation?.OriginalString
        });
        if (auth.DiscoverIssuer)
            binding = JsonSerializer.Serialize(new { binding, issuer = auth.Issuer.OriginalString });
        var actual = purpose == Purpose.Connect
            ? await registrations.GetOrRegisterAsync(key, binding, observed?.Generation, RegisterAsync, ct)
            : expected?.Binding == binding ? expected : throw new RegistrationChanged();

        async Task<string> RegisterAsync(CancellationToken cancellation)
        {
            if (registration == null)
                return auth.ClientId!;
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

        operation?.Complete(Outcome.Success);
        return new(authorization, revoke ? revocation ?? throw new InvalidDataException() : token,
            revoke ? Method("revocation_endpoint_auth_methods_supported", true) : method, actual, new Uri(redirect), requiresIssuer, auth.DiscoverIssuer ? auth.Issuer : null);
    }

    /// <summary>Check the exact client again after a browser round trip or new discovery.</summary>
    public async Task<bool> IsCurrentAsync(Provider provider, CancellationToken ct) =>
        await registrations.ReadAsync(provider.Registration.Key, ct) == provider.Registration;

    /// <summary>Build a code flow with fresh state and a server-held high-entropy verifier.</summary>
    public static string Authorize(BackendDefinition backend, Provider provider, string state, string verifier)
    {
        var auth = (BackendAuthentication.OAuth)backend.Auth;
        return QueryHelpers.AddQueryString(provider.Authorization.AbsoluteUri, new Dictionary<string, string?>
        {
            ["client_id"] = provider.Registration.ClientId,
            ["redirect_uri"] = provider.Redirect.AbsoluteUri,
            ["response_type"] = "code",
            ["scope"] = auth.Scopes.IsEmpty ? null : string.Join(' ', auth.Scopes),
            ["resource"] = backend.Endpoint.AbsoluteUri,
            ["state"] = state,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
        });
    }

    /// <summary>Redeem a consumed transaction once. Accept no implicit scope expansion or unknown lifetime.</summary>
    public async Task<(BackendTokens Tokens, ImmutableArray<string> Scopes)> ExchangeAsync(
        BackendDefinition backend, Provider provider, string code, IGrantTransaction login, CancellationToken ct)
    {
        using var operation = PortalTelemetry.Begin(Operation.BackendOAuth, backend: backend);
        var auth = (BackendAuthentication.OAuth)backend.Auth;
        using var client = clients.CreateClient(nameof(BackendOAuth));
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["redirect_uri"] = provider.Redirect.AbsoluteUri,
            ["code"] = code,
            ["resource"] = backend.Endpoint.AbsoluteUri,
            ["code_verifier"] = login.Verifier()
        };
        var request = TokenRequest(provider, auth, form);
        var started = time.GetUtcNow();
        var result = await SendAsync(client, request, ct);
        return ParseTokens(backend, provider, auth.Scopes, result, started, null, operation);
    }

    private static HttpRequestMessage TokenRequest(Provider provider, BackendAuthentication.OAuth auth,
        Dictionary<string, string> form)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, provider.Token);
        if (provider.Method == "client_secret_basic")
        {
            var pair = WebUtility.UrlEncode(provider.Registration.ClientId) + ":" + WebUtility.UrlEncode(auth.ClientSecret!.Reveal());
            request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(pair)));
        }
        else
        {
            form["client_id"] = provider.Registration.ClientId;
            if (provider.Method == "client_secret_post")
                form["client_secret"] = auth.ClientSecret!.Reveal();
        }
        request.Content = new FormUrlEncodedContent(form);
        return request;
    }

    private static (BackendTokens Tokens, ImmutableArray<string> Scopes) ParseTokens(BackendDefinition backend,
        Provider provider, ImmutableArray<string> approved, JsonElement result, DateTimeOffset started, string? priorRefresh,
        PortalTelemetry.Scope? operation)
    {
        var auth = (BackendAuthentication.OAuth)backend.Auth;
        var registration = provider.Registration;
        var access = Text(result, "access_token");
        if (!Text(result, "token_type").Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
            !result.TryGetProperty("expires_in", out var lifetime) || !lifetime.TryGetInt32(out var seconds) || seconds <= 0 ||
            !BackendAccess.ValidBearer(access))
        {
            operation?.Complete(Outcome.InvalidBearer);
            throw new InvalidDataException();
        }
        if (result.TryGetProperty("resource", out var resource) && resource.GetString() != backend.Endpoint.AbsoluteUri ||
            result.TryGetProperty("iss", out var issuer) && issuer.GetString() != (provider.DiscoveredIssuer ?? auth.Issuer).OriginalString)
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
        return (new BackendTokens(access, started.AddSeconds(seconds), refresh, registration: registration), scopes);
    }

    /// <summary>After local commit, attempt RFC 7009 revocation using the existing registration only.
    /// Provider errors, missing metadata and network failures cannot undo local removal.</summary>
    public async Task<bool> RevokeAsync(PortalDefinition portal, BackendDefinition backend, BackendTokens tokens)
    {
        using var operation = PortalTelemetry.Begin(Operation.ProviderRevocation, backend: backend);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var provider = await DiscoverAsync(portal, backend, Purpose.Revoke, tokens.Registration, budget.Token);
            if (!await IsCurrentAsync(provider, budget.Token))
                return false;
            using var client = clients.CreateClient(nameof(BackendOAuth));
            using var request = TokenRequest(provider, (BackendAuthentication.OAuth)backend.Auth, new()
            {
                ["token"] = tokens.Refresh() ?? tokens.Access(),
                ["token_type_hint"] = tokens.Refresh() == null ? "access_token" : "refresh_token"
            });
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            var success = response.StatusCode == HttpStatusCode.OK;
            operation?.Complete(success ? Outcome.Success : Outcome.Rejected);
            return success;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException
            or InvalidOperationException or JsonException or InvalidDataException or GrantStoreException
            or CryptographicException or System.Data.Common.DbException or TimeoutException or FormatException)
        {
            operation?.Complete(Outcome.Unavailable);
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task<(RefreshStatus Result, BackendTokens? Tokens)> RefreshAsync(PortalDefinition portal,
        BackendDefinition backend, GrantSnapshot current, IRefreshLease lease, CancellationToken ct)
    {
        RefreshForm? submission = null;
        try
        {
            var provider = await DiscoverAsync(portal, backend, Purpose.Refresh, current.Registration, ct);
            if (current.Refresh(time.GetUtcNow()) is not { } refresh)
                return (RefreshStatus.Stale, null);
            using var client = clients.CreateClient(nameof(BackendOAuth));
            using var request = TokenRequest(provider, (BackendAuthentication.OAuth)backend.Auth, new()
            {
                ["grant_type"] = "refresh_token",
                ["resource"] = backend.Endpoint.AbsoluteUri,
                ["refresh_token"] = refresh
            });
            submission = new RefreshForm(request.Content!, lease, time, ct);
            request.Content = submission;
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
            var (tokens, _) = ParseTokens(backend, provider, current.Scopes, result, started, refresh, validation);
            return (RefreshStatus.Success, tokens);
        }
        catch (RegistrationChanged)
        {
            // Validated metadata now describes another registration. No refresh
            // was sent. Only the owner of the affected generation may retire it.
            return (RefreshStatus.InvalidGrant, null);
        }
        catch (Exception)
        {
            // Cancellation can race a late transport writer. Close its gate before
            // reporting a provably unsent request, even if the operation timed out.
            var result = submission?.Stop() ?? RefreshStatus.Unavailable;
            if (result != RefreshStatus.Unavailable)
                ct.ThrowIfCancellationRequested();
            return (result, null);
        }
    }

    // Only the writer can advance from waiting to marking to marked to released.
    // Stop can close the gate at any point, including while storage is replying.
    private sealed class RefreshForm : HttpContent
    {
        private const int Waiting = 0, Marking = 1, Marked = 2, Released = 3, Stale = 4, Closed = 5;
        private readonly HttpContent form;
        private readonly IRefreshLease lease;
        private readonly TimeProvider time;
        private readonly CancellationToken operation;
        private int state;

        internal RefreshForm(HttpContent form, IRefreshLease lease, TimeProvider time, CancellationToken operation)
        {
            this.form = form;
            this.lease = lease;
            this.time = time;
            this.operation = operation;
            Headers.ContentType = form.Headers.ContentType;
        }

        internal RefreshStatus Stop() => Interlocked.Exchange(ref state, Closed) switch
        {
            Waiting or Marked => RefreshStatus.Unavailable,
            Released => RefreshStatus.Uncertain,
            Stale => RefreshStatus.Stale,
            // A missing acknowledgement cannot establish whether the marker stuck.
            _ => throw new GrantStoreException()
        };

        private void Advance(int expected, int next)
        {
            if (Interlocked.CompareExchange(ref state, next, expected) != expected)
                throw new HttpRequestException("Refresh form unavailable.");
        }

        protected override bool TryComputeLength(out long length)
        {
            var size = form.Headers.ContentLength;
            length = size.GetValueOrDefault();
            return size.HasValue;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(operation, ct);
            var token = linked.Token;
            token.ThrowIfCancellationRequested();
            Advance(Waiting, Marking);
            // Connection setup can outlast the grant or ownership. Recheck both
            // against the primary, committing the fence before any form bytes.
            if (!await lease.StartExchangeAsync(token))
            {
                Advance(Marking, Stale);
                throw new HttpRequestException("Refresh authority expired.");
            }
            Advance(Marking, Marked);
            token.ThrowIfCancellationRequested();
            if (time.GetUtcNow() >= lease.ExpiresAt)
                throw new HttpRequestException("Refresh authority expired.");
            Advance(Marked, Released);
            await form.CopyToAsync(stream, context, token);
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
