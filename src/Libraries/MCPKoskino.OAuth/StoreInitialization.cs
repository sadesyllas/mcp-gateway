using MCPKoskino.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace MCPKoskino.OAuth;

// Migrate before serving traffic. Serialize seeding across replicas. OpenIddict stores one row per
// client ID, while every request additionally checks the registration for the selected portal.
internal sealed class StoreInitialization(IServiceScopeFactory services, PortalConfiguration graph, OAuthCredentials credentials) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<OAuthStore>();
            await using (var migration = new OAuthStore(new DbContextOptionsBuilder<OAuthStore>()
                .UseNpgsql(credentials.ConnectionString).Options))
                await migration.Database.MigrateAsync(cancellationToken);
            await using var transaction = await store.Database.BeginTransactionAsync(cancellationToken);
            await store.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(112443)", cancellationToken);
            var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            var clients = graph.Portals.Values.DistinctBy(p => p.Id).Where(p => p.OAuth is not null)
                .SelectMany(p => p.OAuth!.Clients.Values).GroupBy(c => c.Id);
            foreach (var group in clients)
            {
                var descriptor = new OpenIddictApplicationDescriptor
                {
                    ClientId = group.Key,
                    ApplicationType = ApplicationTypes.Native,
                    ClientType = ClientTypes.Public,
                    Permissions =
                    {
                        Permissions.Endpoints.Authorization, Permissions.Endpoints.Token, Permissions.Endpoints.Revocation,
                        Permissions.GrantTypes.AuthorizationCode, Permissions.ResponseTypes.Code,
                        Permissions.Prefixes.Scope + OAuthProxy.Scope
                    }
                };
                foreach (var redirect in group.SelectMany(c => c.Redirects))
                    descriptor.RedirectUris.Add(new Uri(redirect));

                if (await manager.FindByClientIdAsync(group.Key, cancellationToken) is { } existing)
                    await manager.UpdateAsync(existing, descriptor, cancellationToken);
                else
                    await manager.CreateAsync(descriptor, cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new InvalidOperationException("OAuth store setup failed.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
