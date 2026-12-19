# REVIEW — open findings

> Reviewer-owned. The implementer fixes the issues below. The reviewer verifies
> closure, maintains Reviewed and removes this file when all findings are resolved
> and the affected milestones pass review.

**Review scope:** M8 through `fbc72e4`
**Reviewer:** Codex
**Date:** 2026-12-19

## M8 — PostgreSQL grants and deadlines

### R24 — A slow replica can read an expired access token

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Grants/PostgresGrant.cs:106–107,193`, `src/Libraries/MCPKoskino.Grants/GrantRecord.cs:45–47`, `src/Libraries/MCPKoskino.Core/GrantSnapshot.cs:24–26`
- **Problem:** A fresh read checks the grant's storage deadline against PostgreSQL but passes both tokens to the snapshot for an approved client. Only the replica's supplied time gates access to the bearer. In an isolated PostgreSQL test I let a refreshable access token expire, confirmed the primary's time had passed expiry, then read the grant again. Calling `Access` with a replica time one millisecond before expiry returned the expired token. Even a fresh lookup before dispatch can therefore violate the [access deadline](SPEC.md#postgresql-grants-and-lifetime).
- **Resolution:** Enforce the primary's time at the final read as a lower bound for access-token expiry. Preserve the client's approval and valid refresh capability. Add a regression test with a slower replica at and after authoritative access expiry, alongside the normal live and unapproved cases.
- **Status:** open

### R25 — Caller expiry is reported as a storage outage

- **Severity:** minor
- **Where:** `src/Libraries/MCPKoskino.Grants/PostgresGrant.cs:219–220,244–248`, `src/Libraries/MCPKoskino.Core/IBackendGrant.cs:3–6`
- **Problem:** With healthy PostgreSQL, I took a login claim for a caller with one minute left, advanced the deterministic clock exactly one minute and attempted to commit. The expired caller triggered `GrantStoreException` and the `Unavailable` outcome. The same branch affects reads and lease operations. This breaks the failed-precondition contract and leads callers and operators to treat expired authority as a database or protection failure.
- **Resolution:** Distinguish expired caller authority from storage errors throughout the grant API. Return false or null for failed conditional operations and document how starting a login rejects expired authority. Test expiry on an existing handle, including a consumed claim, and verify no write or credential release and a non-outage telemetry outcome. Preserve the existing failure behavior for actual primary and protection errors.
- **Status:** open
