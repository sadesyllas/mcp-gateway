# Portal screens

[Connections](interactive.md#connections-and-sign-out) separates
**Portal sessions**, **Applications requesting access** and **Backend connections**.
Check the portal at the top and the client on the decision. For each
connection, read the backend ID and name together. For example, on one
portal, `cloudflare/default` might provide `cf__search` while
`cloudflare/work` provides `work_cf__docs`. Names can point at the same
destination. Neither the name nor the prefix verifies which account you
selected. If the label is **Unknown**, check the provider.

“Waiting for cli to finish signing in” means the portal is waiting for
the client to redeem its code. **Cancel sign-in** ends that request.
An active session offers **Sign out**. Either action also cancels all
your pending requests on that portal. Other sessions stay active.

**Applications requesting access** appears only when the portal has
OAuth backend mappings. A delegated application can appear after it
discovers the portal or lists tools. Match the entire ID to the one
your administrator supplied. A local name can appear above the ID.
Select an application you recognize and choose **Review access**.
This opens a separate decision for each connection and grants nothing.

If this section shows no requests, list tools in the application and
choose **reopen Connections**. This link opens a fresh `/connections`
visit. Do not refresh a sign-in return or resubmit a previous action.

Each overview card shows the connection, status, tool prefix and count of
approved clients on **this portal**. Open **Manage** by tap, click, Enter
or Space to check tools, account, endpoint, issuer, requested and granted
scopes, connection time and affected clients. The control still says
**Manage** when open. Each card opens independently. For discovery, compare
the trusted origin with the full sign-in issuer, including its path. Saved
connections show the issuer that granted access. If the issuer cannot be
verified for a new connection, skip it or cancel and try again later.

On both the dashboard and the wizard, choose **Remove portal access** or
**Disconnect everywhere** to review that action in a dialog. Focus starts
on the action and connection name. Even with zero approvals here, check
pending sign-ins and other portals before disconnecting. For a first
sign-in there is no saved credential to delete or revoke. Choose
**Cancel** or press Escape to return to the same control and continue.
Only the red button labeled with the action submits the change.

On **Review access**, expand **Manage connection** to see replacement,
removal of portal access and global disconnect when available. Tap, click or press
Enter or Space to open or close it. The choice for this client and
**Cancel** stay visible. For an approved client, choose **Keep access**
to preserve approval or **Revoke access** to withdraw it for this connection
across all of the client's sessions on this portal. Other clients keep access.

Read **Access across portals** before replacing or removing a connection.
Client approvals are counted per portal. Pending sign-ins are listed
separately. A client with an approval can also have a pending sign-in.
Withdrawing one client's permission affects that client's sessions.
Removing portal access affects all clients on this portal. Disconnecting
deletes the named connection for you everywhere. Signing out of a portal
session leaves backend connections in place.

On **Choose a connection**, check the mapping, prefix and tool list.
**Selected** tells you which name the portal remembers across your clients.
Review an eligible saved account or, if available, enter a new name and
choose **Review new connection**. Keep passwords and tokens out of names.
Confirm the client and account before signing in. Check the clients losing
access on **Switch from**. Only this mapping changes. Your other portals keep
their selections and approvals. A saved but unselected account can still use
a slot. Check **Connections** before disconnecting it.

## Connection glossary

A **connection** saves provider access under a name. An **approval** lets
one client use that connection on one portal. A pending **portal session**
becomes active when the client redeems its code. Signing out of that
session leaves saved connections and approvals in place.

| Choice | What changes |
|---|---|
| Allow and connect | Start provider sign-in. Success cancels other pending sign-ins for this named connection across portals. Check the clients listed above the button. |
| Keep access | **Kept access** confirms the existing approval for this client. It cannot restore revoked access. |
| Revoke access | **Revoked access** ends this client’s approval across its sessions on this portal and cancels its pending sign-ins for this connection. |
| Skip | **Skipped** leaves permissions unchanged. It does not grant access. |
| Remove portal access | All clients on this portal lose approval and pending sign-ins for this connection. The saved connection and other portals’ access remain. |
| Disconnect everywhere | Delete this named connection locally for every portal and client. Check the separate provider revocation result. |
| Allow and replace | After successful provider sign-in, replace the connection everywhere. Only this client on this portal has approval for the new connection. |
| Allow this client and sign in | Sign in separately for the new name. Success saves the selection for this mapping and approves the requesting client. |
| Switch and allow | Change this mapping to the reviewed account and retire its previous approvals and pending sign-ins. Other clients need fresh approval. |
| Switch, allow and sign in | Sign in separately for a new name. Success switches the mapping and approves this client. Denial keeps the previous account and approvals. |

## Screen inventory

The 53 numbered examples and nine additional views show variations of five designs. Each user
sees only the steps and outcomes that apply to their visit. External
provider prompts and the client's return page belong to those applications.

| Design | Route and action | Captures |
|---|---|---|
| Authorization wizard | Return from `/authorize` through `/signin-entra` or its configured suffix and, for shared returns, `/entra/resume`. A direct application starts by choosing **Review access** at `/connections`. Review each backend and submit a choice to `/connections/backend`. | 01, 02, 06, 09, 21b, 30 |
| Authorization wizard | Open the portal-only and global dialogs during direct review (06) and proxy review (30). **Cancel** or Escape returns to the current decision. | 06b, 06c, 30b, 30c |
| Authorization summary | After the last choice or a provider return via `/connections/complete/<receipt>`, review proxy access and submit Finish or Cancel to `/finish`. Shared backend returns pass through `/backend/resume`. Includes both connections, partial success, zero backends, refusal and replacement. | 03, 11, 14, 23, 31, 35 |
| Authorization summary | Complete direct review and list tools again in the client. | 07 |
| Connections dashboard | After sign-out and a direct listing, the empty portal still shows no application request. | 29 |
| Connections dashboard | Open `/connections` and complete Entra sign-in. Check pending or active sessions, choose a direct application and compare named connections. Includes empty and signed-out states. | 04, 05, 08, 15, 27, 33 |
| Connections dashboard | Open **Manage** on default (08b). Compare global disconnect for work (08c) with portal-only removal for default (08d). | 08b, 08c, 08d |
| Connections dashboard | Check refresh, expiry, a pending sign-in, degraded listing or unavailable grant information. Inspect long account labels and enlarged text. | 16, 17, 19–21, 24, 25, 34 |
| Action result on the connections dashboard | Submit removal or disconnect to `/connections/backend`. Review the confirmation and the refreshed cards. Provider revocation is unavailable on 10 and 26 and accepted on 32. Portal removal keeps the connection on 28. | 10, 26, 28, 32 |
| Action result | A completed removal outlives the authorized dashboard visit (10b). Cancel login at `/connections/backend` (12) or sign out at `/connections` (13). These results stand alone. | 10b, 12, 13 |
| Recovery | Restart after a stale form or failed return. The portal can link to Connections. The dedicated callback origin instructs the user to restart in the client. | 18, 22 |
| Authorization wizard | Choose a saved account or review a new name. Compare provider success, denial, direct approval at capacity, switch confirmation and the separate choice for the second backend. | 36, 38–46 |
| Recovery | Restart after an unavailable or reserved name. | 37 |
| Authorization summary | Finish a direct review with one approved and one skipped connection. | 47 |
| Connections dashboard | Compare the selected name and retained accounts for one mapping. Open each account’s details independently. | 48 |
| Authorization wizard | Review the current selection, enter another name, check the affected clients and sign in. Compare success with denial, or keep the current account. | 49–53 |

The dashboard confirmation stays below the page title and above the
sessions and application choices. Read the named status and the clients
in the confirmed scope. Compare the updated connection with other names.
If only the [standalone result](interactive.md#connections-and-sign-out)
is available, reopen Connections to check current access.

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
If assets fail, the forms and status text remain available. Native HTML
dialog commands (`commandfor`, `show-modal` and `close`) handle both
confirmations without scripts. If a removal button does not open a
dialog, use a current browser with these commands, such as a recent
Chrome or Chromium. Older browsers without command support cannot
submit the removal from these controls.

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

Inspect each 1280 and 390 pixel pair. Expect `cloudflare-mcp.mcpgateway.test`
in the portal header and the decision paths. On 21b and 30 also check
`west.example.org` in the impact list. Screen 22 is the restricted
`auth.mcpgateway.test` return and must omit the portal name. Compare the
screens with the interactive examples, including 200% text on 25 and
the links back to each variant. The checks also exercise 320 pixels,
long and markup-like provider labels, 200% root text, visible focus,
keyboard submission, accessible names, touch targets, wrapping, reduced
motion, disabled scripts, blocked style and image requests, and finite feedback.
Check text contrast against the backgrounds, Tab order, readable action
scope and the two separate Cloudflare connections. Exercise cancellation,
relisting, sharing, stale forms, changed approvals, mixed results,
revocation and sign-out across replicas.

Compare all automated captures with the table above, including the
dialogs on 06, 08 and 30, standalone variant on 10 and
first connection with pending sign-ins on 21b.
For individual discussion, use 01–11, 18 and
30. After feedback, try each journey end to end on desktop and mobile,
including informational states reached with separate scenario controls. Use
synthetic fixtures only. On 01 and 02 compare the primary control with
Skip. On 05 check the application ID under **Engineering desktop**.
Select it with the keyboard or by touch and choose **Review access**.
Compare the name and ID on 06 and 07. On 15 and 29 verify that listing
tools creates no application section or selection control. On 06 and 09 expand **Manage
connection** and compare the affected clients with the overview on 08.
On 08 open **Manage** for default, choose **Remove portal access**
and check both clients on 08d. Dismiss with Escape. Open **Manage** for
work and choose **Disconnect everywhere**. Check **Cancel** on 08c
leaves both cards open and both connections intact. Compare each dialog
during direct review on 06b and 06c and proxy review on 30b and 30c.
Of the two dialogs on 30, only global disconnect includes the other portal's pending sign-in.
On 09 choose **Revoke access** and skip work. Check **Revoked access**
for default and **Skipped** for work in the summary. On 11 **Kept access**
applies only to default. On 30 **Manage connection** is already open for
the capture. Check the other portal's pending sign-in before replacing.

Repeat these transitions at both widths. In the walkthrough use the
separate simulated events for client and provider activity.

- From 01, skip twice and finish. Both cards should be disconnected
  while the client waits to redeem its code.
- On 21, disconnect the pending attempt. Check **No saved credential to
  revoke**. Compare 21b with pending sign-ins on two portals. Skip keeps
  both attempts. A successful first sign-in ends both.
- From 30, replace, finish, redeem the code and select the new direct
  request. Check **Engineering desktop** and the full GUID in the selector
  and after choosing **Review access**. Verify `search/default`, the
  `find__` prefix, the search endpoint, `issues.read` scope and the read
  and search tools. Choose **Skip** and check the same name and GUID
  on **Review complete**.
- Complete direct review, then choose **Manage connections**. Confirm that
  the consumed selection is absent. List tools again in the application
  and choose **reopen Connections** to see a new request.
- On 36, review `default` for reuse on 43. Try creating `default` instead
  and check 37. Restart, enter `mynewone` and confirm independent sign-in
  on 38. Compare the decision for `beta` after success on 39 and denial
  on 44. Denial releases the slot.
- On 40, review `mynewone` at the limit. Approve this direct application
  on 45, skip `beta` on 46 and check the summary on 47.
- On 41, check both clients before switching to `default`. On 42,
  keep access to `beta`. The other portal retains its original approval
  for `default` and the direct application needs its own fresh approval.
- Repeat 41 → 42 and 40 → 45 → 46. On each second backend, choose
  **Cancel**. The cancellation summary must show the completed switch
  or approval for `alpha` exactly once. It must show no decision for
  `beta`. Cancel before approving anything to check the empty summary.
- On 49, review `default` to see the current approval on 53. Restart
  at 49, type `mynewone` and review the two clients on 50 before choosing
  **Switch, allow and sign in**. On 51, cancel the remaining review
  and choose **Manage connections**. Check **Selected mynewone** on 48.
  Expand **Manage** for both `alpha` accounts. The previous `default`
  stays available with its other portal’s approval. The new name has
  just one approval here. Repeat with the separate provider denial
  control on 50. Screen 52 confirms that no permissions changed.
- Repeat 49 → 50 → 51 with `projectY`. Cancel and open **Manage
  connections**. Check that the selection, guidance and dialogs on 48
  all name `projectY`.
- Start at 48 and confirm **Disconnect everywhere** for `alpha/mynewone`.
  Choose **List tools in app**, then **reopen Connections**. Select the
  application and choose **Review access**. Check that `mynewone`
  is absent, no name is selected and the slot is free.
- Restart at 48 and repeat with **Remove portal access**. The next
  review should show `mynewone` selected and the slot full. Choose
  **Review mynewone** and check both removal dialogs on 45. Neither
  should list `oauth:cli` as approved. After each removal, check that
  `alpha/default` on `west.example.org` and `beta/default` here still
  have their own approvals.

Inspect 22 for the static callback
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
