# Backend grant storage

An OAuth-enabled deployment uses the existing
`oauth_database` file and [protected PostgreSQL key ring](interactive.md#shared-state-and-rollout).
Keep the same portal secret mounts in Compose and OpenShift. Empty catalogs
and direct-only deployments need no additional secrets. The storage adapter
alone does not enable provider sign-in.

## Provision and migrate

Use one dedicated database on a writable PostgreSQL primary. Keep application
and primary clocks synchronized. In deployment require authenticated TLS
(`SSL Mode=VerifyFull` with the primary's DNS name and trusted CA), restrict
network and database access to the portal and administrators, and encrypt
disks and backups. Never send reads to a lagging replica. The disposable
Compose network and synthetic credentials are for local testing only.

Run [validation](configuration.md#validate-a-deployment), drain older replicas,
then start one new replica before scaling out. The existing OAuth migration
and key ring remain in the default schema. The separate
[grant migrations](../src/Libraries/MCPGateway.Grants/Migrations) run at
startup and keep their own history in `backend_auth`. The database login
needs schema creation and migration privileges during setup, and read and
write access to both sets of tables. Restrict other users' schema privileges.
Readiness checks the required tables. Inspect migration failures and
dependency telemetry before reopening traffic.

### Registration cutover

Before upgrading from portal-specific provider callbacks, close ingress,
drain all writers and fence old binaries. Start one new replica with the
complete graph. Migration `20261220010000_RegistrationBinding` clears
`backend_auth.grants` (including permissions and leases), `logins` and
`registrations`. Old records cannot prove which registration issued their
credentials. Check this migration in `backend_auth."__EFMigrationsHistory"`
and verify retirement at the [named connection cutover](#named-connection-cutover)
before opening traffic. Pending
wizard work loses its mapping revision. Users must reconnect and consent
again. OpenIddict sessions and the protected key ring survive. Never restore
old credential rows or mix readers. Roll back configuration only on a host
supporting the new registration format.

### Named connection cutover

Upgrade every interactive database offline, even if the configuration uses
only shorthand or no backend currently has grants. A direct-only graph does
not migrate a detached database. Apply these steps before reattachment.

1. Validate the complete graph, including both callback origins and the
   intended [connection names](configuration.md#portal-mappings). Take a
   protected backup. Close ingress, drain requests, stop all old replicas
   and jobs, disable automatic restarts and fence old database writers.
   Never mix binaries. The new table names also prevent older grant readers
   from silently using the new data.
2. Start one isolated new replica on the designated writable primary.
   Migration `20261220084651_NamedConnections` transactionally clears grants,
   approvals, leases, logins, continuations and mapping revisions. It renames
   the grant and mapping tables. Fresh revisions invalidate pending browser
   interactions and direct requests. The new protection purpose rejects
   legacy payloads. No accounts are merged. Compatible shared registrations,
   OpenIddict sessions and keys remain. Provider-side permissions are unchanged.
3. Before allowing requests, require readiness, check the selected graph
   and require this query to return true on the same primary.

```sql
SELECT NOT pg_is_in_recovery() AND current_setting('transaction_read_only') = 'off'
    AND EXISTS (SELECT FROM backend_auth."__EFMigrationsHistory"
                WHERE "MigrationId" = '20261220084651_NamedConnections')
    AND to_regclass('backend_auth.grants') IS NULL
    AND to_regclass('backend_auth.mappings') IS NULL
    AND EXISTS (SELECT FROM backend_auth.named_mappings WHERE "Id" LIKE 'portal:%')
    AND NOT EXISTS (SELECT FROM backend_auth.named_grants)
    AND NOT EXISTS (SELECT FROM backend_auth.logins)
    AND NOT EXISTS (SELECT FROM backend_auth.continuations) AS retired;
```

4. Verify a surviving session can list without seeing the former managed
   tools. Confirm an old pending login cannot resume. Add identical replicas
   and reopen only after these checks. Users reconnect once per name and
   approve each portal and client. Later restarts retain new connections.
   The empty-table check applies before the first reconnect only.

On interruption, leave traffic closed. A failure during migration rolls
back its changes, so legacy credentials can still exist. Fix the cause
and restart that one isolated replica. A committed migration is recorded
and skips retirement on restart. Never edit migration history to retry.
Down migration is unsupported. Roll back configuration or binary only to
a version supporting this storage and consent model. For a restored
pre-cutover database, migrate it in isolation first, stop the replica,
then follow [recovery](#recovery) before opening any access. Never restore
a backup to regain prior credentials or resume an old fleet.

## Mapping changes

Use a dedicated primary for one complete configuration. A fresh interactive
store records its initial bindings at startup. An unchanged deployment or
an edit outside these bindings, such as a retention interval adjustment,
can start normally. Ordinary startup refuses a different binding set.
Validation only inspects the mounted files.

For an upgrade from named storage, drain first. Start one isolated replica
with the **original complete configuration**, keys and primary before making
changes. Check readiness and the two retention migrations
(`20261220123621_Retention` in the default history and
`20261220123622_Retention` in `backend_auth`). Older portal-bound stores
require the [named connection cutover](#named-connection-cutover) first.
Use only binaries that enforce the new publication checks afterwards.

The database stores opaque revisions for portals, clients, assignments,
shared connection slots and provider registrations. Changing the ordered
wizard, its trust or clients retires pending browser work. A prefix, tool
policy or trust change requires fresh consent on the affected assignment.
Adding, removing or changing [tool hooks](configuration.md#http-hooks-for-tool-calls)
changes every assignment of that backend. Publish offline, retire old
continuations and approvals, and review each affected mapping again.
The hook-only change preserves the underlying provider grants.
Removing one client's binding retires its codes, sessions and approvals.
Other clients and portals can still use their continuously assigned grants.
After the final assignment of a given backend and name is removed, all its
owners must reconnect. Restoring an old configuration allocates fresh
revisions for retired bindings. It cannot restore access.

### Switch to derived prefixes

Publish offline when moving from one configured prefix per selectable
mapping to derived prefixes, even when the JSON change looks equivalent.
The cutover retires pending wizard work on those portals. Keep the same
ingress trust and compare the complete bindings, including each client's
policy and effective tool list. For a backend with code `issue`, consider
the following cases.

| Old prefix | Saved connection | New prefix | Effect with otherwise equivalent bindings |
| --- | --- | --- | --- |
| `issue` | `default` | `issue` | The selection and approvals stay in place. |
| `work_issue` | `work` | `work_issue` | The selection and approvals stay in place, including when the old prefix was an explicit override. |
| `issue` | `work` | `work_issue` | The selection stays in place. Each client needs fresh consent and old continuation handles cannot resume. |

Only a matching previous binding can preserve access. If the previous
override cannot be matched to the backend code or a saved eligible
selection, expect to select and approve again. If two old choices for
one user on the same portal would expose the same prefix ignoring case,
only a unique unchanged choice stays selected. Otherwise both selections
and their approvals end. The gateway never chooses a replacement account.
Reachable compatible grants keep their original deadlines.

Compare `removedSelections`, `removedPermissions` and `retiredGrants` in
the preview before applying. Check lists and calls for each affected client
after publication. Keep old and new hosts separate. Publish a rollback as
another change with compatible binaries. It cannot revive retired access.

### Publish a change

1. Validate an immutable, complete **intended** graph independently of the
   deployment mount. Check every expected portal, client, policy, backend
   and secret version. Save the `Graph` value as `expected`. This fingerprint
   covers the named JSON documents, effective proxy mode and normalized addresses, and host
   pruning age, including settings outside the protected bindings. It excludes mounted credentials. Never derive it
   from a suspected partial mount. Use the same binary for all steps.
2. Close ingress, drain requests, stop all replicas and jobs, disable
   automatic restarts and fence old writers, including earlier binaries.
   Verify the designated primary independently and retain a protected
   backup. Hosts hold one extra unpooled PostgreSQL session each. Maintenance
   requires the corresponding exclusive advisory lock and a writable primary.
   Neither check establishes that a promoted or restored copy is current.
3. With the new graph, existing key ring and matching secret files mounted
   read-only, run the preview. Check exit status, inspect the counts, and
   copy the `Receipt` value into `receipt` only if the plan is intended.
   It binds acknowledgement to the graph, effective registration slots,
   database identity and accepted generation. Stop on any discrepancy.
   Use the service's complete host settings and environment in every step,
   including [proxy trust](configuration.md#ingress). For direct HTTPS,
   explicitly configure `TrustedProxies` as `[]` in the host file or set
   `export TrustedProxies='[]'` for validation, publication and startup.
   Omitting the setting from all sources trusts every immediate peer.

```sh
dotnet MCPGateway.Portal.Host.dll --validate --ConfigDirectory "$intended" --SecretDirectory "$secrets"
# After draining, check the deployed graph against the independent Graph value.
dotnet MCPGateway.Portal.Host.dll --cleanup-preview "$expected" --ConfigDirectory "$config" --SecretDirectory "$secrets"
# After checking counts and receipt, apply on the same primary.
dotnet MCPGateway.Portal.Host.dll --cleanup-apply "$expected" "$receipt" --ConfigDirectory "$config" --SecretDirectory "$secrets"
```

With Compose, use the same project, mounts and image as the deployment.
Keep PostgreSQL running. Replace `dotnet MCPGateway.Portal.Host.dll` with
`docker compose run --rm --no-deps -T portal` and use the container paths.
For local HTTPS see the [launcher commands](local-https.md#change-an-existing-private-deployment).

Preview uses a read-only snapshot. Apply commits a pending marker, then
rechecks and retires local state in batches of at most 100 records per
table. No provider is contacted. Revocation and later deletion are
separate counts. An existing grant can lose several permissions. Deadlines
passing between commands can change the totals. A successful apply publishes
the revisions and advances the generation, invalidating the receipt.
Verify success on the same primary and repeat preview. Expect no outstanding
retirements, apart from newly eligible expirations.

```sql
SELECT NOT pg_is_in_recovery() AND pending IS NULL AND accepted IS NOT NULL AS published
FROM backend_auth.deployment;
```

Require one true result. Start one replica with this graph, check readiness
and test retained access and removed bindings before scaling out and
reopening ingress. Restart pending login and relist tools after cutover.
If interrupted, keep traffic closed. Release conflicting maintenance or
repair mounts, then repeat preview and apply for **the same target**.
A pending publication blocks startup and other targets. Never clear the
marker manually or restore an older database for rollback. To revert
configuration, complete the cutover and publish the previous graph as a
new change. Follow [recovery](#recovery) on possible data loss.

For grants that record the owner's tenant, publication checks both fixed
and selectable mappings for a compatible backend, connection name and
delegated tenant. A workload rule cannot keep a user's grant alive.
For example, if X drops `alpha/default` and only west retains it, serving
tenant B alone, tenant A's users must reconnect when X restores the
mapping. Tenant B's unchanged approvals and deadlines survive. If west
also serves tenant A, its users can reuse their grants on X after fresh
consent. For older grants without a recorded tenant, publication cannot
infer tenant exclusion and keeps compatible slots.

Older grants may lack name tags. Continuous permission revisions or a
successful owner lookup under the original bindings can establish ownership
without saving user-entered names in clear text. If an unresolved legacy grant could be
affected, keep the original deployment until its owner opens the connection
or the grant expires, then preview again. Never infer ownership from a lack
of approvals. Legacy sessions require a continuous client binding. Untagged
one-use state loses authority through the original revision checks and is
swept on expiry. Cancellation records survive until their deadlines.

### Check direct requests and approvals after publication

A direct request is a protected, one-use `Interactions` row tied to the
user, calling application and portal wizard revision. Labels do not enter
that revision. A label-only restart preserves the handle and its original
deadline. Check the label again at review time. Adding, removing or
reordering mappings changes the wizard revision. Check
`obsoleteInteractions` and `obsoleteLogins`, including pending requests
and reservations. Old handles and forms must fail on both replicas.

Check `removedPermissions`, `removedSelections` and `retiredGrants`
separately. A connection can retain its original generation and deadline
after one portal loses access. Verify actual calls on every affected portal
using the [deployment checks](deployment.md#verify-access-after-a-change).
Removing a portal's last OAuth **backend mapping** leaves its portal
sessions usable. Disabling the last interactive **portal** requires the
separate procedure below.

### Disable the last interactive portal

Before switching to direct-only traffic, run **both** offline steps using
the complete intended direct graph. Keep `oauth_database`, both OAuth PFX
files and any required previous certificates mounted for maintenance.
Preserve the previous `callbackOrigin` explicitly to retain compatible
registrations for trusted definitions that remain configured. The former
SQL-only detach procedure is obsolete.

Direct-only startup and operation need no PostgreSQL connection. Schedule
later offline sweeps of the detached database with a fresh preview and
apply using the accepted direct graph. Publish the interactive graph again
before reattaching. Users must sign in, reconnect and approve again.
Housekeeping does not revoke grants or remove registrations at providers.
Review them there separately. Apply your retention and disposal policy to
backups, which can still contain old credentials. Explicit disconnect still
attempts provider revocation.

For direct-only deployments with shared cursor keys, allow two minutes
after draining to expire outstanding cursors before restoring earlier rules.
Never roll back data to restore a mapping. Follow the recovery procedure
below after any possible loss of acknowledged changes.

## Lifecycle

`backend_auth.registrations` stores a protected client ID and generation per
backend ID, bound to configured trust, endpoints, OAuth client credentials
and the exact redirect. Portals and replicas share compatible registrations.
Separate backend IDs always use independent records. One stale discovery
cannot overwrite a newer generation. Replacing or losing a registration
invalidates pending logins and grants derived from it, even if a new client
has the same public ID. No refresh or revocation registers a new client.
Removing an assignment alone preserves a compatible registration. At
publication, removing the backend definition or changing provider trust retires
the obsolete registration. Keep the mounted secret consistent
across replicas. Rotate it during a drained cutover and reconnect. A concurrent
first login may need to restart after registration completes. A failed
registration claim expires after one minute. Discovery checks the accepted
deployment before claiming and again when storing the result. A pending
cutover or newer generation fences delayed discovery, including the first
registration. No database lock spans the provider request. Successful registrations survive grant cleanup and portal
logout. The offline recovery script clears them with the protected keys.
Review obsolete registrations at the provider when changing deployments.

For client-assisted calls, `backend_auth.continuations` stores only the digest
of a random handle, the expiry, opaque binding and a protected payload. Only the replica
that consumes the row may proceed. Restore invalidation clears these rows too.

Each delegated principal (Entra environment, principal kind, tenant and
object ID), backend ID and exact connection name owns one opaque row in
`backend_auth.named_grants`. Portals share its registration, credentials,
refresh lineage, version, lease and deadlines. Separate protected fields
hold the grant and approvals. An approval binds the generation, account,
scopes, portal assignment revision and verified client kind and ID.
Fresh consent after removal assigns a new ID so an earlier cursor,
continuation or unsent lease cannot resume. Replacing the account or scopes starts a new generation and
invalidates other approvals. A transaction in `backend_auth.logins` lasts
at most ten minutes, bounded by the initiating caller's expiry and any
shorter remaining grant lifetime. A single-use receipt replaces its verifier
during provider exchange. Denial and provider failure retire that receipt.

### Concurrent browser actions

Each tab uses independent one-use forms. Browser actions that update both
schemas use one short PostgreSQL transaction. Pending client kind and ID
stay inside each protected login payload.
The protected form records the approvals and pending clients displayed per
portal. Under the connection lock, removal rechecks the affected set for
one client, one portal or all portals. Replacement repeats that check after
provider I/O, excluding its own receipt. A new consent ID or pending client
in scope prevents the change. Expired and cancelled attempts drop out.
Disconnect and replacement also compare the displayed credential version,
including at the final replacement write. After rotation, reopen the page and
confirm the current impact. **Keep** only reads the live grant and compares
its generation and this client’s consent ID. Rotation can preserve both.
Replacing the connection or withdrawing and granting access again cannot
make an old Keep valid.

After the final write, the portal checks the later of the primary and local
clocks against the earliest applicable deadline. This covers the caller,
browser session, interaction, provider login, original grant storage TTL
and replacement credentials, even when the transaction has already staged
a deletion. The replacement, cancellation cutoff and browser result commit
together. Expiry rolls back changes in both schemas and prevents the
redirect, sign-out or provider revocation.

The sole exception is the [shared Entra return](interactive.md#expired-entra-handoff).
If the caller's access expires while PostgreSQL inserts the authenticated
handoff into `Interactions`, the protected row can commit with its original
deadline already past. The callback host may send HTTP 302 to
`/entra/resume`, where every replica returns HTTP 400 before the wizard
opens. The expired row grants no access and starts no session or backend
login. Existing sessions, grants and permissions stay unchanged. The
callback remains consumed. Start a fresh sign-in.

After a management removal commits, the portal can show a refreshed
[dashboard](portal.md#screen-inventory). The original visit still governs
the user, portal and expiry. Each grant read releases its lock independently.
The portal dates new one-use forms from the refreshed view so the removal
cutoff still blocks the old forms. A separate transaction stages the new
forms and rechecks the original visit against logout and expiry after the
last write. Failure discards the dashboard and leaves the removal intact.

With a [shared callback origin](interactive.md#shared-backend-return),
Connect stores the original login deadline in the protected handoff.
It includes any shorter lifetime of the existing grant. Each later request
consumes its incoming handle once, then stages the next handle in a new
transaction. The portal checks both handles' deadlines and cancellation
before committing. On expiry it rolls back the new backend handoff and
withholds the redirect. The incoming handle stays consumed. No lock spans
a browser redirect.

The provider exchange consumes the verifier before making the request.
If the callback then fails, the portal lets the transaction roll back before
starting a separate cleanup attempt with a one-second budget. A conditional
delete matches the owner, login ID and exact protected claim. It can remove
that attempt after expiry without changing any other sign-in or approval.
If storage remains unavailable, the claim can appear pending until expiry.
The verifier stays consumed and the gateway never retries the exchange.

Withdrawal removes one client's approval, cancels its earlier
forms and deletes its pending replacements by an opaque prefix scoped to
that connection and client. A late provider reply cannot restore access.
Portal removal cancels this portal's attempts and approvals for this
connection. Disconnect deletes the shared grant, approvals and pending logins
across every portal
before attempting provider revocation outside the transaction. Sign-out
revokes the selected authorization and its tokens, cancels pending logins
and direct requests on that portal, and preserves independent grants. The OAuth
`Interactions` table holds a cancellation cutoff for at most one interaction
lifetime of authority. This fences forms even during discovery and first
login when no grant exists. Old forms lose authority immediately. Drain
older replicas and restart pending visits when upgrading.

The gateway orders database work as follows.

- Approving or replacing an already selected name locks only that named
  connection. Fixed mappings use the same connection lock.
- Choosing a different name or making the first selection locks that
  owner's mapping first, then the target connection. Only creation takes
  an additional owner and backend quota lock before counting slots.
  A switch then tries the previous grant row without waiting. If busy,
  restart the review. This avoids opposing switches waiting on each other.
  Provider sign-in runs between the reservation and completion transactions.
- Each grant write stages changes, then tries a shared guard for
  this user on this portal and checks expiry and all applicable cancellation
  cutoffs. The connection lock remains held through commit. If sign-out has
  the exclusive guard or cancellation won, the entire change rolls back.
- Finish stages a new authorization and code independently of grant work.
  It takes the same shared guard and rechecks the pending interaction before
  committing and returning the code. A winning sign-out prevents issuance.
  A completed login is a distinct session until selected for sign-out.
- Sign-out takes the exclusive guard on this portal for this user. It revokes
  the selected authorization before its tokens. It cancels pending logins
  without acquiring each grant lock. A busy login row can abort sign-out
  with HTTP 503. That transaction rolls back ticket consumption too.
- Redemption serializes uses of the same code. It takes a shared row lock on
  the still-valid authorization before updating tokens and checks the
  deadlines again before returning the reference. If redemption wins,
  sign-out also revokes the new reference. Otherwise redemption fails.

No provider request runs under these locks. Runtime pool acquisition and
database commands are bounded as described in the [capacity guide](capacity.md).
Reload Connections or restart authorization after an interrupted action.
A stale or consumed form cannot be replayed. Check current status before
confirming a new change.

### Expiry and refresh

The session ends after `backendSession.maxDuration` (24 hours by default). A successful
credential write resets `backendSession.storageTtl` (the session cap by default), subject to
the original deadline, known provider expiry and access expiry when refresh
is impossible. Reads, approvals and refresh leases do not reset it. Credentials
require validated access expiry. Expired state immediately loses authority.
Each replica removes up to 100 expired rows per table per pass, every minute
or after one second while [backlog remains](telemetry.md). The protected lease carries a random
fence and a durable marker set just before writing the refresh form. Takeover
of an unmarked lease can proceed. A marked lease with no committed outcome
requires reconnection. Neither a late response nor a late authorization
failure can change a newer version. A refused access token is retired only
if the credential version still matches.

Each [on-demand refresh](interactive.md#refresh-and-recovery) claims a
30-second lease capped by caller authority and the grant's current storage
deadline. After connection setup, the form writer verifies ownership and
authority on the primary and commits the marker. It checks cancellation
and expiry again before handing over the form. No transaction or lock
spans network I/O with the provider. Contenders wait within their own request budgets
and reread from the primary. An owner that loses its lease also checks for
a winning refresh of the same approved generation. It cannot adopt a new
connection or resubmit its own exchange. Only a successful fenced credential write
advances the version and storage interval. A live owner can release its
lease after a clear transient rejection or if it can prove the transport
never started writing the refresh form. After cancellation the owner allows
up to one second for a conditional release. This adds no time to provider
or tool requests. An unmarked lease can expire naturally if cleanup fails.
If the owner crashes, replicas
must rely on the durable dispatch marker. After a lost database
acknowledgement, the next request reads authoritative state and never
repeats an uncertain rotation.

Preserve the key ring and wrapping certificates through
[rotation](interactive.md#shared-state-and-rollout). Drain before changing
destination, identity, lifetime or trust settings. Purge affected grants and
pending logins before any rollback that might restore old access. Keep
credentials, database parameters and payloads out of traces, logs and
support bundles.

## Idle cleanup

Each interactive replica sweeps both stores at startup and once a minute,
or after one second while work remains. It locks up to 100 rows per table
at a time, skips busy rows and retries on a later pass. It removes expired
grants, pending logins, continuations and browser state, including elapsed
cancellation fences. Registration claims abandoned for over a minute are
eligible too. A lost claim cannot publish a delayed provider response.

After the [minimum age](configuration.md#database-retention), expired or
revoked tokens and codes can be pruned. A redeemed code remains while a
live token in the family could still be revoked on replay. Cleanup removes
orphaned authorizations after the same minimum age, then applications
absent from every interactive portal once all references are gone. It never
prunes the key ring, migration history or external provider records.
Arrange any audit retention separately.

## Recovery

A live interactive host keeps a dedicated session with a shared publication
lock. Before opening runtime connections to either store it checks that
session and the accepted deployment generation. If the session is lost,
the replica discards stale connectors in its runtime pool and reacquires
the shared lock. It must confirm the same generation with no pending
publication before becoming ready or resuming database work. The check
never repeats a provider request. Direct-only deployments need no lock.

After a routine interruption with no data loss, confirm readiness and
test reference access on every replica. If publication ran while a replica
was disconnected, keep that replica out of service. Complete any pending
publication and restart with the accepted configuration, even if the new
graph matches the previous one. Always fence disconnected replicas before
maintenance. Their missing locks alone cannot prove a drain.

If a restore or failover could have lost acknowledged changes, keep traffic
closed. Stop all writers and fence the former primary. Restore in isolation.
Verify that the target is the designated writable primary. A successful
health probe alone cannot establish that the restored state is current.

For database-wide uncertainty, treat all sessions and grants as affected.
The [offline recovery script](../scripts/invalidate-restored-state.sql)
**permanently deletes** all grants, approvals, leases, pending transactions,
portal tokens, codes, authorizations and Data Protection keys in this database.
It expects both schemas with the default OAuth table locations. Retain a
protected offline backup for incident investigation. With an administrative
connection to the isolated target, run

```sh
psql -X -v ON_ERROR_STOP=1 -f scripts/invalidate-restored-state.sql
```

Require a successful exit and `invalidated = t` on the authoritative primary.
The script also rotates database identity and generation to invalidate
previous acknowledgements. Publish the verified current graph offline if
the restored binding set differs.
If verification fails, keep traffic closed. Check the client registrations,
policy, mounts and signing credentials against current configuration. Restart
every replica so none can use cached keys. Check readiness and confirm a
previous reference, authorization code and login state fail. Reopen only
after those checks pass. Require fresh authorization and consent. Never
restore older keys or data over a serving installation.

## Verification

After a Release build, use the [source test environment](../README.md#verify-from-source)
on Linux with Docker and a Playwright browser. Run each targeted command
from the repository root. The tests create disposable PostgreSQL databases,
use synthetic keys and exercise the recovery script only against an isolated
restore. The full suite in the README runs without filters.

```sh
dotnet test --solution MCPGateway.slnx --configuration Release --no-build --filter-method '*Grant*'
dotnet test --solution MCPGateway.slnx --configuration Release --no-build --filter-method '*Cleanup*'
dotnet test --solution MCPGateway.slnx --configuration Release --no-build --filter-method '*Refresh*'
dotnet test --solution MCPGateway.slnx --configuration Release --no-build --filter-method '*BrowserIsolation*'
dotnet test --solution MCPGateway.slnx --configuration Release --no-build --filter-method '*BrowserDeadline*'
```

[GrantTests](../tests/MCPGateway.Portal.Host.Tests/GrantTests.cs) covers
isolation, expiry, concurrent changes and retention.
[OAuthTests.Grants](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.Grants.cs)
covers migration, readiness, key rotation and stale backups across replicas.
The grant filter also includes the four [shared registration cases](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.SharedBackend.cs)
and the stalled connection browser test. The next two commands exercise
[publication and idle cleanup](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.Cleanup.cs)
and [controlled rotation and recovery](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.Refresh.cs)
across two replicas, including dropped replies, takeover, revocation and
continuation expiry. The last two repeat the [isolation checks](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.BrowserIsolation.cs),
including the stalled connection, and [deadline checks](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.BrowserDeadlines.cs).
They hold PostgreSQL rows and inserts, inspect actual waits and exercise
sign-out, issuance, redemption and concurrent changes to the same account.

For [local HTTPS on Colima](local-https.md), run the synthetic profiles
individually from the repository root with loopback port 18443 available.

```sh
tests/compose-smoke.sh
python3 tests/https/smoke.py
python3 tests/https/deployment_smoke.py
```

## Upgrade for user-managed connections

Local HTTPS installations still using former addresses must first finish
the [pinned address transition](local-https.md#prepare-a-compatible-rollback).
Then [upgrade storage](local-https.md#upgrade-storage-after-the-address-transition)
on the graph published at the new addresses.

Drain and fence older binaries first. If your graph predates the new layout,
perform this storage upgrade with the original graph at `8711cea` before
[reauthoring](configuration.md#reauthor-an-existing-graph). Start one isolated
replica of the compatible host with the **original complete graph** to apply `20261221184542_UserChoices` in
`backend_auth`. Verify readiness and the migration history before changing
any mappings. The additive migration preserves fixed approvals. The first
startup records the configured fixed names alongside their assignment
hashes. These administrator names are visible to database administrators.
An older grant has no owner directory. When publishing a change, the
adapter retains a configured-name hint for that grant until replacement
or expiry. This lets its owner locate a retained account after the last
fixed mapping disappears. Keep the existing precautions for ambiguous
legacy grants. Never use a user's choice of name as proof of ownership.

If interrupted, keep ingress closed. Resolve the cause and retry the
same startup with the unchanged graph and protection keys. A failed
migration rolls back its schema changes. If migration completed before
interruption, the startup can still finish registering fixed names.
The [populated upgrade test](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.ChoiceUpgrade.cs)
checks that the earlier record shape, approvals, tool filters and
deadlines survive this procedure. It also checks that changing a fixed
assignment to a selectable one requires fresh consent for that mapping.

Follow [offline publication](#publish-a-change) to change a selection
policy, reserved names, creation limit or mapping. An eligibility change
retires the portal's pending forms and sign-ins. Check `obsoleteLogins`,
`removedSelections`, `removedPermissions` and `retiredGrants` separately.
A removed mapping retires its selections and approvals. An unchanged
mapping keeps still-eligible selections even when creation is disabled
or the cap falls. Changing effective tool access or the prefix creates
a new approval binding. A reachable grant can still be selected with fresh
consent. Removing its last eligible mapping retires the grant as well.
After interruption complete the same pending publication. Roll back only
by publishing a graph with compatible current binaries. Do not downgrade
the schema or restore access from a backup.

A protected grant stores its user-entered name, creation origin and
selection stamps indexed by assignment revision. The opaque owner and
backend directory is a lookup hint. Every candidate must also match
the original owner key and trust binding. Each approval has its own ID.
Switching atomically removes approvals and pending sign-ins on the previous
assignment, changes its stamp and approves the initiating client.
Switching back cannot restore old approvals, cursors or continuations.
Disconnect and expiry remove the preference with its grant. Logout
leaves saved choices intact.

A new sign-in reserves the name and a slot in its one-use login row.
The short write transaction serializes competing creations for that owner
and backend on the primary. It releases locks before provider navigation
or exchange. The final transaction checks the displayed impact, prior
version, eligibility, capacity and reservation again. Failed, denied and
cancelled exchanges retire their claims. Abandoned sign-ins occupy
capacity only until their deadline, at most ten minutes. Expired rows
count as inactive immediately, regardless of cleanup lag. The existing
[restore procedure](#recovery) clears both grants and logins, including
all choices and reservations.
