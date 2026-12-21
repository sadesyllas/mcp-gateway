# Upgrade to MCPGateway

This rename applies to the version with shared Entra and backend returns
(M11d). It changes the solution to `MCPGateway.slnx`, the application and
assembly prefix to `MCPGateway` and the default Compose name to `mcp-gateway`.
Keep the checkout wherever it is. You can rename its top folder later.

## Preserve an existing installation

1. Record your installation path, Compose project, mounts and PostgreSQL volume
   before changing the checkout. Use `docker compose ls -a` and the private
   `project` files. Take a consistent backup with the original keys.
   Drain traffic and stop old application writers. For Compose, stop just
   the portal with `docker compose -p "$project" stop portal` using the
   recorded project name. Leave PostgreSQL and its container in place.
   **Never use down, remove containers or renew anonymous volumes to upgrade.**
   The local PostgreSQL image uses an anonymous volume. Removing the
   container breaks the association even if the data still exists.
2. Keep the existing graph, secrets, TLS and trust markers, Entra tenant and
   application IDs, Application ID URIs, client registrations, resources,
   hostnames and exact redirects. The two local `mcpkoskino.test` names
   are registered addresses. Other deployments retain their own domains.
   Preserve existing OpenShift Secret, ConfigMap, Vault and mount references.
   The new names in the [example](openshift-mounts.yaml) are for fresh installs.
3. Validate with the [local launcher](local-https.md#select-the-installation)
   or [host](configuration.md#validate-a-deployment). Start one renamed
   replica with the original PostgreSQL primary, signing and encryption
   certificates. Verify readiness, a still-valid session and an approved
   backend before scaling out. If anything is missing, stop and check the
   selected installation, project, mounts, volume and keys. Roll back by
   draining the new writers and starting the previous binary against the
   same state. Do not initialize a replacement database or restore a stale
   backup as a shortcut. See [restore precautions](grant-storage.md).
4. Update health text checks to `MCPGateway live` and `MCPGateway ready`.
   Update client display checks and [telemetry](telemetry.md) filters.
   Existing client aliases can stay in place. New dynamic registrations
   send `MCPGateway` as the display name. Compatible registrations are reused.

The internal Data Protection application discriminator remains `MCPKoskino`
to keep protected records usable across replicas. New session cookies use
`__Host-mcpgateway.`. On unchanged origins the previous `__Host-koskino.`
prefix still identifies a session for logout after fresh authentication.
Both use the same portal, resource, registration, identity, subject,
revision and expiry checks. Duplicate copies offer one sign-out action.
Successful logout expires the submitted copies and revokes that session. Protection
purposes, key ring, default schema, `backend_auth` and both EF migration
histories stay in place. No database reset, permission changes, new lifetime
or reconnect is part of this rename. The earlier
[registration cutover](grant-storage.md#registration-cutover) and the later
[named connection cutover](grant-storage.md#named-connection-cutover)
have separate upgrade requirements. When upgrading directly to this version,
perform that offline cutover before reopening traffic.

## HTTPS profiles

Run `scripts/local_https.py home`. An explicit absolute `MCPGATEWAY_HOME_DIR`
selects the installation. Otherwise a sole `~/.mcpkoskino` is reused for
both private and controlled profiles. Fresh installs use `~/.mcpgateway`.
If both roots exist, choose one explicitly before making changes.
For an independent private deployment you can instead supply both
`MCPGATEWAY_LOCAL_DIR` and `MCPGATEWAY_TLS_DIR`. Keep sources from different
installations separate.

The launcher accepts the previous `MCPKOSKINO_` prefix for the
[host paths](local-https.md#host-path-overrides). Each directory setting
wins over the default derived from its parent. If both spellings of a
setting are present they must agree. Empty paths fail. Keep the same
overrides for validation, startup and teardown. Use the launcher for these
checks. Raw Compose mount expressions prefer new, then old, then default.

Keep the stored `mcpkoskino-local-…` project IDs, even after moving the
checkout. New projects use `mcpgateway-local-…`. Never reconstruct an ID
from a folder name. If the project file is missing, restore the original.
The launcher checks the effective and default database mounts before it
creates an ID and refuses collisions with the controlled project. Only a
[deliberately new trial](local-https.md#host-path-overrides) using existing
database credentials needs the one-time `scripts/local_https.py new-project`
command. Never use it to recover a missing ID.

Use `scripts/local_https.py validate` then `scripts/local_https.py up --deployment`
for the private profile, or `scripts/local_https.py up` for the controlled one.
Run one profile at a time on port 18443. There is no need to run `migrate`,
reinstall trust, generate keys or save secrets again. The migration command
is only for [older private profiles](local-https.md#move-an-older-profile).
Only discard a disposable stack with the corresponding
[scoped teardown](local-https.md#stop-undo-and-renew).

## Direct Compose stack

Use `scripts/compose.py` from the [quick start](../README.md#start-with-docker-compose).
For an upgrade keep the existing password, search credential and port.
The launcher accepts either prefix for `POSTGRES_PASSWORD`, `SEARCH_TOKEN`
and `PORT`. Conflicting values stop it before Compose runs. Export settings
in the shell. The browser test separately prefers `MCPGATEWAY_BROWSER_CHANNEL`,
then `MCPKOSKINO_BROWSER_CHANNEL`, then `chrome`.

Select an existing stack with its recorded project name, especially after
moving the checkout. Check its configuration path and volume first.

```sh
docker compose ls -a
export COMPOSE_PROJECT_NAME="$project"
scripts/compose.py ps -a
scripts/compose.py up --build --wait
scripts/compose.py exec -T portal dotnet MCPGateway.Portal.Host.dll --validate
```

An explicit project name wins. Otherwise the launcher reuses a single project
whose Compose labels point to this exact `compose.yaml`. A conflicting
`mcp-koskino`, `mcp-gateway` or possible moved stack requires explicit
selection. A fresh stack defaults to `mcp-gateway`.

If a direct project has multiple Compose files, set `COMPOSE_PROJECT_NAME`
explicitly for every command, including validation and teardown. Keep the
original `compose.override.yaml` alongside `compose.yaml` when moving the
checkout. Compose loads its standard override automatically. For custom
files, repeat the complete list in order, for example
`scripts/compose.py -f compose.yaml -f custom.yaml ps`. Use the same
prefix with `up`, `exec` and `down`. The two known HTTPS configurations
use the separate local launcher and their own project files.

For raw Docker commands
use the current variable names and `docker compose -p "$project"` every
time. Raw commands skip the launcher's project and alias checks.
For disposal only, run `scripts/compose.py down --volumes --rmi local`
with the same selection.

The [dated client evidence](client-verification.md) reports names seen by
earlier binaries. Other legacy spellings in active files are the registered
local domains and the compatibility identifiers above, their tests and
upgrade instructions.

## Verification

The controlled upgrade used the M11d build from `a798d4e` with synthetic
Entra and OAuth providers on disposable PostgreSQL. The test stopped the
old hosts and started two MCPGateway replicas against the same primary,
graph and certificate files. It compared both migration histories,
the key ring, protected grants and permissions, registrations,
interactions, authorizations and tokens across startup. All matched.
The previously approved client called a tool and refreshed once with the
original deadline. Another client remained excluded. The old session
cookie allowed logout after fresh sign-in. Logout and client revocation
invalidated references across replicas.

A separate run resumed a pending shared Entra return and a backend callback
created by the old hosts. Wrong-browser requests and replays failed.
The backend exchanged the code once and reused the saved registration.
These checks used controlled providers. Live sign-in remains a separate
[client verification](client-verification.md) step.

For local regression checks, run the [Release suite](../README.md#verify-from-source),
`tests/compose-smoke.sh`, the [HTTPS checks](local-https.md) and
`python3 tests/https/deployment_smoke.py`. The latter starts with a
legacy project ID and directory variables, writes a disposable SQL row
and verifies the same row after restarting through the current variables.
