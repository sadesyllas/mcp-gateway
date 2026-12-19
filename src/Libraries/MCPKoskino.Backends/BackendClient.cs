using System.Security.Cryptography;
using System.Text.Json;
using MCPKoskino.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Polly;

namespace MCPKoskino.Backends;

/// <summary>Open a fresh Streamable HTTP session for one authorized portal operation.</summary>
public sealed class BackendClient(IHttpMessageHandlerFactory handlers)
{
    private static string Name(BackendDefinition backend) => $"Backend:{backend.Id}";

    /// <summary>Pool only stateless handlers. Separate endpoints and circuit breakers by validated backend ID.</summary>
    public static void Register(IServiceCollection services, PortalConfiguration graph)
    {
        services.AddSingleton<BackendClient>();
        foreach (var backend in graph.Portals.Values.SelectMany(p => p.Backends).DistinctBy(b => b.Id))
        {
            services.AddHttpClient(Name(backend)).RemoveAllLoggers()
                .ConfigurePrimaryHttpMessageHandler(() => GuardedTransport.Create(backend.AllowPrivate))
                .AddResilienceHandler("backend", pipeline => pipeline.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions()));
        }
    }

    /// <summary>Returns null for unavailable credentials. Never uses portal authentication as a fallback.</summary>
    public Session? Select(BackendDefinition backend, IHeaderDictionary incoming, CancellationToken deadline)
    {
        if (backend.Auth is not BackendAuthentication.Headers auth)
            return null;

        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in auth.Fixed)
            fields.Add(header.Name, header.Value.Reveal());
        foreach (var mapping in auth.Mappings)
        {
            if (!incoming.TryGetValue(mapping.From, out var values))
            {
                if (mapping.Required)
                    return null;
                continue;
            }

            // Reject comma folding by intermediaries as well as duplicate wire lines.
            if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]) || values[0]!.Contains(',') ||
                !BackendAuthentication.IsHeaderValue(mapping.Prefix + values[0]) ||
                incoming.GetCommaSeparatedValues("Connection").Contains(mapping.From, StringComparer.OrdinalIgnoreCase))
                return null;
            fields.Add(mapping.To, mapping.Prefix + values[0]);
        }

        return new Session(backend, fields, handlers.CreateHandler(Name(backend)), deadline);
    }

    /// <summary>Contains credentials for one operation. Dispose at the end of that request.</summary>
    public sealed class Session : IAsyncDisposable
    {
        private readonly Dictionary<string, string> headers;
        private readonly EndpointHandler handler;
        private readonly HttpClient http;
        private readonly HttpClientTransport transport;

        internal Session(BackendDefinition backend, Dictionary<string, string> fields, HttpMessageHandler inner, CancellationToken deadline)
        {
            headers = fields;
            handler = new EndpointHandler(backend, fields, inner, deadline);
            http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            transport = new HttpClientTransport(new()
            {
                Endpoint = backend.Endpoint,
                TransportMode = HttpTransportMode.StreamableHttp,
                EnableStandaloneGetStream = false,
                MaxReconnectionAttempts = 0
            }, http);
        }

        /// <summary>Bind paging to the exact selected fields using a protected per-list key.
        /// Never log this value or persist it outside the protected catalog binding.</summary>
        public byte[] CredentialBinding(byte[] key)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(headers);
            try
            {
                return HMACSHA256.HashData(key, bytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }

        /// <summary>True on an HTTP authentication or authorization refusal at the target.</summary>
        public bool Refused => handler.Refused;

        /// <summary>Negotiate the newest mutually supported MCP revision without a background stream.</summary>
        public Task<McpClient> ConnectAsync(CancellationToken ct) =>
            McpClient.CreateAsync(transport, cancellationToken: ct);

        /// <summary>Finish discovery and allow a single POST. Null indicates an unsupported continuation.</summary>
        public async Task<CallToolResult?> CallOnceAsync(McpClient client, CallToolRequestParams call, CancellationToken ct)
        {
            handler.Dispatching = true;
            try
            {
                return await client.CallToolAsync(call, ct);
            }
            catch (Exception) when (handler.ContinuationBlocked && !ct.IsCancellationRequested)
            {
                return null;
            }
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            http.Dispose();
            await transport.DisposeAsync();
        }
    }
}
