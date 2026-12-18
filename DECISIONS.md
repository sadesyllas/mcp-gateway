# MCPKoskino decision ledger

This ledger records decisions the coordinator makes on the user's behalf during non-interactive execution of all [milestones](MILESTONES.md). Each decision stays pending until the user reviews it.

| ID | Milestone | Question or ambiguity | Chosen action | Rationale and tradeoffs | User review |
|---|---|---|---|---|---|
| D001 | M1 | Which API permissions must be explicit? | Require trusted API audiences per portal, delegated requiredScopes and application anyRole in each applicable alternative. Optional filters can only narrow access. | This prevents broad default access and reuses policy fields at the cost of explicit setup. | Pending |
| D002 | M1 | Which origins and forwarding chains are trusted? | Require a canonical HTTPS origin per portal. Allow absent Origin or that same origin only. Trust one forwarded hop from exact immediate proxy IPs, with none trusted by default. Keep non-sensitive probes independent of portal selection. | This limits forged forwarding and cross-origin access. Operators must configure ingress explicitly. Multi-hop forwarding and cross-origin browser clients are unsupported initially. | Pending |
