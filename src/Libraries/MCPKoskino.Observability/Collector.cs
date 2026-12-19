using System.Diagnostics;
using System.Diagnostics.Metrics;
using MCPKoskino.Core;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Json;
using Serilog.Sinks.OpenTelemetry;

namespace MCPKoskino.Observability;

internal sealed class Collector(Counter<long> dropped, string? address)
{
    private readonly Uri? root = Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && uri is { Query: "", Fragment: "", UserInfo: "" }
        ? new Uri(uri.AbsoluteUri.TrimEnd('/') + "/") : null;

    internal string Status => root is not null ? "enabled" :
        string.IsNullOrEmpty(address) ? "disabled" : "invalid";

    private void Drop(string signal, long count) => dropped.Add(count, new KeyValuePair<string, object?>("signal", signal));

    internal Logger CreateLogger()
    {
        var logs = new LoggerConfiguration();
        if (root is not null)
        {
            // AuditTo propagates failures to the queue worker for accounting. It runs only there.
            var otlp = new LoggerConfiguration().AuditTo.OpenTelemetry(options =>
            {
                options.Protocol = OtlpProtocol.HttpProtobuf;
                options.LogsEndpoint = new Uri(root, "v1/logs").AbsoluteUri;
                options.HttpMessageHandler = new LogTransport();
                options.ResourceAttributes = new Dictionary<string, object> { ["service.name"] = Product.Name };
                options.IncludedData = IncludedData.TraceIdField | IncludedData.SpanIdField;
            }).CreateLogger();
            logs.WriteTo.Sink(new QueuedSink(otlp, n => Drop("logs", n)));
        }
        var console = new LoggerConfiguration().WriteTo.Console(new JsonFormatter()).CreateLogger();
        return logs.WriteTo.Sink(new QueuedSink(console, n => Drop("console", n))).CreateLogger();
    }

    private sealed class QueuedSink(Logger target, Action<int> lost) : ILogEventSink, IDisposable
    {
        private readonly ExportQueue<LogEvent> queue = new((batch, _) => target.Write(batch[0]), 1, lost);
        public void Emit(LogEvent logEvent) => queue.Write(logEvent);
        public void Dispose()
        {
            queue.Dispose();
            target.Dispose();
        }
    }

    private static SocketsHttpHandler Transport() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ActivityHeadersPropagator = null
    };

    private sealed class LogTransport() : DelegatingHandler(Transport())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            using var response = await base.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();
            // The sink needs only an acknowledgement. Do not retain or log collector error bodies.
            return new HttpResponseMessage(response.StatusCode);
        }
    }

    private OtlpExporterOptions Options(string signal) => new()
    {
        Protocol = OtlpExportProtocol.HttpProtobuf,
        Endpoint = new Uri(root!, "v1/" + signal),
        TimeoutMilliseconds = 1000,
        HttpClientFactory = () => new HttpClient(Transport()) { Timeout = TimeSpan.FromSeconds(1) }
    };

    internal void Configure(ActivitySource source, OpenTelemetry.Trace.TracerProviderBuilder traces, MeterProviderBuilder metrics)
    {
        if (root is null)
            return;
        // Defer creating workers until their provider builds and can own their lifetime.
        traces.AddProcessor(_ => new TraceProcessor(source, new OtlpTraceExporter(Options("traces")), n => Drop("traces", n)));
        metrics.AddReader(_ => new PeriodicExportingMetricReader(new MetricsExporter(Options("metrics"),
            n => Drop("metrics", n)), exportIntervalMilliseconds: 5000, exportTimeoutMilliseconds: 1500));
    }

    private sealed class TraceProcessor(ActivitySource source, OtlpTraceExporter exporter, Action<int> lost)
        : BaseExportProcessor<Activity>(exporter)
    {
        private readonly ExportQueue<Activity> queue = new((items, count) =>
        {
            using var batch = new Batch<Activity>(items, count);
            if (exporter.Export(batch) != ExportResult.Success)
                lost(count);
        }, 64, lost);

        protected override void OnExport(Activity data)
        {
            if (data.Source == source)
                queue.Write(data);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                queue.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class MetricsExporter(OtlpExporterOptions options, Action<long> lost) : OtlpMetricExporter(options)
    {
        public override ExportResult Export(in Batch<Metric> batch)
        {
            var result = base.Export(batch);
            if (result != ExportResult.Success)
                lost(batch.Count);
            return result;
        }
    }
}
