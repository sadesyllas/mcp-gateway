# REVIEW — open findings

> Reviewer-owned. The implementer fixes the issues below. The reviewer verifies
> closure, maintains Reviewed and removes this file when all findings are resolved
> and the affected milestones pass review.

**Review scope:** M10 through `34f5e09`
**Reviewer:** Codex
**Date:** 2026-12-19

## M10 — Refresh and recovery

### R33 — Conflicting refresh responses permit unsafe reuse

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Backends/BackendOAuth.cs:284–300`
- **Problem:** A 403 or 429 releases the lease as retryable before the portal checks the response body. In separate two-replica tests, each status with a JSON access token and rotated refresh token caused a second request to send the same original refresh token again. Each status with an explicit `invalid_grant` also caused two submissions and left the grant in place. The first reply can indicate a consumed or invalid credential.
- **Resolution:** Distinguish clear transient rejections from contradictory replies and explicit invalidation. Require recovery when rotation is uncertain and fence invalidation to the affected grant. Cover both statuses with token-bearing bodies and `invalid_grant`. Across two demands expect one refresh POST, no MCP dispatch and sanitized reconnection guidance. Preserve the existing transient rejection and ordinary backend 403 cases.
- **Status:** open

### R34 — A DNS failure before connection deletes a healthy grant

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Backends/BackendOAuth.cs:277–309`
- **Problem:** Setting `dispatched` before entering `HttpClient.SendAsync` makes every transport failure an uncertain rotation. A controlled `SocketsHttpHandler.ConnectCallback` failed with `HostNotFound` after metadata succeeded, producing `HttpRequestError.NameResolutionError`. No connection opened. With five seconds of access remaining, the portal removed the grant and returned reconnect guidance. This loses recoverable state contrary to M10 and D037.
- **Resolution:** Preserve the grant and release ownership on a provable pre-send failure. Test a failed token endpoint lookup, unchanged version, permissions and deadlines, no dispatch or automatic retry, and successful refresh on a later demand from another replica. Continue to require recovery if the provider could have received the request, including lost responses and ambiguous timeouts.
- **Status:** open

### R35 — A stale owner misses a successful takeover

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Connections/BackendAccess.cs:112–143`, `src/Libraries/MCPKoskino.Backends/EndpointHandler.cs:52–56`
- **Problem:** A stale owner returns null without rereading the grant. In a controlled race, replica A paused during metadata discovery, the clock advanced 31 seconds and B took over the unsent lease. B renewed the same generation and completed its tool call. A resumed within its 120-second operation budget and told the caller to reconnect despite the valid winning version.
- **Resolution:** Discard stale results and check authoritative state before classifying a lost lease as a lost connection. Test this race with an approved same-generation winner. Expect one provider POST, both callers using the winning version and one tool dispatch per call. Preserve the original deadline, respect ongoing ownership and never switch a pending operation to a replacement generation or reuse an uncertain token.
- **Status:** open
