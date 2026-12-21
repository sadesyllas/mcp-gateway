# Portal screens

[Connections](interactive.md#connections-and-sign-out) separates
**Portal sessions**, **Direct applications** and **Backend connections**.
Check the portal at the top and the client on the decision. For each
connection, read the backend ID and name together. For example, on one
portal, `cloudflare/default` might provide `cf__search` while
`cloudflare/work` provides `office__docs`. Names can point at the same
destination. Neither the name nor the prefix verifies which account you
selected. If the label is **Unknown**, check the provider.

“Waiting for cli to finish signing in” means the portal is waiting for
the client to redeem its code. **Cancel sign-in** ends that request.
An active session offers **Sign out**. Either action also cancels all
your pending requests on that portal. Other sessions stay active.

On the overview, **Destination and scopes** expands in place by tap,
click, Enter or Space. It shows the endpoint, sign-in issuer, requested
scopes and any granted scopes and connection time. Account, tools and
affected clients remain visible. Consent shows the provider details up front.

On **Review access**, expand **Manage connection** to see replacement,
removal of portal access and global disconnect when available. Tap, click or press
Enter or Space to open or close it. The choice for this client and
**Cancel login** stay visible. The overview lists removal actions directly.

Read **Access across portals** before replacing or removing a connection.
Client approvals are counted per portal. Pending sign-ins are listed
separately. A client with an approval can also have a pending sign-in.
Withdrawing one client's permission affects that client's sessions.
Removing portal access affects all clients on this portal. Disconnecting
deletes the named connection for you everywhere. Signing out of a portal
session leaves backend connections in place.

## Screen inventory

The numbers identify reproducible browser captures. Several paths render
the same step. External provider prompts and the client's return page
belong to those applications.

| Route and action | Screen and interaction | Captures |
|---|---|---|
| Open `/connections`, then complete Entra sign-in | Dashboard with sessions before and after redemption, or no sessions. Select a direct application with a radio control, then confirm to continue. | 04, 05, 08, 15, 27, 33 |
| Inspect a named backend on the overview | Inspect the connection, account, requested and granted scopes, pending sign-in, approval and expiry details. A warning identifies a degraded catalog. Unavailable grants have no controls. | 08, 16, 17, 19–21, 24, 25, 34 |
| Start at `/authorize`, return through `/signin-entra` or its configured suffix and, for shared returns, `/entra/resume`. Direct applications start by posting selection to `/connections`. | Review access for the verified client. Numbered steps alternate teal and violet link icons. Focus the primary action to trace the proposed access. Connect, reuse, keep, skip, withdraw or replace as offered. | 01, 02, 06, 09, 30 |
| Submit `/connections/backend`, follow provider navigation when needed, then arrive at `/connections/complete/<receipt>` | Next step or final review. Shared backend returns pass through `/backend/resume`. A declined or failed attempt is included in the result. | 02, 03, 11, 23, 31, 35 |
| Complete direct selection or the last direct backend step | Direct application receipt with a return arrow. List tools again in the client. | 07, 29 |
| Review the proxy request with zero or more backends, then post `/finish` | A shield identifies the final review. Finish returns the authorization code to the registered client. Cancel follows the existing OAuth response. | 03, 11, 14, 23, 31, 35 |
| Cancel a backend step or submit a management action to `/connections/backend` | Separate receipts for cancellation, local removal, accepted provider revocation or unavailable revocation. Completed changes remain. | 10, 12, 26, 28, 32 |
| Sign out by posting to `/connections` | The exit icon and session receipt identify the completed sign-out. | 13 |
| Encounter an expired or stale form or a failed return where recovery is rendered | Start again. The portal can link to Connections. The dedicated callback origin instructs the user to restart in the client. | 18, 22 |

Redirect-only setup, challenge, confirmation, provider and protocol
responses remain redirects or status responses. The gateway adds no page
to the handoff. A failed operation can still return a bare HTTP error.

## What moves

On **Review access**, Tab to the primary button or hover over it. A brief
pulse traces the proposed path from the named client to the backend
connection. Skip and Cancel leave the arrow still. Focus a withdrawal,
replacement or removal action to highlight its scope. On a touch device,
tap a pending direct application to see its selection and focus cue.
Only select applications you recognize. Pressing a submit button can
take effect immediately.

On **Authorize MCPGateway**, focus **Finish** to trace the request from
the client through the portal. Each branch shows a connection approved
or kept during this login. Other results appear separately. For example,
a refused replacement leaves earlier permissions unchanged. If no backend
was approved or kept, the path ends at the portal. The summary records
the steps you completed. It cannot predict later changes in another tab.
Finish sends a code to the client, which must redeem it for session access.
Cancel leaves the diagram still and preserves completed changes.

Control highlights run once and end in under a second. Focus rings and
checked radio buttons remain visible. Set your system to reduce motion
for a static interface. All decisions use text and native HTML forms.
No JavaScript, downloaded fonts or animation runtime are needed.
If assets fail, the forms and status text remain available.

The original sources are the [stylesheet and SVG mark](../src/Hosts/MCPGateway.Portal.Host/Assets),
[step icons](../src/Libraries/MCPGateway.OAuth/PortalPage.cs) and
[inline connection path](../src/Libraries/MCPGateway.OAuth/ConnectionView.cs).
They use no third-party art or libraries. The host embeds only
`portal.css` and `mark.svg`. Serve these on the interactive portal at
`/art/portal.css` and `/art/mark.svg`. Both requests suppress referrers.
Preserve the origin checks, cache headers and Content Security Policy.
Pages allow same-origin styles and images. Scripts and scripted fetches
are blocked. Form pages use an origin-only referrer policy so the browser
can provide the POST Origin without forwarding callback paths or queries.

Recovery on the dedicated callback host is a static, self-contained
page with nonce-protected styling. Keep it restricted to its existing
routes. It requests no assets, exposes no portal identity and instructs
the user to restart in their client.

## Repeat the browser checks

Use the [source verification environment](../README.md#verify-from-source).
For the full set of captures, run the unfiltered suite with an absolute,
private output directory. The captures use disposable accounts. Only
browser pixels are written. Avoid saving browser state, forms, cookies,
URL traces or live provider content.

```sh
MCPGATEWAY_CAPTURES="$(mktemp -d)"
export MCPGATEWAY_CAPTURES
dotnet test --solution MCPGateway.slnx -c Release --no-build
printf '%s\n' "$MCPGATEWAY_CAPTURES"
```

Inspect each 1280 and 390 pixel pair. The checks also exercise 320 pixels,
long and markup-like provider labels, 200% root text, visible focus,
keyboard submission, accessible names, touch targets, wrapping, reduced
motion, disabled scripts, blocked style and image requests, and finite feedback.
Check text contrast against the backgrounds, Tab order, readable action
scope and the two separate Cloudflare connections. Exercise cancellation,
relisting, sharing, stale forms, changed approvals, mixed results,
revocation and sign-out across replicas.

For a walkthrough, compare each pair against the table above. Use
synthetic fixtures only. On 01 and 02 compare the primary control with
Skip. On 05 select a direct application. On 06 and 09 expand **Manage
connection** and compare the affected clients with the overview on 08.
On 30 the same disclosure is already open for the capture. Check the
other portal's pending sign-in before replacing. Inspect 22 for the static callback
exception. Use the actual controls with test accounts or a sandboxed
copy of the visible controls with identical CSS, no forms, hidden values
or navigation. Repeat with reduced motion. A screenshot cannot show the
timing or effect of interaction.

For a separate **packaged HTTPS** test, build the stock release target
on the same Docker engine as the Linux test runner. The runner needs
host networking and the Docker socket for Testcontainers. Choose a fresh
local tag and keep the normal working directory inside the runner.

```sh
docker build -t gateway-m15-portal:local .
MCPGATEWAY_TEST_PORTAL_IMAGE=gateway-m15-portal:local \
  dotnet test --solution MCPGateway.slnx -c Release --no-build \
  --filter-method '*PortalArtLoadsLocalControlsAndFinishesAcrossSharedReturn'
docker image rm gateway-m15-portal:local
```

The test uses the local image without pulling. A controlled replica
handles the synthetic identity provider and code redemption. The stock
image receives `/entra/resume`, serves the UI and assets over pinned
loopback HTTPS and handles Finish and logout. The test checks browser
requests, referrers, diagnostics, page policy, SVG loading, a visible
button highlight and return to rest. Obsolete asset URLs must return
HTTP 404. Confirm the only page resource requests are the two local,
query-free assets. Verify provider redirects separately.
