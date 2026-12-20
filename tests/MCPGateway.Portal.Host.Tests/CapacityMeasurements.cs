using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

// Collect durations at the EF boundary (including transport), never SQL text or parameters.
// Isolate this database from concurrent tests. Run this case alone for process measurements.
internal sealed class CapacityMeasurements(NpgsqlConnection control) : IDisposable
{
    private sealed class Observe<T>(Action<T> receive) : IObserver<T>
    {
        public void OnNext(T value) => receive(value);
        public void OnCompleted() { }
        public void OnError(Exception error) => throw error;
    }

    private readonly ConcurrentBag<IDisposable> subscriptions = [];
    private readonly ConcurrentBag<double> oauth = [], grants = [], publication = [], opens = [], locks = [];
    private readonly MeterListener meter = new();
    private readonly List<string> report = [];
    private int leases, timeouts, maxActive, maxWaiting;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal CapacitySweeps? Sweeps { get; set; }
    internal int PublicationChecks => publication.Count;

    internal void Start()
    {
        subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(new Observe<DiagnosticListener>(listener =>
        {
            if (listener.Name == "Microsoft.EntityFrameworkCore")
                subscriptions.Add(listener.Subscribe(new Observe<KeyValuePair<string, object?>>(item => Record(item.Value))));
        })));
        meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "MCPGateway" && instrument.Name == "portal.operations")
                listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? operation = null, outcome = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "operation")
                    operation = tag.Value as string;
                if (tag.Key == "outcome")
                    outcome = tag.Value as string;
            }
            if (operation == "LeaseContention")
                Interlocked.Increment(ref leases);
            if (outcome == "Timeout")
                Interlocked.Increment(ref timeouts);
            Sweeps?.Record(operation, outcome);
        });
        meter.Start();
        report.Add("phase\tn\tclients\trps\tms(p50/p95/p99)\tCPUms\tRSSMiB\tOAuth(n/p50/p95/p99)\tgrants\tpublication\topen\tadvisory\tactive\twaiting\tleaseContention\ttimeouts");
    }

    private void Record(object? data)
    {
        if (data is CommandEndEventData cmd && cmd.EventId == RelationalEventId.CommandExecuted &&
            cmd.Connection.Database == control.Database)
        {
            var elapsed = cmd.Duration.TotalMilliseconds;
            // M11g sweeps both stores through GrantDatabase. Count OAuth table
            // work with OAuth and leave shared sweep coordination with grants.
            var sql = cmd.Command.CommandText;
            var oauthTable = sql.Contains("\"Interactions\"", StringComparison.Ordinal) ||
                sql.Contains("\"OpenIddict", StringComparison.Ordinal);
            var advisory = sql.Contains("pg_advisory_xact_lock", StringComparison.Ordinal);
            var series = !advisory && sql.Contains("backend_auth.deployment", StringComparison.Ordinal) ? publication :
                cmd.Context is Grants.GrantDatabase && !oauthTable ? grants : oauth;
            series.Add(elapsed);
            if (advisory)
                locks.Add(elapsed);
        }
        else if (data is ConnectionEndEventData opened && opened.EventId == RelationalEventId.ConnectionOpened &&
            opened.Connection.Database == control.Database)
            opens.Add(opened.Duration.TotalMilliseconds);
    }

    private async Task SampleAsync(CancellationToken stop)
    {
        // Bound each observer query independently. A polling interval can miss short waits.
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE state='active'), count(*) FILTER (WHERE wait_event_type='Lock')
            FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid()
            """, control);
        do
        {
            await using (var reader = await command.ExecuteReaderAsync(Ct))
            {
                Assert.True(await reader.ReadAsync(Ct));
                maxActive = Math.Max(maxActive, reader.GetInt32(0));
                maxWaiting = Math.Max(maxWaiting, reader.GetInt32(1));
            }
            await Task.Delay(10, Ct);
        } while (!stop.IsCancellationRequested);
    }

    internal static string Distribution(IEnumerable<double> values, bool count = true)
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0)
            return "0";
        string At(double p) => sorted[(int)Math.Ceiling(p * sorted.Length) - 1].ToString("F3", CultureInfo.InvariantCulture);
        return (count ? sorted.Length + "/" : "") + $"{At(.50)}/{At(.95)}/{At(.99)}";
    }

    internal async Task Measure(string name, int count = 0, int concurrency = 0, Func<int, Task>? work = null,
        Func<Task>? background = null)
    {
        foreach (var samples in new[] { oauth, grants, publication, opens, locks })
            samples.Clear();
        maxActive = maxWaiting = leases = timeouts = 0;
        using var sample = new CancellationTokenSource();
        var sampler = SampleAsync(sample.Token);
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var times = new double[count];
        var timer = Stopwatch.StartNew();
        try
        {
            var foreground = work == null ? Task.CompletedTask : Parallel.ForEachAsync(Enumerable.Range(0, count),
                new ParallelOptions { CancellationToken = Ct, MaxDegreeOfParallelism = concurrency }, async (i, _) =>
                {
                    var start = timer.Elapsed;
                    if (background != null && Sweeps != null)
                        await Sweeps.ForegroundAsync(work, i);
                    else
                        await work(i);
                    times[i] = (timer.Elapsed - start).TotalMilliseconds;
                });
            await Task.WhenAll(foreground, background?.Invoke() ?? Task.CompletedTask);
        }
        finally
        {
            timer.Stop();
            sample.Cancel();
            await sampler;
        }
        process.Refresh();
        var cost = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        var rss = process.WorkingSet64 / 1048576d;
        report.Add(FormattableString.Invariant($"{name}\t{count}\t{concurrency}\t{count / timer.Elapsed.TotalSeconds:F2}\t{Distribution(times, false)}\t{cost:F0}\t{rss:F0}\t{Distribution(oauth)}\t{Distribution(grants)}\t{Distribution(publication)}\t{Distribution(opens)}\t{Distribution(locks)}\t{maxActive}\t{maxWaiting}\t{leases}\t{timeouts}"));
    }

    internal void Note(string line) => report.Add("# " + line);

    internal static void Save(string file, IEnumerable<string> lines)
    {
        var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "TestResults"));
        File.WriteAllLines(Path.Combine(folder.FullName, file + ".tsv"), lines);
    }

    public void Dispose()
    {
        meter.Dispose();
        foreach (var subscription in subscriptions)
            subscription.Dispose();
        Save("capacity", report);
    }
}
