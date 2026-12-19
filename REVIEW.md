# REVIEW — open findings

> Reviewer-owned. The implementer fixes the issues below. The reviewer verifies
> closure, maintains Reviewed and removes this file when all findings are resolved
> and the affected milestones pass review.

**Review scope:** M4 through `7829164`
**Reviewer:** Codex
**Date:** 2026-12-19

## M4 — Revocation and client compatibility

### R17 — Restarting login leaves indistinguishable sign-out actions

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.OAuth/ConnectionsPage.cs:28–33,51–66,103–109`
- **Problem:** The page offers the same sign-out button for every unexpired browser cookie with the same client ID. In a two-replica check, I finished a login, let its unredeemed code expire, then signed in again and redeemed the new code. With both cookies present, the two buttons read `Sign out cli`. The first reported success while the only active reference still returned 200. A user recovering from client timeout cannot tell which action ends access.
- **Resolution:** Distinguish active sessions for the same client and keep stale cookies from presenting an expired authorization code as a live session. Preserve revocation of a still-redeemable code. Cover timeout followed by restart in one browser and two simultaneous live logins for one client. Verify the selected reference receives 401 on both replicas and the other remains usable.
- **Status:** open

### R18 — A store outage during connections sign-in looks like a bad request

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.OAuth/EntraSignIn.cs:84–94,117–122,130–140`
- **Problem:** Starting `/connections` on one replica, making the test `Interactions` table unavailable, then sending the valid callback to the other returned 400. The OIDC failure handler treats the failed transaction lookup as an invalid callback. The [store failure contract](SPEC.md#authorization-storage-and-revocation) requires a temporary service error for dependent operations.
- **Resolution:** Return a sanitized, non-cacheable 503 for an unavailable store during the connections callback. Keep malformed, expired and replayed callbacks rejected as client errors. Test the outage between redirect and callback across replicas, then verify a fresh connections visit after recovery.
- **Status:** open
