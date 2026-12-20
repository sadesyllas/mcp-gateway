using System.Threading.RateLimiting;
using MCPGateway.Observability;
using MCPGateway.Configuration;
using MCPGateway.Core;
using MCPGateway.Identity;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Features;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace MCPGateway.OAuth;

/// <summary>Installs the interactive server only for explicitly configured portals.</summary>
public static class OAuthProxy
{
    // Consume structured timings only. Never format SQL, provider errors or connection details.
    private static void ObserveStore(EventData data)
    {
        var elapsed = data switch
        {
            CommandEndEventData command => command.Duration,
            ConnectionErrorEventData connection => connection.Duration,
            _ => TimeSpan.Zero
        };
        using var store = PortalTelemetry.Begin(Operation.Store, elapsed);
        store?.Complete(data.EventId == RelationalEventId.CommandExecuted ? Outcome.Success :
            data.EventId == RelationalEventId.CommandCanceled ? Outcome.Cancelled : Outcome.Unavailable);
    }

    /// <summary>Probe the writable OAuth database only when interactive authentication is configured.</summary>
    public static async Task<bool> ReadyAsync(IServiceProvider services, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<OAuthStore>() is not { } store)
            return true;
        try
        {
            await store.Database.ExecuteSqlRawAsync("""
                SELECT 1 FROM "OpenIddictTokens", "OpenIddictAuthorizations", "Interactions",
                    "OpenIddictApplications", "DataProtectionKeys" WHERE false FOR UPDATE
                """, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    internal const string Scope = DirectEntra.PortalScope;
    internal static readonly TimeSpan InteractionLifetime = TimeSpan.FromMinutes(10);

    /// <summary>Registers independent bearer schemes. Never retry under a second scheme after failure.</summary>
    public static void AddPortalAuthentication(this IServiceCollection services, PortalConfiguration graph,
        OAuthCredentials? credentials)
    {
        services.AddDirectEntra(graph, ReferenceBearer.Select);
        if (credentials is null)
            return;
        var portals = graph.Portals.Values.DistinctBy(p => p.Id).Where(p => p.OAuth is not null).ToArray();
        services.AddScoped<InteractionStore>();
        services.AddScoped<ProviderHandoff>();
        services.AddScoped<DirectRequests>();
        services.AddKeyedSingleton(typeof(ConnectionRequests), (_, _) =>
            new ConcurrencyLimiter(new() { PermitLimit = 16, QueueLimit = 0 }));
        services.AddScoped<ConnectionsPage>();
        if (portals.Any(BackendWizard.Enabled))
        {
            services.AddScoped<BackendWizard>();
            Backends.BackendOAuth.Register(services);
        }
        services.AddScoped<ClientMetadata>();
        services.AddHttpClient(nameof(ClientMetadata), client =>
        {
            client.MaxResponseContentBufferSize = 32768;
            client.Timeout = TimeSpan.FromSeconds(5);
        }).ConfigurePrimaryHttpMessageHandler(() => GuardedTransport.Create());
        var browser = services.AddAuthentication().AddCookie("Browser");
        foreach (var portal in portals)
            EntraSignIn.Configure(browser, portal);
        services.AddSingleton(credentials);
        AddProtectedStore(services, credentials);
        services.AddHostedService<StoreInitialization>();
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, ReferenceBearer>(nameof(ReferenceBearer), null);
        services.AddOpenIddict()
            .AddCore(options =>
            {
                options.UseEntityFrameworkCore().UseDbContext<OAuthStore>();
                options.DisableEntityCaching();
            })
            .AddServer(options =>
            {
                foreach (var cert in credentials.Signing)
                    options.AddSigningCertificate(cert);
                foreach (var cert in credentials.Encryption)
                    options.AddEncryptionCertificate(cert);
                options.SetAuthorizationEndpointUris("/authorize")
                    .SetTokenEndpointUris("/token")
                    .SetRevocationEndpointUris("/revoke")
                    .SetConfigurationEndpointUris(Array.Empty<string>())
                    .SetJsonWebKeySetEndpointUris(Array.Empty<string>());
                options.AllowAuthorizationCodeFlow().RequireProofKeyForCodeExchange()
                    .SetAuthorizationCodeLifetime(TimeSpan.FromMinutes(1)).UseReferenceAccessTokens();
                options.RegisterScopes(Scope);
                options.RegisterResources(portals.Select(p => p.Resource).ToArray());
                // The exact portal/client/resource tuple is required before OpenIddict processing.
                options.IgnoreResourcePermissions();
                options.AddEventHandler<OpenIddictServerEvents.ApplyAuthorizationResponseContext>(builder => builder
                    .SetOrder(int.MinValue)
                    .UseInlineHandler(async context =>
                    {
                        var http = context.Transaction.GetHttpRequest()!.HttpContext;
                        var db = http.RequestServices.GetRequiredService<OAuthStore>().Database;
                        if (db.CurrentTransaction is not { } tx)
                            return;
                        var pending = http.Features.GetRequiredFeature<InteractionStore.Pending>();
                        var portal = http.Features.GetRequiredFeature<PortalDefinition>();
                        // OpenIddict has staged the code. Fence logout only at publication,
                        // after any waits on the authorization and token tables.
                        if (context.Response.Code == null || !await http.RequestServices.GetRequiredService<InteractionStore>()
                            .CurrentAsync(portal, pending, http.RequestAborted))
                        {
                            await tx.RollbackAsync(http.RequestAborted);
                            context.HandleRequest();
                            await ConnectionsPage.RestartAsync(http);
                            return;
                        }
                        await tx.CommitAsync(http.RequestAborted);
                        http.RequestServices.GetRequiredService<ConnectionsPage>().Remember(http, portal,
                            pending.Caller!, http.Features.GetRequiredFeature<OAuthEndpoints.Issuance>().Subject);
                    }));
                options.AddEventHandler<OpenIddictServerEvents.ApplyTokenResponseContext>(builder => builder
                    .SetOrder(int.MinValue)
                    .UseInlineHandler(async context =>
                    {
                        // Commit both successful exchanges and OpenIddict's replay revocations.
                        var http = context.Transaction.GetHttpRequest()!.HttpContext;
                        var db = http.RequestServices.GetRequiredService<OAuthStore>().Database;
                        if (http.Features.Get<OAuthEndpoints.Redemption>() is { } redemption &&
                            redemption.Deadline <= await http.RequestServices.GetRequiredService<InteractionStore>()
                                .AuthorityTimeAsync(http.RequestAborted))
                        {
                            await db.CurrentTransaction!.RollbackAsync(http.RequestAborted);
                            context.HandleRequest();
                            await OAuthEndpoints.ErrorAsync(http, "invalid_grant");
                            return;
                        }
                        await db.CurrentTransaction!.CommitAsync(http.RequestAborted);
                    }));
                options.AddEventHandler<OpenIddictServerEvents.ValidateRevocationRequestContext>(builder => builder
                    .SetOrder(OpenIddictServerHandlers.Revocation.ValidateAuthorizedParty.Descriptor.Order + 1)
                    .UseInlineHandler(context =>
                    {
                        var http = context.Transaction.GetHttpRequest()!.HttpContext;
                        var portal = http.Features.GetRequiredFeature<PortalDefinition>();
                        if (context.GenericTokenPrincipal is not { } principal ||
                            !principal.HasAudience(portal.Resource.AbsoluteUri) ||
                            !principal.HasPresenter(context.Request.ClientId!))
                            context.Reject(OpenIddictConstants.Errors.InvalidToken);
                        return ValueTask.CompletedTask;
                    }));
                options.UseAspNetCore().EnableAuthorizationEndpointPassthrough().EnableTokenEndpointPassthrough();
            })
            .AddValidation(options =>
            {
                options.UseLocalServer();
                options.EnableAuthorizationEntryValidation().EnableTokenEntryValidation();
                options.UseAspNetCore().DisableAccessTokenExtractionFromBodyForm().DisableAccessTokenExtractionFromQueryString();
            });
    }

    internal static IDataProtectionBuilder AddProtectedStore(IServiceCollection services, OAuthCredentials credentials)
    {
        services.AddDbContext<OAuthStore>((provider, options) => options.UseNpgsql(credentials.RuntimeConnection)
            .AddInterceptors(provider.GetServices<DbConnectionInterceptor>())
            .LogTo((id, _) => id == RelationalEventId.CommandExecuted || id == RelationalEventId.CommandError ||
                id == RelationalEventId.CommandCanceled || id == RelationalEventId.ConnectionError, ObserveStore));
        // M11d key-ring discriminator. Changing it invalidates existing protected records.
        return services.AddDataProtection().SetApplicationName("MCPKoskino")
            .PersistKeysToDbContext<OAuthStore>().ProtectKeysWithCertificate(credentials.Encryption[0])
            .UnprotectKeysWithAnyCertificate(credentials.Encryption);
    }
}
