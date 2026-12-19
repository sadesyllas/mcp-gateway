using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using MCPKoskino.Configuration;
using MCPKoskino.Connections;
using MCPKoskino.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Polly;

namespace MCPKoskino.Backends;

/// <summary>Open a fresh Streamable HTTP session for one authorized portal operation.</summary>
public sealed class BackendClient(IHttpMessageHandlerFactory handlers, TimeProvider time, IGrantStore? grants = null,
    BackendOAuth? oauth = null)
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
    public async Task<Session?> SelectAsync(PortalDefinition portal, CallerContext caller, BackendDefinition backend,
        IHeaderDictionary incoming, CancellationToken deadline)
    {
        if (backend.Auth is BackendAuthentication.OAuth)
        {
            var access = await BackendAccess.SelectAsync(grants, oauth, portal, backend, caller, time, deadline);
            return access == null ? null : new Session(backend, [], handlers.CreateHandler(Name(backend)), deadline, access);
        }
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
        private readonly Guid? generation;
        private readonly EndpointHandler handler;
        private readonly HttpClient http;
        private readonly HttpClientTransport transport;

        internal Session(BackendDefinition backend, Dictionary<string, string> fields, HttpMessageHandler inner,
            CancellationToken deadline, BackendAccess? access = null)
        {
            headers = fields;
            generation = access?.Generation;
            handler = new EndpointHandler(backend, fields, inner, deadline, access);
            http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            transport = new HttpClientTransport(new()
            {
                Endpoint = backend.Endpoint,
                TransportMode = HttpTransportMode.StreamableHttp,
                EnableStandaloneGetStream = false,
                MaxReconnectionAttempts = 0
            }, http);
        }

        /// <summary>Bind paging and continuations to the selected fields using a protected per-operation key.
        /// Never log this value or persist it outside protected state.</summary>
        public byte[] CredentialBinding(byte[] key)
        {
            var bytes = generation.HasValue ? generation.Value.ToByteArray() : JsonSerializer.SerializeToUtf8Bytes(headers);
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

        /// <summary>The selected managed credential was lost or explicitly invalidated.</summary>
        public bool Reconnect => handler.Reconnect;

        /// <summary>Negotiate the newest mutually supported MCP revision without a background stream.</summary>
        public Task<McpClient> ConnectAsync(CancellationToken ct) =>
            McpClient.CreateAsync(transport, cancellationToken: ct);

        /// <summary>Carry the unspent backend response budget across sessions before connecting.</summary>
        public long RemainingBytes
        {
            get => handler.Remaining;
            set => handler.Remaining = value;
        }

        /// <summary>Dispatch exactly one tool POST. Only the gateway may authorize a subsequent exchange.</summary>
        public async Task<(CallToolResult? Final, JsonObject? Pending)> CallOnceAsync(
            McpClient client, CallToolRequestParams call, bool forms, Func<CancellationToken, Task> reauthorize,
            CancellationToken ct)
        {
            var modern = client.NegotiatedProtocolVersion == "2026-07-28";
            if (!modern && (call.RequestState != null || call.InputResponses != null))
                throw new InvalidDataException();
            handler.Forms = forms && modern;
            handler.Reauthorize = reauthorize;
            var value = await client.CallToolAsync(call, ct);
            if (handler.Pending == null)
                return (value, null);
            if (!modern)
                throw new InvalidDataException();
            return (null, handler.Pending);
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            http.Dispose();
            await transport.DisposeAsync();
        }
    }
}
