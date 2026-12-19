# REVIEW — open findings

> Reviewer-owned. The implementer fixes the issues below. The reviewer verifies
> closure, maintains Reviewed and removes this file when all findings are resolved
> and the affected milestones pass review.

**Review scope:** M4 through `a9022d4`
**Reviewer:** Codex
**Date:** 2026-12-19

## M4 — Revocation and client compatibility

### R17 — Restarting login leaves indistinguishable sign-out actions

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.OAuth/ConnectionsPage.cs:53–94`
- **Problem:** An expired, abandoned code and a live session had identical sign-out actions.
- **Resolution:** Verified that expired and revoked entries disappear and sessions have distinct labels. Selecting either of two live sessions invalidated only the selected reference on both replicas. Logout before code redemption also passed.
- **Status:** resolved

### R18 — A store outage during connections sign-in looks like a bad request

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.OAuth/EntraSignIn.cs:117–124`, `OAuthStore.cs:13–21`, `OAuthProxy.cs:41–45`
- **Problem:** The fix handles a failed `Interactions` lookup. When a replica needs to load Data Protection keys first, OIDC instead reports a state failure without an inner database exception. On a fresh two-replica fixture, start `/connections` on `second`, disable database connections and terminate existing sessions as in `DatabaseLossFailsClosedWithoutAnInteractiveChallengeOrJwtFallback`, then send the valid callback to `first`. Three runs returned 400. Making only `DataProtectionKeys` unavailable reproduced the same error. A full outage after both replicas have loaded keys returned the required 503.
- **Resolution:** Meet the [store failure contract](SPEC.md#authorization-storage-and-revocation) even when reading callback state requires the shared key store. Cover a full outage in both directions before and after the first connections visit. Verify a sanitized, non-cacheable 503, recovery on a fresh visit, and client errors for malformed, expired and replayed callbacks with a healthy store.
- **Status:** open
