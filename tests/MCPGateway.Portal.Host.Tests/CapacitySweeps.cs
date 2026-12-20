using System.Collections.Concurrent;
using System.Diagnostics;
using MCPGateway.Grants;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

// One caller per replica drives the hosted worker after its scheduled loop has
// stopped. SweepAsync returns a backlog flag, including false on store failure.
// Observe the two operation counters within the call's execution context instead.
internal sealed class CapacitySweeps(GrantCleanup[] workers) : IDisposable
{
    internal readonly record struct Counts(int Attempts, int Success, int Failed, int Cancelled)
    {
        public override string ToString() => $"{Attempts}/{Success}/{Failed}/{Cancelled}";
    }

    private sealed class Pass
    {
        internal readonly List<string> Grants = [], OAuth = [];
        internal double Milliseconds;
    }

    private readonly AsyncLocal<Pass?> current = new();
    private readonly int[] running = new int[workers.Length];
    private readonly List<string> report =
    [
        "phase\tworkerPasses\tpeakWorkers\tforegroundOverlap\tgrants(attempt/success/fail/cancel)\tOAuth\tcompletePasses\tseconds\tcompletePerSecond\tpassMs(p50/p95/p99)"
    ];
    private int foreground;
    private int overlap;

    internal async Task ForegroundAsync(Func<int, Task> work, int i)
    {
        Interlocked.Increment(ref foreground);
        try
        {
            await work(i);
        }
        finally
        {
            Interlocked.Decrement(ref foreground);
        }
    }

    internal void Record(string? operation, string? outcome)
    {
        if (current.Value is not { } pass || operation is not ("GrantCleanup" or "OAuthCleanup"))
            return;
        (operation == "GrantCleanup" ? pass.Grants : pass.OAuth).Add(outcome ?? "");
        if (Volatile.Read(ref foreground) > 0)
            Interlocked.Exchange(ref overlap, 1);
    }

    internal async Task<(Counts Grants, Counts OAuth)> RunAsync(string phase, int left, int right,
        CancellationToken ct, bool mixed = false)
    {
        var passes = new ConcurrentBag<Pass>();
        var timer = Stopwatch.StartNew();
        var peak = 0;
        overlap = 0;

        async Task Drive(int index, int count)
        {
            for (var i = 0; i < count; i++)
            {
                Assert.Equal(0, Interlocked.Exchange(ref running[index], 1));
                var pass = new Pass();
                current.Value = pass;
                var start = timer.Elapsed;
                try
                {
                    if (Volatile.Read(ref running[1 - index]) == 1)
                        Interlocked.Exchange(ref peak, 2);
                    await workers[index].SweepAsync(ct);
                }
                finally
                {
                    pass.Milliseconds = (timer.Elapsed - start).TotalMilliseconds;
                    current.Value = null;
                    passes.Add(pass);
                    Interlocked.Exchange(ref running[index], 0);
                }
            }
        }

        static Counts Count(IEnumerable<List<string>> outcomes)
        {
            var values = outcomes.Select(Assert.Single).ToArray();
            Assert.All(values, value => Assert.Contains(value, new[] { "Success", "Unavailable", "Cancelled" }));
            return new(values.Length, values.Count(v => v == "Success"),
                values.Count(v => v == "Unavailable"), values.Count(v => v == "Cancelled"));
        }

        var interrupted = false;
        try
        {
            await Task.WhenAll(Drive(0, left), Drive(1, right));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            interrupted = true;
        }
        timer.Stop();
        Assert.Equal(left + right, passes.Count);
        var grants = Count(passes.Select(p => p.Grants));
        var oauth = Count(passes.Select(p => p.OAuth));
        var complete = passes.Count(p => p.Grants[0] == "Success" && p.OAuth[0] == "Success");
        var seconds = timer.Elapsed.TotalSeconds;
        var latency = CapacityMeasurements.Distribution(passes.Select(p => p.Milliseconds), false);
        report.Add(FormattableString.Invariant($"{phase}\t{left}/{right}\t{Math.Max(1, peak)}\t{overlap}\t{grants}\t{oauth}\t{complete}\t{seconds:F6}\t{complete / seconds:F2}\t{latency}"));
        // The interrupted worker must both report and propagate cancellation.
        Assert.Equal(interrupted, grants.Cancelled + oauth.Cancelled > 0);
        Assert.Equal(mixed ? 1 : 0, overlap);
        if (left > 0 && right > 0)
            Assert.Equal(2, peak);
        return (grants, oauth);
    }

    public void Dispose() => CapacityMeasurements.Save("cleanup", report);
}
