# REVIEW — open findings

> Reviewer-owned. The implementer fixes the issues below. The reviewer verifies
> closure, maintains Reviewed and removes this file when all findings are resolved
> and the affected milestones pass review.

**Review scope:** M5 through `05531f6`
**Reviewer:** Codex
**Date:** 2026-12-19

## M5 — Telemetry and credential protection

### R19 — Disabling OpenTelemetry breaks MCP authentication

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Observability/PortalTelemetry.cs:40–41,61,114–115,156–173,181–182`
- **Problem:** With `OTEL_SDK_DISABLED=true`, the SDK can return no provider or span. The request scope unconditionally reads the parent span and writes tags on disposal. Both `VerifiedUsersAndWorkloadsCanListWithoutAnInteractiveSession` and `CanonicalChallengeEvenForBrowserCookiesAndConflictingCredentials` returned 500 in fresh Linux processes, with and without a collector endpoint. Their controls returned 200 and 401 respectively. Readiness still reported 200.
- **Resolution:** Handle absent providers and activities throughout nested operations, safe console logging and shutdown. Repeat both authentication checks with the SDK disabled in isolation, verify the expected responses and safe audit events, and retain correlation and export tests for enabled instrumentation.
- **Status:** open

### R20 — An exporter setting can prevent the portal from starting

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Observability/Collector.cs:78–92`, `src/Libraries/MCPKoskino.Observability/PortalTelemetry.cs:39`
- **Problem:** With `OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:1` and `OTEL_EXPORTER_OTLP_HEADERS=x-test=synthetic,invalid`, constructing the trace exporter throws an unhandled `ArgumentException` before Kestrel starts. Both authentication checks in R19 fail at host creation. This lets a telemetry configuration error take down the service.
- **Resolution:** Isolate exporter configuration errors from portal startup. Ignore unsupported ambient settings or fall back to safe local diagnostics without exposing configuration values or exception text. Cover malformed headers with a valid endpoint, verify authentication and challenges still work, and verify normal export with valid settings.
- **Status:** open
