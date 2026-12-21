# Portal screens

[Connections](interactive.md#connections-and-sign-out) separates
**Portal sessions**, **Direct applications** and **Backend connections**.
Check the portal at the top and the client on the decision. For each
connection, read the backend ID and name together. For example, on one
portal, `cloudflare/default` might provide `cf__search` while
`cloudflare/work` provides `office__docs`. Names can point at the same
destination. Neither the name nor the prefix verifies which account you
selected. If the label is **Unknown**, check the provider.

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

| Route and action | Screen and illustration | Captures |
|---|---|---|
| Open `/connections`, then complete Entra sign-in | Harbor overview with sessions before and after redemption, or no sessions. Inlet when a direct application can be selected. Confirm selection to continue. | 04, 05, 08, 15, 27, 33 |
| Inspect a named backend on the overview | Harbor or inlet with connection, account, requested and granted scopes, pending sign-in, approval and expiry details. Mist when the catalog is degraded. Unavailable grants have no controls. | 08, 16, 17, 19–21, 24, 25, 34 |
| Start at `/authorize`, return through `/signin-entra` or its configured suffix and, for shared returns, `/entra/resume`. Direct applications start by posting selection to `/connections`. | Review access for the verified client. Successive backend steps alternate a blue crossing toward the bridge and a violet return crossing. Connect, reuse, keep, skip, withdraw or replace as offered. | 01, 02, 06, 09, 30 |
| Submit `/connections/backend`, follow provider navigation when needed, then arrive at `/connections/complete/<receipt>` | Next step or final review. Shared backend returns pass through `/backend/resume`. A declined or failed attempt is included in the result. | 02, 03, 11, 23, 31, 35 |
| Complete direct selection or the last direct backend step | Arrival at the lighthouse. List tools again in the client. | 07, 29 |
| Review the proxy request with zero or more backends, then post `/finish` | Voyage to the village. Finish returns the authorization code to the registered client. Cancel follows the existing OAuth response. | 03, 11, 14, 23, 31, 35 |
| Cancel a backend step or submit a management action to `/connections/backend` | Sunset receipt for cancellation, local removal, accepted provider revocation or unavailable revocation. Completed changes remain. | 10, 12, 26, 28, 32 |
| Sign out by posting to `/connections` | Dusk receipt for the selected session. | 13 |
| Encounter an expired or stale form or a failed return where recovery is rendered | Mist and a restart instruction. The portal can link to Connections. The dedicated callback origin instructs the user to restart in the client. | 18, 22 |

Redirect-only setup, challenge, confirmation, provider and protocol
responses remain redirects or status responses. The gateway adds no page
to the handoff. A failed operation can still return a bare HTTP error.

## Static and animated artwork

This revision ships the original static SVG scenes and the Rive web
runtime. **Portal Rive playback is pending an authorized export.** The
restricted callback host embeds its own recovery SVG with short,
nonce-protected CSS motion only when motion is allowed. It needs no
scripts, traffic to the portal, new routes or portal identity.

The host embeds [the assets](../src/Hosts/MCPGateway.Portal.Host/Assets)
at build time. Keep `/art/` available on interactive portal origins only.
Use the normal gateway ingress and preserve the content types, CSP,
cache and referrer headers. The pages use system fonts. The portal
allows same-origin styles, images, scripts and fetches, plus WebAssembly
compilation. Static resources contain no flow identifiers. Forms send at
most the origin as a referrer so the browser can supply a verifiable POST
Origin. Individual artwork requests suppress referrers. Provider
navigations remain separate.

With the export present, `scene.js` starts the four-second Sail state
machine for the current artboard, leaving the SVG in place beneath it.
The loader supplies local WASM bytes and disables CDN fallback. Reduced
motion, disabled scripts, download failures and initialization failures
leave the decisions, status text and server forms available. The art
never handles clicks or submits forms.

## Source, rights and export

[harbor.py](../artwork/harbor.py) is the maintained source for nine
original vector compositions, their layers and keyframes. The sailboat
mark is a separate original SVG. There are no imported stock assets,
fonts, scripts, customer data or provider logos. The project uses the
Rive CLI SVG importer to generate a single RML project. Run from the
checkout root with Python 3 and Rive CLI 1.12.0.

```sh
python3 artwork/harbor.py
rive artwork/build/harbor --artboard=channel
```

The first command regenerates the checked-in fallback SVGs and the
ignored `artwork/build/harbor` project, verifies it and compares local
renders at frames 0 and 150 of every scene. Inspect the movement of the
boat, tide, clouds and sun. The second command opens the selected
artboard. Repeat with harbor, inlet, crossing, voyage, arrival, sunset,
mist and dusk. These are authoring previews only.

The bundled `rive.js` and `rive.wasm` are unchanged files from
[`@rive-app/canvas-lite` 2.61.0](https://www.npmjs.com/package/@rive-app/canvas-lite/v/2.61.0).
The [MIT notice](../src/Hosts/MCPGateway.Portal.Host/Assets/rive-license.txt)
from [Rive](https://github.com/rive-app/rive-wasm/blob/master/LICENSE)
permits redistribution of the runtime with the notice. Preserve it in
the image. The npm tarball integrity is
`sha512-D7NYMZNxf0XGXyttJ2Auv49moge+Hy9FoEcvSliZeiaOCp2zR19mj5qb0cYwhI/kJJy63o5/YRea2lBT96cbYw==`.
To verify, use `npm pack --ignore-scripts @rive-app/canvas-lite@2.61.0`
in an empty temporary directory and compare the two files byte for byte.

The runtime license does not establish a right to publish from a Rive
workspace. CLI 1.12.0 keeps preview builds in memory. Its bundled
`rive docs publishing` and the [export instructions](https://rive.app/docs/cli/getting-started#exporting-your-project)
require an authenticated publishing session for disk output. This
script-free project needs no bytecode signature. Still, the CLI can
create a workspace, apply a watermark or consume publishing credits.
Before export, obtain explicit authorization for the account and
workspace, confirm Editor access and check the applicable
[publishing terms](https://rive.app/pricing) and distribution rights.
Record the applicable terms and any watermark for the actual export.

Only after that authorization, use **one local export** for all nine
artboards. No web hosting or editor push is needed.

```sh
rive artwork/build/harbor --publish=local --output-dir="$PWD/src/Hosts/MCPGateway.Portal.Host/Assets"
test -s src/Hosts/MCPGateway.Portal.Host/Assets/harbor.riv
```

Inspect the output and any changes under the ignored build directory.
Include only the verified `harbor.riv` in the asset bundle. Rebuild the
solution and image and run the checks below. Verify visible frame
changes for every artboard, first paint, final frame, static fallback
and motion preference changes. A preview or a successful runtime load
alone cannot verify the exported artwork.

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
motion, disabled scripts, broken requests and failed initialization.
Check text contrast against the backgrounds, Tab order, readable action
scope and the two separate Cloudflare connections. Exercise cancellation,
relisting, sharing, stale forms, changed approvals, mixed results,
revocation and sign-out across replicas.

For a separate **packaged HTTPS** test, build the stock release target
on the same Docker engine as the Linux test runner. The runner needs
host networking and the Docker socket for Testcontainers. Choose a fresh
local tag and keep the normal working directory inside the runner.

```sh
docker build -t gateway-m15-portal:local .
MCPGATEWAY_TEST_PORTAL_IMAGE=gateway-m15-portal:local \
  dotnet test --solution MCPGateway.slnx -c Release --no-build \
  --filter-method '*PortalArtLoadsLocalRuntimeAndFinishesAcrossSharedReturn'
docker image rm gateway-m15-portal:local
```

The test uses the local image without pulling. A controlled replica
handles the synthetic identity provider and code redemption. The stock
image receives `/entra/resume`, serves the UI and assets over pinned
loopback HTTPS and handles Finish and logout. The test checks browser
requests, referrers and diagnostics. Without the export it independently
initializes the actual JS and WASM. With the export it checks for the
scene loader, a changing canvas frame and return to the static view on
reduced motion. Check the browser network panel for local, query-free
assets only and verify provider redirects separately.
