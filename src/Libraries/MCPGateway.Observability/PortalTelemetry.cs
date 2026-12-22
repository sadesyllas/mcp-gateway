using System.Diagnostics;
using System.Diagnostics.Metrics;
using MCPGateway.Configuration;
using MCPGateway.Core;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog.Core;

namespace MCPGateway.Observability;

/// <summary>Per-host telemetry. Subscribe only to this portal's own instruments, never framework
/// HTTP, SQL or MCP sources that can attach headers, paths, credentials or payloads.</summary>
public sealed class PortalTelemetry : IDisposable
{
    private static readonly AsyncLocal<Scope?> Current = new();
    private readonly Meter meter = new(Product.Name);
    private readonly ActivitySource source = new(Product.Name);
    private readonly Logger log;
    private readonly TracerProvider? traces;
    private readonly MeterProvider? metrics;
    private readonly Histogram<double> duration;
    private readonly Histogram<long> cleanupBatch;
    private readonly Gauge<long> cleanupBacklog;
    private readonly Gauge<double> cleanupLag;
    private readonly Counter<long> operations;
    private readonly UpDownCounter<long> active;

    /// <summary>A missing or malformed OTLP base address leaves only local console logging enabled.</summary>
    public PortalTelemetry(string? endpoint)
    {
        // The SDK's disable switch also applies to the separate Serilog OTLP path.
        var disabled = bool.TryParse(Environment.GetEnvironmentVariable("OTEL_SDK_DISABLED"), out var value) && value;
        var dropped = meter.CreateCounter<long>("portal.telemetry.dropped");
        duration = meter.CreateHistogram<double>("portal.operation.duration", "s");
        cleanupBatch = meter.CreateHistogram<long>("portal.grants.removed");
        cleanupBacklog = meter.CreateGauge<long>("portal.grants.backlog");
        cleanupLag = meter.CreateGauge<double>("portal.cleanup.lag", "s");
        operations = meter.CreateCounter<long>("portal.operations");
        active = meter.CreateUpDownCounter<long>("portal.active");
        string status;
        try
        {
            var collector = new Collector(dropped, disabled ? null : endpoint);
            if (!disabled)
            {
                var resource = ResourceBuilder.CreateEmpty().AddService(Product.Name, autoGenerateServiceInstanceId: false);
                var tracing = Sdk.CreateTracerProviderBuilder().SetResourceBuilder(resource)
                    .AddSource(source.Name).SetSampler(new AlwaysOnSampler());
                var metering = Sdk.CreateMeterProviderBuilder().SetResourceBuilder(resource)
                    .AddMeter(meter.Name).AddView(i => i.Meter == meter ? null : MetricStreamConfiguration.Drop);
                collector.Configure(source, tracing, metering);
                traces = tracing.Build();
                metrics = metering.Build();
            }
            log = collector.CreateLogger();
            status = collector.Status;
        }
        catch (Exception)
        {
            // OTLP constructors also parse ambient settings. Keep configuration values
            // and exception text out of diagnostics and release any partial pipeline.
            traces?.Dispose();
            metrics?.Dispose();
            traces = null;
            metrics = null;
            log = new Collector(dropped, null).CreateLogger();
            status = "invalid";
        }
        log.Information("MCPGateway OTLP export {status}", status);
    }

    /// <summary>Start one inbound request, accepting only well-formed W3C IDs, without baggage or tracestate.</summary>
    public Scope Request(string? traceparent)
    {
        ActivityContext.TryParse(traceparent, null, isRemote: true, out var remote);
        return new Scope(this, Operation.Http, ActivityKind.Server, remote, null);
    }

    /// <summary>Measure a nested operation, if in a portal request. Optional elapsed time is for
    /// adapters reporting a completed dependency operation.</summary>
    public static Scope? Begin(Operation operation, TimeSpan? elapsed = null, BackendDefinition? backend = null)
    {
        if (Current.Value is not { } parent)
            return null;
        var kind = operation is Operation.BackendOAuth or Operation.Entra or Operation.ClientMetadata or Operation.Store or Operation.Grants or Operation.BackendDiscovery or Operation.BackendCall
            or Operation.BeforeHook or Operation.AfterHook
            ? ActivityKind.Client : ActivityKind.Internal;
        return new Scope(parent.Owner, operation, kind, parent.Span.Context, elapsed) { Backend = backend?.Id };
    }

    /// <summary>Start a background retention pass outside a portal request.</summary>
    public Scope Cleanup(bool oauth) => new(this, oauth ? Operation.OAuthCleanup : Operation.GrantCleanup, ActivityKind.Internal, default, null);

    /// <summary>Report rows deleted and whether any expired rows remain, without scanning the full backlog.</summary>
    public void CleanupResult(string table, int removed, double? seconds)
    {
        KeyValuePair<string, object?> kind = new("table", table);
        cleanupBatch.Record(removed, kind);
        cleanupBacklog.Record(seconds.HasValue ? 1 : 0, kind);
        cleanupLag.Record(seconds ?? 0, kind);
    }

    /// <summary>Use the JSON-RPC envelope to distinguish errors delivered with an HTTP 200.</summary>
    public static void ProtocolResponse(bool succeeded)
    {
        if (Current.Value is { Operation: Operation.Discovery or Operation.List or Operation.Call } request)
            request.Complete(succeeded ? Outcome.Success : Outcome.Rejected);
    }

    /// <summary>Time an outbound request without reading the URL, headers or message body.</summary>
    public static async Task<HttpResponseMessage> SendAsync(Operation dependency, Func<Task<HttpResponseMessage>> send)
    {
        using var scope = Begin(dependency);
        try
        {
            var response = await send();
            scope?.Complete((int)response.StatusCode);
            return response;
        }
        catch (OperationCanceledException)
        {
            scope?.Complete(Outcome.Timeout);
            throw;
        }
        catch (HttpRequestException)
        {
            scope?.Complete(Outcome.Unavailable);
            throw;
        }
    }

    /// <summary>Audit an operation when it completes. Without an explicit outcome, record failure.</summary>
    public sealed class Scope : IDisposable
    {
        private readonly Scope? previous = Current.Value;
        internal Operation Operation { get; }
        internal string? Backend { get; init; }
        private string portal;
        private Outcome outcome = Outcome.Error;
        internal PortalTelemetry Owner { get; }
        internal Activity Span { get; }

        internal Scope(PortalTelemetry owner, Operation operation, ActivityKind kind, ActivityContext parent, TimeSpan? elapsed)
        {
            Owner = owner;
            Operation = operation;
            portal = previous?.portal ?? "unknown";
            // Keep the exported span private. Frameworks may mutate Activity.Current with
            // caller data, links, exception messages and events, even after a handler returns.
            var ambient = Activity.Current;
            Activity.Current = null;
            try
            {
                var start = elapsed.HasValue ? DateTimeOffset.UtcNow - elapsed.Value : default;
                Span = owner.source.StartActivity(operation.ToString(), kind, parent, startTime: start)
                    ?? LocalSpan(operation, parent, start);
            }
            finally
            {
                Activity.Current = ambient;
            }
            Current.Value = this;
            owner.active.Add(1, new KeyValuePair<string, object?>("operation", operation.ToString()));
        }

        // ActivitySource returns null when there is no listener. Keep local audit IDs and
        // durations available independently of OpenTelemetry providers and sampling.
        private static Activity LocalSpan(Operation operation, ActivityContext parent, DateTimeOffset start)
        {
            var span = new Activity(operation.ToString()).SetIdFormat(ActivityIdFormat.W3C);
            if (parent != default)
                span.SetParentId(parent.TraceId, parent.SpanId, parent.TraceFlags);
            if (start != default)
                span.SetStartTime(start.UtcDateTime);
            return span.Start();
        }

        /// <summary>Use only the portal resolved from the validated configuration graph.</summary>
        public void Routed(PortalDefinition definition)
        {
            portal = definition.Id;
            if (previous is { Operation: Operation.Http })
                previous.portal = portal;
        }

        /// <summary>Record the final result before leaving the scope.</summary>
        public void Complete(Outcome result) => outcome = result;

        /// <summary>Map the final status to a fixed dimension without retaining request metadata.</summary>
        public void Complete(int status) => outcome = status switch
        {
            < 400 => Outcome.Success,
            401 => Outcome.Unauthorized,
            403 => Outcome.Forbidden,
            408 or 504 => Outcome.Timeout,
            429 => Outcome.RateLimited,
            503 => Outcome.Unavailable,
            >= 500 => Outcome.Error,
            _ => Outcome.Rejected
        };

        /// <inheritdoc/>
        public void Dispose()
        {
            Current.Value = previous;
            var name = Operation.ToString();
            var result = outcome.ToString();
            var tags = new TagList { { "portal", portal }, { "operation", name }, { "outcome", result } };
            if (Backend != null)
                tags.Add("backend", Backend);
            foreach (var tag in tags)
                Span.SetTag(tag.Key, tag.Value);
            if (outcome != Outcome.Success)
                Span.SetStatus(ActivityStatusCode.Error);
            var ambient = Activity.Current;
            try
            {
                Activity.Current = Span;
                if (Backend != null)
                    Owner.log.Information("{operation} {outcome} on {portal} for {backend}", name, result, portal, Backend);
                else
                    Owner.log.Information("{operation} {outcome} on {portal}", name, result, portal);
                Span.Stop();
            }
            finally
            {
                Activity.Current = ambient;
            }
            Owner.active.Add(-1, new KeyValuePair<string, object?>("operation", name));
            Owner.operations.Add(1, tags);
            Owner.duration.Record(Span.Duration.TotalSeconds, tags);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        log.Dispose();
        traces?.Dispose();
        metrics?.Dispose();
        source.Dispose();
        meter.Dispose();
    }
}
