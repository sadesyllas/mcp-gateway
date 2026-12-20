using System.Collections.Concurrent;
using System.Text;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

// Independent OTLP/HTTP boundary. Keep the whole wire payload for the negative checks and
// decode only the fields needed to prove that actual records and IDs reached the collector.
internal sealed class OtlpReceiver : IAsyncDisposable
{
    private readonly WebApplication collector;
    private readonly ConcurrentQueue<(string Signal, byte[] Body)> received = new();
    internal string Endpoint => Assert.Single(collector.Urls);
    internal TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal string Raw => string.Join("\n", received.Select(item => Encoding.UTF8.GetString(item.Body)));

    internal OtlpReceiver(bool stall = false, bool rejectStartup = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        collector = builder.Build();
        collector.Urls.Add("http://127.0.0.1:0");
        collector.MapPost("/v1/{signal}", async (HttpContext http, string signal) =>
        {
            if (http.Request.ContentType != "application/x-protobuf" || http.Request.Headers.ContainsKey("Content-Encoding"))
                return Results.BadRequest();
            using var body = new MemoryStream();
            await http.Request.Body.CopyToAsync(body, http.RequestAborted);
            if (rejectStartup && signal == "logs" && Encoding.UTF8.GetString(body.ToArray()).Contains("OTLP export"))
                return Results.StatusCode(503);
            if (stall && !Release.Task.IsCompleted)
            {
                Blocked.TrySetResult();
                await Release.Task.WaitAsync(http.RequestAborted);
                return Results.StatusCode(503);
            }
            received.Enqueue((signal, body.ToArray()));
            return Results.Bytes([], "application/x-protobuf");
        });
    }

    internal Task StartAsync() => collector.StartAsync(TestContext.Current.CancellationToken);

    internal IEnumerable<byte[]> Records(string signal) =>
        received.Where(item => item.Signal == signal).SelectMany(item =>
            Fields(item.Body, 1).SelectMany(resource => Fields(resource, 2)).SelectMany(scope => Fields(scope, 2)));

    internal static IEnumerable<byte[]> Fields(byte[] bytes, int number)
    {
        using var stream = new CodedInputStream(bytes);
        while (stream.ReadTag() is var tag and not 0)
        {
            if (tag == WireFormat.MakeTag(number, WireFormat.WireType.LengthDelimited))
                yield return stream.ReadBytes().ToByteArray();
            else
                stream.SkipLastField();
        }
    }

    internal static string Text(byte[] bytes, int field) => Encoding.UTF8.GetString(Assert.Single(Fields(bytes, field)));

    internal static Dictionary<string, string> Attributes(byte[] bytes, int field) =>
        Fields(bytes, field).ToDictionary(kv => Text(kv, 1), kv => Text(Assert.Single(Fields(kv, 2)), 1));

    public ValueTask DisposeAsync() => collector.DisposeAsync();
}
