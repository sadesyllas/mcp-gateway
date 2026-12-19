# REVIEW — open findings

> Reviewer-owned. The implementer fixes the issues below. The reviewer verifies
> closure, maintains Reviewed and removes this file when all findings are resolved
> and the affected milestones pass review.

**Review scope:** M10 through `eeb9d45`
**Reviewer:** Codex
**Date:** 2026-12-19

## M10 — Refresh and recovery

### R33 — Conflicting refresh responses permit unsafe reuse

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Backends/BackendOAuth.cs:285–296,313–330`
- **Problem:** A 403 or 429 with new credentials or `invalid_grant` allowed reuse of the original refresh token.
- **Resolution:** Verified that all four cases now require recovery after one refresh POST, with no MCP dispatch. Clear transient rejections preserve the grant.
- **Status:** resolved

### R34 — Failures before the refresh request can still delete a healthy grant

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Backends/BackendOAuth.cs:284–309`, `tests/MCPKoskino.Portal.Host.Tests/OAuthTests.Refresh.cs:518–559`
- **Problem:** The fix preserves grants for `HostNotFound` and `ConnectionRefused`, but still equates entering `SendAsync` with possible rotation for other provable setup failures. In the controlled token transport, throwing `SocketException` with `NoData`, `NetworkUnreachable` or `HostUnreachable` in `ConnectCallback` produced `ConnectionError`. Returning an empty `MemoryStream` ended the TLS handshake with `SecureConnectionError`. All four cases made one connection attempt with zero token submissions and zero MCP sends. Each deleted a grant with five seconds of usable access remaining and returned reconnect guidance, contrary to M10 and D037.
- **Resolution:** Preserve the grant and release ownership when the transport can establish that the refresh credential could not have been sent. Cover these four setup failures, unchanged version, permissions and deadlines, no automatic retry and successful recovery on later demand from another replica. Keep the durable fence and conservative recovery for possible submissions, including connection resets, lost responses and ambiguous timeouts.
- **Status:** open

### R35 — A stale owner misses a successful takeover

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Connections/BackendAccess.cs:112–152`
- **Problem:** A former owner requested reconnection after another replica renewed the same approved generation.
- **Resolution:** Verified the former owner rereads the winner, including during an ongoing takeover. Both callers used the renewed bearer after one refresh POST, with one dispatch each.
- **Status:** resolved
