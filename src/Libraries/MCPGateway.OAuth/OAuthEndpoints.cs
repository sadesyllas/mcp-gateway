using MCPGateway.Observability;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MCPGateway.Configuration;
using MCPGateway.Core;
using MCPGateway.Identity;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;

namespace MCPGateway.OAuth;

/// <summary>Install between trusted routing and endpoint authorization, including authentication middleware.</summary>
public static class OAuthEndpoints
{
    private const string Server = OpenIddictServerAspNetCoreDefaults.AuthenticationScheme;
    private static readonly string[] AuthorizationFields =
        ["client_id", "redirect_uri", "resource", "response_type", "scope", "state", "code_challenge", "code_challenge_method"];

    /// <summary>Validate the portal-specific request before OpenIddict can redirect to any registered client.</summary>
    public static void UsePortalAuthentication(this IApplicationBuilder app)
    {
        app.Use(PrepareAsync);
        app.UseAuthentication();
        app.Use(CompleteAsync);
    }

    // Apply privacy policy even when admission ends a callback before it reaches the handler.
    internal static Operation? PrepareRoute(HttpContext http)
    {
        var route = Classify(http.Request);
        if (route.HasValue)
        {
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";
        }
        return route;
    }

    internal static bool IsBackendReturn(HttpRequest request) =>
        ProviderHandoff.IsBackend(request) || request.Path.StartsWithSegments("/connections/complete");

    private static Operation? Classify(HttpRequest request) =>
        request.Path.Value!.TrimEnd('/').ToLowerInvariant() switch
        {
            "/authorize" => Operation.Authorize,
            "/finish" => Operation.Finish,
            "/token" => Operation.Token,
            "/revoke" => Operation.Revoke,
            "/connections" => Operation.Connections,
            "/connections/backend" => Operation.Link,
            _ when IsBackendReturn(request) => Operation.Callback,
            _ when ProviderHandoff.IsRoute(request) => Operation.Callback,
            _ when request.Path.StartsWithSegments("/.well-known") => Operation.Discovery,
            _ => (Operation?)null
        };

    private static async Task PrepareAsync(HttpContext http, RequestDelegate next)
    {
        var request = http.Request;
        var portal = http.Features.Get<PortalDefinition>();
        if (portal is null)
        {
            await next(http);
            return;
        }

        var path = request.Path.Value!;
        var operation = Classify(request);
        var oauth = operation.HasValue;
        if (!oauth && ReferenceBearer.Select(http) is null)
        {
            await next(http);
            return;
        }
        using var scope = operation is { } known ? PortalTelemetry.Begin(known) : null;
        await ProcessAsync(http, next, portal, path, oauth);
        scope?.Complete(http.Response.StatusCode);
    }

    private static async Task ProcessAsync(HttpContext http, RequestDelegate next, PortalDefinition portal,
        string path, bool oauth)
    {
        var request = http.Request;
        try
        {
            if (oauth)
            {
                if (portal.OAuth is null)
                {
                    http.Response.StatusCode = 404;
                    return;
                }
                if (http.Features.Get<ProviderHandoff.Resolved>() is { } resolved)
                {
                    await http.RequestServices.GetRequiredService<ProviderHandoff>().HandleAsync(http, portal, resolved);
                    return;
                }
                if (HttpMethods.IsGet(request.Method) && Metadata(path, portal) is { } metadata)
                {
                    await http.Response.WriteAsJsonAsync(metadata, http.RequestAborted);
                    return;
                }
                if (BackendWizard.Enabled(portal) && !request.Headers.ContainsKey("Authorization"))
                {
                    var choice = path == "/connections/backend" ? await FormAsync(http) : null;
                    if (choice != null || HttpMethods.IsGet(request.Method) && request.Path.StartsWithSegments("/connections/complete"))
                    {
                        await http.RequestServices.GetRequiredService<BackendWizard>().HandleAsync(http, portal, choice);
                        return;
                    }
                }
                if (path == "/connections" && !request.QueryString.HasValue && !request.Headers.ContainsKey("Authorization"))
                {
                    if (HttpMethods.IsGet(request.Method))
                    {
                        await http.RequestServices.GetRequiredService<ProviderHandoff>().StartEntraAsync(http, portal, null);
                        return;
                    }
                    if (await FormAsync(http) is { } selection)
                    {
                        await http.RequestServices.GetRequiredService<ConnectionsPage>().SubmitAsync(http, portal, selection);
                        return;
                    }
                }
                if (request.Headers.ContainsKey("Authorization") || !await ValidRequestAsync(http, portal))
                {
                    if (path == "/finish")
                        await ConnectionsPage.RestartAsync(http);
                    else
                        await ErrorAsync(http, "invalid_request");
                    return;
                }
            }
            if (path == "/token")
                await RedeemAsync(http, next);
            else
                await next(http);
        }
        catch (OpenIddictExceptions.ConcurrencyException) when (path == "/token" && !http.Response.HasStarted)
        {
            await ErrorAsync(http, "invalid_grant");
        }
        catch (InvalidDataException) when (!http.Response.HasStarted)
        {
            await ErrorAsync(http, "invalid_request");
        }
        catch (Exception ex) when (!http.Response.HasStarted && !http.RequestAborted.IsCancellationRequested &&
            (OAuthStore.IsUnavailable(ex) || ex is HttpRequestException or CryptographicException or InvalidOperationException or GrantStoreException or System.Text.Json.JsonException))
        {
            Unavailable(http.Response);
        }
    }

    internal static void Unavailable(HttpResponse response)
    {
        response.Clear();
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.StatusCode = StatusCodes.Status503ServiceUnavailable;
    }

    private static async Task RedeemAsync(HttpContext http, RequestDelegate next)
    {
        // Serialize only competing uses of the same code, before OpenIddict reads the entry.
        // Lock a digest so neither database statements nor their parameters contain the code.
        // The token response handler commits before writing. Disposal rolls back on failure.
        var code = http.Request.Form["code"].ToString();
        var key = BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(code)));
        var db = http.RequestServices.GetRequiredService<OAuthStore>().Database;
        await using var transaction = await db.BeginTransactionAsync(http.RequestAborted);
        await db.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({key})", http.RequestAborted);
        await next(http);
    }

    private static object? Metadata(string path, PortalDefinition portal)
    {
        var issuer = portal.Origin.AbsoluteUri;
        var scopes = new[] { OAuthProxy.Scope };
        return path switch
        {
            "/.well-known/oauth-protected-resource" or "/.well-known/oauth-protected-resource/mcp" => new
            {
                resource = portal.Resource.AbsoluteUri,
                authorization_servers = new[] { issuer },
                scopes_supported = scopes,
                bearer_methods_supported = new[] { "header" }
            },
            "/.well-known/oauth-authorization-server" => new
            {
                issuer,
                authorization_endpoint = issuer + "authorize",
                token_endpoint = issuer + "token",
                revocation_endpoint = issuer + "revoke",
                response_types_supported = new[] { "code" },
                grant_types_supported = new[] { "authorization_code" },
                scopes_supported = scopes,
                token_endpoint_auth_methods_supported = new[] { "none" },
                revocation_endpoint_auth_methods_supported = new[] { "none" },
                code_challenge_methods_supported = new[] { "S256" },
                authorization_response_iss_parameter_supported = true,
                client_id_metadata_document_supported = portal.OAuth!.Clients.Values.Any(c => c.UsesMetadata)
            },
            _ => null
        };
    }

    private static async Task<IFormCollection?> FormAsync(HttpContext http)
    {
        var request = http.Request;
        if (HttpMethods.IsPost(request.Method) && !request.QueryString.HasValue &&
            request.ContentType?.Split(';')[0].Trim() == "application/x-www-form-urlencoded")
        {
            var form = await request.ReadFormAsync(new FormOptions
            {
                KeyLengthLimit = 64,
                ValueCountLimit = 16,
                ValueLengthLimit = 4096
            }, http.RequestAborted);
            return form.Any(pair => pair.Value.Count != 1) ? null : form;
        }
        return null;
    }

    private static async Task<bool> ValidRequestAsync(HttpContext http, PortalDefinition portal)
    {
        var request = http.Request;
        var config = portal.OAuth!;
        if (await FormAsync(http) is { } form)
        {
            if (request.Path.Value == "/finish")
            {
                if (!await ResumeAsync(http, portal, form))
                    return false;
            }
            else
            {
                if (!config.Clients.TryGetValue(form["client_id"].ToString(), out var client))
                    return false;
                return request.Path.Value switch
                {
                    "/token" => form.Count == 6 && form["grant_type"] == "authorization_code" &&
                        form["resource"] == portal.Resource.AbsoluteUri && form.ContainsKey("code") &&
                        form["code_verifier"] is [string verifier] && verifier.Length is >= 43 and <= 128 &&
                        verifier.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~') &&
                        await RedirectAsync(http, client, form["redirect_uri"].ToString()),
                    "/revoke" => form.ContainsKey("token") &&
                        form.Keys.All(key => key is "client_id" or "token" or "token_type_hint"),
                    _ => false
                };
            }
        }

        var query = request.Query;
        return request.Path.Value == "/authorize" && HttpMethods.IsGet(request.Method) &&
            query.Count == AuthorizationFields.Length &&
            query.All(p => AuthorizationFields.Contains(p.Key) && p.Value is [string value] &&
                !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl)) &&
            query["resource"] == portal.Resource.AbsoluteUri && query["scope"] == OAuthProxy.Scope &&
            query["response_type"] == "code" && query["code_challenge_method"] == "S256" &&
            query["code_challenge"] is [string challenge] && challenge.Length == 43 &&
            challenge.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
            config.Clients.TryGetValue(query["client_id"].ToString(), out var registration) &&
            await RedirectAsync(http, registration, query["redirect_uri"].ToString());
    }

    private static Task<bool> RedirectAsync(HttpContext http, InteractiveAuthorization.Client client, string redirect) =>
        http.RequestServices.GetRequiredService<ClientMetadata>().AllowsAsync(client, redirect, http.RequestAborted);

    private static async Task<bool> ResumeAsync(HttpContext http, PortalDefinition portal, IFormCollection form)
    {
        if (form.Count != 2 || form["action"] is not ["finish" or "cancel"])
            return false;
        var pending = await http.RequestServices.GetRequiredService<InteractionStore>()
            .TakeFormAsync(http, portal, "wizard", form);
        if (pending?.Caller is null || BackendWizard.Enabled(portal) &&
            !http.RequestServices.GetRequiredService<BackendWizard>().Matches(http, portal, pending.Caller))
            return false;
        InteractionStore.ClearForm(http, "wizard", form);
        http.Features.Set(pending);
        // Re-run the entire authorization request through OpenIddict with server-held parameters.
        http.Request.Path = "/authorize";
        http.Request.Method = "GET";
        http.Request.QueryString = new QueryString(pending.Query);
        return true;
    }

    private static async Task CompleteAsync(HttpContext http, RequestDelegate next)
    {
        var type = http.GetOpenIddictServerEndpointType();
        if (type is not (OpenIddictServerEndpointType.Authorization or OpenIddictServerEndpointType.Token))
        {
            await next(http);
            return;
        }

        var request = http.GetOpenIddictServerRequest()!;
        var portal = http.Features.GetRequiredFeature<PortalDefinition>();
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        if (type == OpenIddictServerEndpointType.Authorization)
        {
            if (http.Features.Get<InteractionStore.Pending>() is not { } pending)
            {
                await http.RequestServices.GetRequiredService<ProviderHandoff>().StartEntraAsync(http, portal, request.ClientId!);
                return;
            }
            var owner = pending.Caller!;
            if (http.Request.Form["action"] != "finish" || pending.Deadline <= now ||
                owner.OAuthClientId != request.ClientId || !PortalSession.Matches(owner, portal, now) ||
                !PortalAccess.Evaluate(portal, owner).Allowed)
            {
                await http.ForbidAsync(Server);
                return;
            }
            // Client metadata can take seconds to revalidate. Serialize final issuance with
            // logout only after that network work, then commit before returning the code.
            var store = http.RequestServices.GetRequiredService<OAuthStore>();
            await using var tx = await store.Database.BeginTransactionAsync(http.RequestAborted);
            var session = PortalSession.Create(owner, portal, http.RequestServices.GetRequiredService<IMappingRevisions>());
            http.Features.Set(new Issuance(session.GetClaim(OpenIddictConstants.Claims.Subject)!));
            await http.SignInAsync(Server, session);
            return;
        }

        var result = await http.AuthenticateAsync(Server);
        var storeForCode = http.RequestServices.GetRequiredService<OAuthStore>();
        if (result.Principal is not { } principal ||
            PortalSession.Read(principal, portal, now, http.RequestServices.GetRequiredService<IMappingRevisions>(), access: false) is not { } caller ||
            caller.OAuthClientId != request.ClientId || !PortalAccess.Evaluate(portal, caller).Allowed ||
            principal.GetExpirationDate() is not { } expires ||
            !await storeForCode.GuardAuthorizationAsync(principal.GetAuthorizationId()!, http.RequestAborted))
        {
            await storeForCode.Database.CurrentTransaction!.RollbackAsync(http.RequestAborted);
            await ErrorAsync(http, "invalid_grant");
            return;
        }

        // Expiry can also win during the token insert. Recheck before publication.
        now = await http.RequestServices.GetRequiredService<InteractionStore>().AuthorityTimeAsync(http.RequestAborted);
        var deadline = expires < caller.ExpiresAt ? expires : caller.ExpiresAt;
        if (deadline <= now || caller.ExpiresAt - now <= TimeSpan.FromSeconds(1))
        {
            await storeForCode.Database.CurrentTransaction!.RollbackAsync(http.RequestAborted);
            await ErrorAsync(http, "invalid_grant");
            return;
        }
        http.Features.Set(new Redemption(deadline));
        principal.SetAccessTokenLifetime(caller.ExpiresAt - now - TimeSpan.FromSeconds(1));
        await http.SignInAsync(Server, principal);
    }

    internal sealed record Issuance(string Subject);

    internal sealed record Redemption(DateTimeOffset Deadline);

    internal static Task ErrorAsync(HttpContext http, string error)
    {
        http.Response.StatusCode = 400;
        return http.Response.WriteAsJsonAsync(new { error }, http.RequestAborted);
    }
}
