using System.Net;
using System.Text.Json.Nodes;
using MCPGateway.Configuration;
using MCPGateway.Connections;
using Microsoft.Net.Http.Headers;

namespace MCPGateway.Backends;

// This outer handler belongs to one operation. The pooled inner handler never
// holds credential defaults, cookies, redirect state or a retry policy.
internal sealed class EndpointHandler(BackendDefinition backend, Dictionary<string, string> fields, HttpMessageHandler inner,
    CancellationToken deadline, BackendAccess? access, ToolHooks? hooks)
    : DelegatingHandler(inner)
{
    private bool failed;
    private long remaining = backend.Options.MaxBytes;
    private int dispatchPosts;
    internal Func<CancellationToken, Task>? Reauthorize { get; set; }
    private bool Dispatching => Reauthorize != null;
    internal ToolHooks? Hooks { get; } = hooks;
    internal bool Correlated { get; private set; }
    internal bool Forms { get; set; }
    internal JsonObject? Pending { get; private set; }
    internal long Remaining { get => remaining; set => remaining = value; }
    internal bool Reconnect { get; private set; }
    internal bool Refused { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (failed || request.RequestUri?.AbsoluteUri != backend.Endpoint.AbsoluteUri)
            throw new HttpRequestException("Untrusted backend request.");

        // The MCP client can automatically POST a continuation even when HTTP
        // retries are disabled. Once discovery is complete this session can
        // dispatch just one POST, including on versions without Mcp-Method.
        if (Dispatching && request.Method == HttpMethod.Post && Interlocked.Increment(ref dispatchPosts) > 1)
            throw new HttpRequestException("Unexpected backend dispatch.");

        foreach (var field in fields)
            if (request.Headers.Contains(field.Key) || !request.Headers.TryAddWithoutValidation(field.Key, field.Value))
                throw new HttpRequestException("Invalid backend header.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline);
        linked.Token.ThrowIfCancellationRequested();
        var exchange = request.Method == HttpMethod.Post
            ? await WireExchange.PrepareAsync(request, Dispatching, Forms, linked.Token) : null;
        async Task<Guid> AuthenticateAsync()
        {
            if (access == null)
                return default;
            // Suppress SDK handshake fallback on a failed credential check.
            failed = true;
            if (await access.BearerAsync(Reauthorize, linked.Token) is not { } bearer)
            {
                Reconnect = true;
                throw new HttpRequestException("Connection unavailable.");
            }
            request.Headers.Authorization = new("Bearer", bearer.Access);
            failed = false;
            return bearer.Version;
        }

        if (access != null && request.Headers.Contains("Authorization"))
        {
            failed = true;
            throw new HttpRequestException("Unexpected backend authorization.");
        }
        var version = await AuthenticateAsync();
        if (Dispatching && exchange != null && Hooks != null)
        {
            await Hooks.BeforeAsync(exchange, this, linked.Token);
            if (backend.Hooks!.Before != null)
            {
                // Approval, grant generation or the reference token can be
                // withdrawn by another replica while the hook is outstanding.
                await Reauthorize!(linked.Token);
                version = await AuthenticateAsync();
                linked.Token.ThrowIfCancellationRequested();
            }
        }
        var response = await base.SendAsync(request, linked.Token);
        try
        {
            if (!response.IsSuccessStatusCode)
            {
                Refused = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
                // The SDK may try the legacy handshake after a failed discovery
                // probe. A redirect or a refusal must terminate this operation.
                failed = Refused || (int)response.StatusCode is >= 300 and < 400;
                if (access != null && response.StatusCode == HttpStatusCode.Unauthorized &&
                    response.Headers.WwwAuthenticate.Any(h => h.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) &&
                        h.Parameter != null && NameValueHeaderValue.TryParseStrictList([h.Parameter], out var fields) &&
                        fields.Any(f => f.Name.Equals("error", StringComparison.OrdinalIgnoreCase) &&
                            f.GetUnescapedValue().Equals("invalid_token", StringComparison.Ordinal))))
                    Reconnect = await access.NeedsReconnectAsync(version, linked.Token);
            }
            var inspectError = Dispatching && backend.Hooks?.After != null;
            if (response.Content.Headers.ContentLength > remaining)
                throw new InvalidDataException();
            if ((response.IsSuccessStatusCode || inspectError) && exchange is { Notification: false })
            {
                using var stream = new LimitedStream(await response.Content.ReadAsStreamAsync(linked.Token), this);
                Pending = await exchange.ReceiveAsync(response, stream, inspectError, linked.Token);
                Correlated = Dispatching;
            }
            // The after hook may need a sanitized RPC error, but a failed
            // HTTP response must never reach the SDK as an accepted result.
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException("Backend request failed.", null, response.StatusCode);
            return response;
        }
        catch
        {
            if (response.IsSuccessStatusCode)
                failed = true;
            response.Dispose();
            throw;
        }
    }

    // Count actual bytes across pages, including chunked JSON and SSE streams.
    private sealed class LimitedStream(Stream source, EndpointHandler owner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Account(int count) =>
            Interlocked.Add(ref owner.remaining, -count) >= 0 ? count : throw new InvalidDataException();

        public override int Read(byte[] buffer, int offset, int count) => Account(source.Read(buffer, offset, count));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => Account(await source.ReadAsync(buffer, cancellationToken));

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                source.Dispose();
            base.Dispose(disposing);
        }
    }
}
