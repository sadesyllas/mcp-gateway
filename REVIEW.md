# REVIEW — open findings

> Reviewer-owned. The implementer fixes the issues below. The reviewer verifies
> closure, maintains Reviewed and removes this file when all findings are resolved
> and the affected milestones pass review.

**Review scope:** M8a through `1596bc4`
**Reviewer:** Codex
**Date:** 2026-12-19

## M8a — MCP tool call continuations

### R26 — Unrecognized results can authorize another dispatch

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Backends/WireExchange.cs:77–96`
- **Problem:** Every discriminator other than `input_required` falls through to ordinary result processing. In independent Kestrel tests, after a state-only first round, a `tools/list` response containing the tool and either `"resultType":"unknown"` or `"resultType":null` allowed a second tool POST. A tool response with the unknown type and `content: []` also became a successful final result. [MCP result types](https://modelcontextprotocol.io/specification/2026-07-28/basic#resulttype) require rejection of unrecognized values.
- **Resolution:** Distinguish an absent discriminator from an invalid one. Reject unsupported and malformed types before using discovery, listing or call results. Test initial and later rounds with exact dispatch counts, a sanitized error and no further tool execution. Preserve completion with `complete` or an omitted field for compatibility.
- **Status:** open

### R27 — Credential requests in form options reach the client

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Gateway/FormPrompt.cs:36–48,73–83`
- **Problem:** The credential check covers field titles but skips option titles. I used an otherwise valid schema with a free-text `answer` field and a `oneOf` option titled “Enter your password in answer”. The portal presented that instruction and sent the synthetic answer to the backend on the second POST. This violates D026 and the [form-mode restriction](https://modelcontextprotocol.io/specification/2026-07-28/client/elicitation#user-interaction-model).
- **Resolution:** Apply the existing sensitive-prompt protection consistently to all user-visible form text, including single- and multi-select choices, labels and defaults. Test that the entire map is rejected before prompting or saving state when one option solicits a credential. Verify legitimate titled choices and typed responses still work.
- **Status:** open

### R28 — SSE validation accepts malformed notifications and rejects comments

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Backends/WireExchange.cs:37–43,58–70`
- **Problem:** An SSE event containing only `{"method":"notifications/progress"}` lacks the [JSON-RPC version](https://modelcontextprotocol.io/specification/2026-07-28/basic#notifications). The portal skipped it and dispatched a second call on the following `input_required`. Conversely, a complete, blank-line-terminated result followed by `: keepalive\n` failed after one POST because the byte suffix check treated the [SSE comment](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http#receiving-messages) as an incomplete event.
- **Resolution:** Validate notification envelopes before skipping them and distinguish comments from unfinished data events. Cover these two wire cases and verify that a valid notification followed by a matching result works. Incomplete streams and multiple terminal responses must still prevent any further dispatch.
- **Status:** open

### R29 — Resumption depends on JSON property order

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Gateway/ToolOperation.cs:33–49,60`
- **Problem:** The operation binding hashes arguments in their incoming serialization order. I resumed a valid form changing only the order of `site` and `q`. The portal rejected the answer before the second POST. [JSON objects are unordered](https://www.rfc-editor.org/rfc/rfc8259#section-1), so clients that reconstruct the same arguments in a different order cannot continue.
- **Resolution:** Bind to the argument values independently of object member order, including nested objects. Test successful resumption across replicas after reordering and continued rejection of changed values, keys, types, array order and duplicate keys. Preserve the remaining bindings and one-use guarantee.
- **Status:** open

### R30 — Valid continuation results with extra metadata are rejected

- **Severity:** minor
- **Where:** `src/Libraries/MCPKoskino.Backends/WireExchange.cs:81–88`
- **Problem:** The [InputRequiredResult schema](https://modelcontextprotocol.io/specification/2026-07-28/schema#inputrequiredresult) allows additional result members. A correlated state-only result with `"x-queue-length":100` returned an error after one POST because the implementation rejects every unlisted property.
- **Resolution:** Ignore unrelated extension data without trusting or forwarding it. Cover a matching result with an extra field, exact state echo and one next POST. Retain rejection of malformed inputs, conflicting completion or error fields and unsupported requests.
- **Status:** open
