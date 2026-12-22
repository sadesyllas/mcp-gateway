using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using MCPGateway.Backends;
using MCPGateway.Configuration;
using MCPGateway.Core;
using MCPGateway.Identity;
using MCPGateway.Observability;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace MCPGateway.Gateway;

internal sealed class ToolOperation(HttpContext http, PortalDefinition portal, BackendDefinition backend,
    string name, CallToolRequestParams original, JsonRpcRequest request, TimeProvider time, DateTimeOffset started)
{
    private sealed record Step(DateTimeOffset Deadline, long Bytes, int Rounds, int Inputs,
        byte[] Key, byte[] Credentials, string? State, string RequestId, Dictionary<string, FormPrompt> Prompts);

    private readonly CallerContext caller = http.Features.GetRequiredFeature<CallerContext>();
    private readonly IReferenceAuthority? reference = http.Features.Get<IReferenceAuthority>();
    private readonly IContinuationStore? store = http.RequestServices.GetService<IContinuationStore>();
    private readonly string requestId = Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(request.Id, McpJsonUtilities.DefaultOptions)));
    private readonly DateTimeOffset initialDeadline = started + ToolGateway.Timeout(backend);
    private Step? step;

    internal bool Selected(BackendDefinition mapping) => original.Name == mapping.Prefix + "__" + name;

    internal bool Discovered { get; set; }
    internal bool Resuming => original.RequestState != null || original.InputResponses != null;
    internal bool Forms => store != null && http.Request.Headers["MCP-Protocol-Version"] == "2026-07-28" &&
        request.Context?.ClientCapabilities?.Elicitation?.Form != null;

    private IMappingRevisions Revisions => http.RequestServices.GetRequiredService<IMappingRevisions>();
    private Guid Revision => Revisions.Assignment(portal.Id, backend.Id, backend.Connection);

    private string Binding() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        portal.Id,
        portal.Resource,
        portal.Hosts,
        portal.ApiAudiences,
        portal.Policy,
        Revision,
        Proxy = portal.OAuth?.ClientId,
        reference?.AuthorizationId,
        caller.Identity,
        caller.ApiAudience,
        caller.EntraApplicationId,
        caller.ClientKey,
        Backend = new
        {
            backend.Id,
            backend.Connection,
            // The assignment key alone cannot distinguish selected public names.
            Code = backend.Choice == null ? backend.Code : original.Name[..^(name.Length + 2)],
            backend.Endpoint,
            backend.AllowPrivate,
            backend.Options,
            Auth = (object)backend.Auth
        },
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

    // All candidate selections share the original start time. A protected
    // continuation can only shorten the budget for the new request.
    internal void Arm(CancellationTokenSource timer)
    {
        var remaining = (step?.Deadline ?? initialDeadline) - time.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            timer.Cancel();
            throw new OperationCanceledException(timer.Token);
        }
        timer.CancelAfter(remaining);
    }

    internal async Task BeginRoundAsync(CancellationTokenSource timer)
    {
        Arm(timer);
        if (step != null || !Resuming)
            return;
        if (!Forms || original.RequestState == null || original.InputResponses == null)
            throw new InvalidDataException();
        var bytes = await store!.TakeAsync(Binding(), original.RequestState, timer.Token);
        step = JsonSerializer.Deserialize<Step>(bytes)!;
        Arm(timer);
        // Only a protected step saved after successful discovery and dispatch reaches here.
        Discovered = true;
        if (step.RequestId == requestId || step.Prompts.Count != original.InputResponses.Count)
            throw new InvalidDataException();
    }

    internal async Task<CallToolRequestParams> PrepareAsync(BackendClient.Session session, CancellationToken ct)
    {
        if (step == null)
        {
            var key = RandomNumberGenerator.GetBytes(32);
            step = new(initialDeadline, backend.Options.MaxBytes, 0, 0, key, session.CredentialBinding(key), null, requestId, []);
        }
        if (time.GetUtcNow() >= step.Deadline || step.Bytes <= 0 ||
            !CryptographicOperations.FixedTimeEquals(step.Credentials, session.CredentialBinding(step.Key)))
            throw new InvalidDataException();
        if (step.Rounds != 0)
            await AuthorizeAsync(ct);
        var answers = step.Prompts.Count == 0 ? null :
            step.Prompts.ToDictionary(p => p.Value.Key, p => p.Value.Answer(original.InputResponses![p.Key]));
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
            var (prompt, input) = FormPrompt.Parse(original.Name[..^(name.Length + 2)], key, value);
            var publicKey = Guid.NewGuid().ToString("N");
            step.Prompts.Add(publicKey, prompt);
            prompts.Add(publicKey, input);
        }
        await AuthorizeAsync(ct);
        var expiry = new[] { step.Deadline, caller.ExpiresAt, time.GetUtcNow().AddMinutes(10) }.Min();
        var session = caller.OAuthClientId is { } client ? Revisions.Session(portal.Id, client) : null;
        var owner = IContinuationStore.Owner(Revision, session);
        var handle = await store!.SaveAsync(Binding(), JsonSerializer.SerializeToUtf8Bytes(step), expiry, ct, owner);
        round?.Complete(Outcome.Success);
        return new InputRequiredException(prompts, handle);
    }
}
