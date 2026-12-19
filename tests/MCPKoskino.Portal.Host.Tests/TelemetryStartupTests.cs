using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace MCPKoskino.Portal.Host.Tests;

public sealed class TelemetryStartupTests
{
    // Providers and instrumentation cache process-wide settings. Run the normal bearer
    // tests in a fresh xUnit process without changing any environment in the parent.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task TelemetrySettingsPreserveAuthenticationAndLocalAudit(bool disabled, bool endpoint)
    {
        var runner = new ProcessStartInfo(Environment.ProcessPath!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (Path.GetFileNameWithoutExtension(runner.FileName) == "dotnet")
            runner.ArgumentList.Add(typeof(EntraTests).Assembly.Location);
        foreach (var method in new[] { nameof(EntraTests.VerifiedUsersAndWorkloadsCanListWithoutAnInteractiveSession),
            nameof(EntraTests.CanonicalChallengeEvenForBrowserCookiesAndConflictingCredentials) })
        {
            runner.ArgumentList.Add("-method");
            runner.ArgumentList.Add($"{typeof(EntraTests).FullName}.{method}");
        }
        runner.Environment["OTEL_SDK_DISABLED"] = disabled.ToString().ToLowerInvariant();
        runner.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint ? "http://127.0.0.1:1" : null;
        runner.Environment["OTEL_EXPORTER_OTLP_HEADERS"] = disabled ? null : "x-test=seeded-synthetic,invalid";
        using var child = Process.Start(runner)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var stdout = child.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = child.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await child.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!child.HasExited)
                child.Kill(entireProcessTree: true);
        }
        var output = await stdout + await stderr;
        Assert.Equal(0, child.ExitCode);
        foreach (var value in new[] { "seeded-", "127.0.0.1:1", "alias.example.org", "Exception" })
            Assert.DoesNotContain(value, output);
        var events = output.Split('\n').Where(line => line.StartsWith('{')).Select(line => JsonNode.Parse(line)!).ToArray();
        Assert.Contains(events, e => (string?)e["Properties"]!["status"] == (disabled ? "disabled" : "invalid"));
        var list = events.First(e => (string?)e["Properties"]!["operation"] == "List");
        Assert.Equal("Success", (string?)list["Properties"]!["outcome"]);
        var trace = (string)list["TraceId"]!;
        Assert.Matches("^[0-9a-f]{32}$", trace);
        Assert.Matches("^[0-9a-f]{16}$", (string?)list["SpanId"]);
        Assert.Contains(events, e => (string?)e["TraceId"] == trace && (string?)e["Properties"]!["operation"] == "Http");
        Assert.Contains(events, e => (string?)e["Properties"]!["outcome"] == "Unauthorized");
    }
}
