using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using MCPKoskino.Backends;
using MCPKoskino.Configuration;
using MCPKoskino.Core;
using MCPKoskino.Identity;
using MCPKoskino.Observability;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace MCPKoskino.Gateway;

internal sealed class ToolOperation(HttpContext http, PortalDefinition portal, BackendDefinition backend,
    string name, CallToolRequestParams original, JsonRpcRequest request, TimeProvider time)
{
    private sealed record Step(DateTimeOffset Deadline, long Bytes, int Rounds, int Inputs,
        byte[] Key, byte[] Credentials, string? State, string RequestId, Dictionary<string, FormPrompt> Prompts);

    private readonly CallerContext caller = http.Features.GetRequiredFeature<CallerContext>();
    private readonly IReferenceAuthority? reference = http.Features.Get<IReferenceAuthority>();
    private readonly IContinuationStore? store = http.RequestServices.GetService<IContinuationStore>();
    private readonly string requestId = Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(request.Id, McpJsonUtilities.DefaultOptions)));
    private Step? step;

    internal bool Forms => store != null && http.Request.Headers["MCP-Protocol-Version"] == "2026-07-28" &&
        request.Context?.ClientCapabilities?.Elicitation?.Form != null;

    private string Binding() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        portal.Id,
        portal.Resource,
        portal.Hosts,
        portal.ApiAudiences,
        portal.Policy,
        Proxy = portal.OAuth?.ClientId,
        reference?.AuthorizationId,
        caller.Identity,
        caller.ApiAudience,
        caller.EntraApplicationId,
        caller.ClientKey,
        Backend = new { backend.Id, backend.Code, backend.Endpoint, backend.AllowPrivate, backend.Options, Auth = (object)backend.Auth },
        name,
        Arguments = Ordered(JsonSerializer.SerializeToElement(original.Arguments))
    })));

    // Object member order is not part of an argument's value. Keep array
    // positions, scalar types and numbers intact without a floating-point conversion.
    private static object Ordered(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().Select(Ordered).ToArray();
        if (value.ValueKind != JsonValueKind.Object)
            return value;
        var members = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var member in value.EnumerateObject())
            members.Add(member.Name, Ordered(member.Value));
        return members;
    }

    internal async Task<CallToolRequestParams> PrepareAsync(BackendClient.Session session, CancellationTokenSource timer)
    {
        Dictionary<string, InputResponse>? answers = null;
        if (step == null)
        {
            if (original.RequestState != null || original.InputResponses != null)
            {
                if (!Forms || original.RequestState == null || original.InputResponses == null)
                    throw new InvalidDataException();
                var bytes = await store!.TakeAsync(Binding(), original.RequestState, timer.Token);
                step = JsonSerializer.Deserialize<Step>(bytes)!;
                if (step.RequestId == requestId || step.Prompts.Count != original.InputResponses.Count)
                    throw new InvalidDataException();
                answers = step.Prompts.ToDictionary(p => p.Value.Key, p => p.Value.Answer(original.InputResponses[p.Key]));
            }
            else
            {
                var key = RandomNumberGenerator.GetBytes(32);
                var timeout = TimeSpan.FromMilliseconds(Math.Min(backend.Options.Timeout.TotalMilliseconds, uint.MaxValue - 1));
                var deadline = time.GetUtcNow() + timeout;
                step = new(deadline, backend.Options.MaxBytes, 0, 0, key, session.CredentialBinding(key), null, requestId, []);
            }
        }
        var remaining = step.Deadline - time.GetUtcNow();
        if (remaining <= TimeSpan.Zero || step.Bytes <= 0 ||
            !CryptographicOperations.FixedTimeEquals(step.Credentials, session.CredentialBinding(step.Key)))
            throw new InvalidDataException();
        timer.CancelAfter(remaining);
        if (step.Rounds != 0)
            await AuthorizeAsync(timer.Token);
        session.RemainingBytes = step.Bytes;
        return new() { Name = name, Arguments = original.Arguments, RequestState = step.State, InputResponses = answers };
    }

    internal async Task AuthorizeAsync(CancellationToken ct)
    {
        if (!PortalAccess.Evaluate(portal, caller).Allowed ||
            caller.OAuthClientId != null && (reference == null || !await reference.IsCurrentAsync(ct)) ||
            time.GetUtcNow() >= caller.ExpiresAt || time.GetUtcNow() >= step!.Deadline)
            throw new InvalidDataException();
        ct.ThrowIfCancellationRequested();
    }

    // A null return authorizes exactly one immediate state-only round.
    internal async Task<InputRequiredException?> ContinueAsync(JsonObject pending, long bytes, CancellationToken ct)
    {
        using var round = PortalTelemetry.Begin(Operation.Continuation, backend: backend);
        var inputs = pending["inputRequests"]?.AsObject();
        var count = inputs?.Count ?? 0;
        var current = step!;
        if (current.Rounds >= backend.Options.MaxContinuationRounds ||
            count > backend.Options.MaxRequestedInputs - current.Inputs || bytes <= 0)
        {
            using var limit = PortalTelemetry.Begin(Operation.ContinuationLimit, backend: backend);
            limit?.Complete(Outcome.Rejected);
            throw new InvalidDataException();
        }

        step = current with
        {
            Rounds = current.Rounds + 1,
            Inputs = current.Inputs + count,
            State = (string?)pending["requestState"],
            Bytes = bytes,
            RequestId = requestId,
            Prompts = []
        };
        if (inputs == null)
        {
            round?.Complete(Outcome.Success);
            return null;
        }
        if (!Forms)
            throw new InvalidDataException();

        var prompts = new Dictionary<string, InputRequest>();
        foreach (var (key, value) in inputs)
        {
            var (prompt, input) = FormPrompt.Parse(backend.Code, key, value);
            var publicKey = Guid.NewGuid().ToString("N");
            step.Prompts.Add(publicKey, prompt);
            prompts.Add(publicKey, input);
        }
        await AuthorizeAsync(ct);
        var expiry = new[] { step.Deadline, caller.ExpiresAt, time.GetUtcNow().AddMinutes(10) }.Min();
        var handle = await store!.SaveAsync(Binding(), JsonSerializer.SerializeToUtf8Bytes(step), expiry, ct);
        round?.Complete(Outcome.Success);
        return new InputRequiredException(prompts, handle);
    }
}
