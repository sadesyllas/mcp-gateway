# Portal telemetry

## Configure export

The portal writes structured Serilog events to stdout. Configuration validation
also emits bounded diagnostics on stderr. On startup, check the
`MCPGateway OTLP export` event's `status` field. An absent endpoint reports
`disabled`. A malformed endpoint reports `invalid`. Both leave local logging
and instrumentation active without network export. The portal never prints
the supplied endpoint. Setting `OTEL_SDK_DISABLED=true` also reports
`disabled` and turns off all three export paths, even with an endpoint set.
Local audit events retain their correlation IDs. If exporter initialization
fails, for example because of a malformed `OTEL_EXPORTER_OTLP_HEADERS` value,
the portal reports `invalid` and continues with local audit logs. Check
the exporter settings and restart the replica to restore delivery.

For production, set `OTEL_EXPORTER_OTLP_ENDPOINT` on each portal replica
to a trusted Collector's OTLP/HTTP base URL and restart the replica. For
example, a Compose override for a collector reachable over private TLS can
contain the following.

```yaml
services:
  portal:
    environment:
      OTEL_EXPORTER_OTLP_ENDPOINT: https://collector.example.org:4318
```

Use a certificate trusted by the portal. Reserve plaintext HTTP for isolated
local testing. Keep credentials, queries and fragments out of the endpoint.
Configure the Collector to receive HTTP protobuf on the base path with
`/v1/logs`, `/v1/metrics` and `/v1/traces` appended. Serilog sends the only
OTLP log stream. Exclude these stdout events from any log shipper feeding
the same destination to avoid counting them twice.

An `enabled` startup event confirms configuration. Check actual delivery by
sending a request and looking up service `MCPGateway` at the Collector.
Allow at least one five-second metrics interval.

## Interpret the signals

Find the `Http` event and follow its trace ID to the operation spans. Each
completed operation has its own span ID, also present on its audit event.
Only valid W3C trace and parent IDs are accepted for correlation. Treat
caller-supplied IDs as untrusted. They confer no permissions.

| Operation and outcome | What to check |
| --- | --- |
| `Admission` with `RateLimited` | Check [replica limits](capacity.md). A backend ID identifies saturated work, including omissions from a partial list. |
| `Store` with `RateLimited` | Optional handoff write capacity was full. A later discovery can record the request. |
| `Routing` with `Rejected` or `Forbidden` | Portal host, HTTPS, proxy trust and Origin. The portal label stays `unknown` until routing succeeds. |
| `DirectAuthentication` or `ReferenceAuthentication` with `Unauthorized` | Missing or invalid credentials, token lifetime or revoked session. Obtain a fresh credential if necessary. |
| `Policy` with `Forbidden` | Verify the current portal policy and assigned permissions. |
| `Store` with `Unavailable` | Check PostgreSQL health. A direct JWT request may still succeed if its optional browser handoff could not be recorded. |
| `Grants` with `Unavailable` | Check the [primary, backend schema and key ring](grant-storage.md). Record authentication failures also prevent access. |
| `GrantCleanup`, `OAuthCleanup` | Check batch counts in `portal.grants.removed`, the `portal.grants.backlog` flag and `portal.cleanup.lag` in seconds by table. A flag of 1 means eligible rows remain. Lag measures time since expiry or claim timeout, or age since creation for eligible OpenIddict records. Investigate persistent backlog and unavailable outcomes. |
| `LeaseContention` | A refresh lease is already held for a grant. Repeated contention can indicate slow provider responses. |
| `Refresh` | `Success` means the current version was read back. `Unavailable` and `Cancelled` can indicate dependency failure or budget exhaustion. `Stale` means the result lost authority. `InvalidGrant` or `Uncertain` requires reconnection. |
| `RefreshTakeover` | An expired lease was reclaimed. `Success` means the prior owner had not started the POST. `Uncertain` means the token may have rotated and must never be resubmitted. |
| `Reconnect` | A tool call received [backend reconnection guidance](interactive.md#refresh-and-recovery). Check the affected provider independently of portal authorization. |
| `Entra` or `ClientMetadata` with `Unavailable` or `Timeout` | Check the relevant HTTP dependency, DNS and TLS. |
| `Skip` | Skipping gives no new access. |
| `Callback` with `Success` on a [cross-origin backend return](interactive.md#shared-backend-return) | The callback redirected the browser to the originating portal. This handoff emits no `Link` event. Check the portal's resume request for the connection outcome. |
| Backend-tagged `Link` on a provider return | Look on the resume request or, for a same-origin return, on the callback itself. `Success` means the portal committed the connection. `Rejected` can indicate a provider denial even when the browser received a successful redirect. Never replay a provider code. |
| `Withdraw` with `Success` | One client across its sessions or all clients on this portal lost access and pending sign-ins for the selected named connection. Both actions emit this event. Other portals keep access and the shared grant remains. |
| `Disconnect` with `Success` | Local removal deleted the selected named connection, approvals and pending attempts for every client across portals. Other names on that backend remain independent. Check `ProviderRevocation` separately. |
| `ProviderRevocation` | After local removal, `Rejected` or `Unavailable` means the provider refused revocation, did not advertise support or could not be contacted or verified. |
| `BackendOAuth` with `InvalidBearer` | Check token type, positive lifetime and [opaque field requirements](interactive.md#connect-backends). Never log the token. |
| `BackendOAuth` with `InvalidBinding` | Check the expected issuer and exact resource in the provider configuration. |
| `BackendOAuth` with `InvalidScope` | Check the requested permission set for extra or duplicate returned scopes. |
| `BackendDiscovery` with `Rejected` or `Forbidden` | Check required request fields and the configured credential. A backend can refuse discovery independently of portal login. |
| `BackendDiscovery` or `BackendCall` with `Unavailable` or `Timeout` | Use the configured backend ID to check the service and timeout budget. A timed-out call may already have executed. |
| `BeforeHook`, `AfterHook` | Check [each configured stage](configuration.md#http-hooks-for-tool-calls) by portal and backend. `Success` allows progress. `Rejected` means a valid denial. Check transport on `Unavailable`, malformed replies, status and size limits on `Error`, and the enclosing call’s timeout or cancellation on `Cancelled`. |
| `ToolPolicy` with `Rejected` or `Forbidden` | Check original tool names, schema validity, credential eligibility and allowed tools. |
| `List`, `Call` or `Discovery` with `Rejected` | The MCP exchange returned a protocol error. HTTP can still report success. |

Use the latency histogram separately for `BeforeHook` and `AfterHook`.
The gateway omits hook URLs, dispatch IDs, payloads and messages from
these signals. Keep them out of hook service logs too. Follow the
[withheld response guidance](client-verification.md#investigate-a-hook-error)
before repeating any action.

The operation counters include OAuth requests and committed portal logouts.
Use `portal.operations` for throughput and `portal.operation.duration` for the
latency histogram in seconds. Filter by operation, outcome and configured
portal ID. Backend operations also carry a configured backend ID. Filter for `Http` alone when counting HTTP requests. Nested operations
have their own measurements. `portal.active` reports in-flight work by operation.

Console, OTLP logs and trace export have independent queues of 512 entries
apiece. Producers never wait for capacity. A full queue discards new entries.
Each network send has a one-second timeout. Metrics use a periodic reader
with bounded aggregation. Collector outages leave request processing and
readiness independent of export. Check the cumulative
`portal.telemetry.dropped` counter by `signal` after recovery. It counts
discarded console events, log records, spans and failed metric streams.
Delivery is best effort. A replica that stops before recovery can lose both
records and evidence of the loss.

## Keep ingress and failure paths safe

The portal instruments its own operations. It keeps general-purpose framework
providers and automatic HTTP and database collection disabled. Do not enable
auto-instrumentation, payload dumps, SDK debug logging or sensitive SQL
logging alongside it. They run outside the allowlist. The portal excludes
baggage and tracestate from its spans and disables implicit context injection
into authentication backchannels and backend MCP requests.

Configure the ingress, TLS terminator, service mesh and error pages with
the same care. Use fixed route identifiers, status codes and timings only.
Disable access logs where the log format cannot exclude raw URLs, host,
query strings, headers (including cookies, authorization and redirect
locations), request and response bodies, and exception text. Apply this
before authentication and on redirects, unknown hosts, rejected requests,
timeouts and upstream errors. Never rely on downstream redaction alone.
Exercise these paths with synthetic markers before enabling real sign-ins
and after changing logging or ingress settings.
