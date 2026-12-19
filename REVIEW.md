# REVIEW — open findings

> Reviewer-owned. The implementer fixes the issues below. The reviewer verifies
> closure, maintains Reviewed and removes this file when all findings are resolved
> and the affected milestones pass review.

**Review scope:** M6 through `0b23496`, with [D020](DECISIONS.md)
**Reviewer:** Codex
**Date:** 2026-12-19

## M6 — Single backend and explicit headers

### R21 — Unvalidated parameter headers allow inconsistent tool calls

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Gateway/ToolGateway.cs:90–102`
- **Problem:** The dynamic handler checks the tool name and reconstructs outbound headers without first validating the inbound annotations. With the existing Kestrel peer and 2026-07-28 client, both omitting `Mcp-Param-Site` and changing it to `south` while the argument remained `north` returned success. Each request executed one downstream call with `north`. Intermediaries and the backend can act on different values.
- **Resolution:** Check the current tool's annotated parameters before dispatch under the negotiated [Streamable HTTP validation rules](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http#server-behavior-for-custom-headers). Verify HTTP 400 with a sanitized JSON-RPC `-32020` and zero executions for missing, conflicting or malformed required headers. Cover matching encoded values, nested properties and absent optional parameters. Preserve older client compatibility.
- **Status:** open

### R22 — Invalid header annotations survive catalog filtering

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Gateway/ToolCatalog.cs:43–64`
- **Problem:** JSON Schema validation and `AddKnownTools` both accepted `x-mcp-header` on a string under `anyOf[0].properties.site` or `properties.x.items`. Independent wire tests listed and executed `find__search` in both cases. [MCP requires a path through properties only](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http#schema-extension) for an annotated parameter.
- **Resolution:** Reject invalid annotation locations during discovery for both listing and calling. Test both examples alongside a valid tool, retaining the valid tool and proving zero executions for the invalid one. Preserve legitimate nested object properties.
- **Status:** open

### R23 — An SDK continuation can dispatch a second tool call

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Gateway/ToolGateway.cs:98–106`, `src/Libraries/MCPKoskino.Backends/EndpointHandler.cs:15–26`
- **Problem:** Returning [an incomplete result](https://modelcontextprotocol.io/specification/2026-07-28/schema#inputrequiredresult) with `resultType` set to `input_required` and only `requestState` caused two outbound `tools/call` requests for one inbound call. The SDK echoed the state in the second request and the portal reported success. Disabling connection retries leaves this continuation active, contrary to D020.
- **Resolution:** Enforce one outbound tool dispatch per inbound call. Return a sanitized unsupported-interaction result if a continuation is needed. Verify exactly one wire call, no exposed state or provider details and no successful second execution. Retain the existing timeout, cancellation and refusal checks.
- **Status:** open
