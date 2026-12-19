# REVIEW — open findings

> Reviewer-owned. The implementer fixes the issues below. The reviewer verifies
> closure, maintains Reviewed and removes this file when all findings are resolved
> and the affected milestones pass review.

**Review scope:** M6 through `7c78e29`, with [D020](DECISIONS.md)
**Reviewer:** Codex
**Date:** 2026-12-19

## M6 — Single backend and explicit headers

### R21 — Validate parameter headers before calls

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Gateway/ToolGateway.cs:100–109`
- **Problem:** Missing or inconsistent mirrored headers allowed tool execution.
- **Resolution:** Verified HTTP 400 and JSON-RPC `-32020` without execution, matching encoded and nested values, optional parameters and older clients.
- **Status:** resolved

### R22 — Header annotation checks now discard valid schemas

- **Severity:** minor
- **Where:** `src/Libraries/MCPKoskino.Gateway/ParameterHeaders.cs:13–33`
- **Problem:** The fix rejects invalid annotations under `anyOf` and `items`, but also searches literal data for annotation names. With `{"type":"object","examples":[{"x-mcp-header":"Example"}]}` the permitted tool vanished and a direct call failed. The same happened for objects under `default`, `enum` and `const`. All four wire cases listed and executed on `0b23496`. These [JSON Schema values](https://json-schema.org/draft/2020-12/json-schema-validation) can contain ordinary keys named `x-mcp-header`.
- **Resolution:** Inspect actual subschemas for [MCP header annotations](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http#schema-extension). Preserve literal instance data and property names. Verify all four schemas round-trip and remain callable without generating extra headers. Keep the existing rejection and nested property tests.
- **Status:** open

### R23 — Enforce a single dispatch on SDK continuations

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Backends/EndpointHandler.cs:23–27`
- **Problem:** A backend `input_required` result previously caused a second tool invocation.
- **Resolution:** Verified a single outbound call and sanitized unsupported-interaction result for JSON and SSE. Cancellation, refusal and timeout checks passed.
- **Status:** resolved
