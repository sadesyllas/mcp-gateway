# Deliver the portal image

## Docker only

Use Docker with [Compose supporting `!override`](https://docs.docker.com/reference/compose-file/merge/) (tested with 5.8.1). On Colima,
select the local Docker context first. Run these commands from the checkout
root in a POSIX shell. Pick a **new disposable project**. Never reuse a
private project name or attach existing volumes. Build access is needed for
base images, NuGet and Alpine packages. The running project has an internal
network, no published ports and no external provider traffic.

```sh
export COMPOSE_PROJECT_NAME=mcpgateway-disposable-01
delivery_compose() {
  docker compose -f compose.yaml -f compose.disposable.yaml "$@"
}
delivery_compose up --build --wait
delivery_compose exec -T portal dotnet MCPGateway.Portal.Host.dll --validate
delivery_compose run --rm --build --no-deps -T probe
delivery_compose up --wait --no-deps --scale portal=2 portal
delivery_compose ps
```

The fixtures container creates separate volumes for PostgreSQL, application
files, JSON and the public development leaf. Its successful exit is expected.
A single unprivileged portal starts first and migrates both stores. Validation
prints two [Cloudflare returns](cloudflare.md), the graph fingerprint and
`MCPGateway configuration valid`. The probe verifies both TLS names without
installing host trust. It uses the canonical resource
`https://cloudflare-mcp.mcpgateway.test/mcp`, supplies the numeric loopback
client redirect `http://127.0.0.1:38081/return` and follows the one-use return
to portal confirmation. It stops before Entra. The two portal containers
should both become healthy.

The [portal file](../deploy/graph/portals/cloudflare-mcp.json) maps the same
[Cloudflare definition](../config/examples/cloudflare/cloudflare.json) twice.
The default connection exposes the permitted `cf` tools. The independent
`work` connection exposes only `work_cf__docs`. Edit the example in a working
copy before creating volumes. The one-time initializer preserves its
existing volumes on restart. To reset this synthetic project, including
after an interrupted setup or the 30-day fixture certificate expiry, discard
**only its own** containers, images and volumes and repeat the commands.

```sh
delivery_compose --profile checks down --volumes --rmi local
unset COMPOSE_PROJECT_NAME
```

## Live Compose

Use the [private live procedure](local-https.md#private-local-environment)
for file preparation, project selection, DNS and trust. With direct Compose,
use the startup, tunnel and stop commands below throughout. The launcher's
`up --deployment` can replace a pinned release and drop previous certificates.
Its `down --deployment` discards the database.
The separate controlled metadata test target substitutes
Entra only in the synthetic tests. Never ship that target. The Docker-only
stack above, private deployment and OpenShift all use the final `portal`
stage. Build once and promote the same digest for an actual release.

For direct Compose operation with **already provisioned** files, use a fresh
project or the exact saved project ID. Set `COMPOSE_PROJECT_NAME`,
`MCPGATEWAY_LOCAL_DIR`, `MCPGATEWAY_CONFIG_DIR`, `MCPGATEWAY_SECRET_DIR`
and `MCPGATEWAY_TLS_DIR` explicitly to the private [project and absolute
paths](local-https.md#private-local-environment). Set `LOCAL_UID` to the
nonzero numeric owner of the 0600 files. Keep client secrets outside all
mounts. Supply the portal graph, `entra_proxy_secret`, `oauth_database`,
both OAuth PFX files, `postgres_password` and the separate TLS `portal.pfx`.
For a new local database the connection must match the initialized database,
login and password at service `postgres`. Keep the initialized PostgreSQL
volume and original password across restarts. Additional fixed or provider
secrets need [explicit file mounts](local-https.md). Use only one launcher
at a time. Export these settings in the terminal running Compose. Use the
default Colima profile for the commands below.

Choose the files **before** validation and startup. For a certificate
overlap insert `-f compose.rotation.yaml` after `-f compose.deployment.yaml`
and keep it for every command until retirement. To use the promoted release
in either Compose project, export `MCPGATEWAY_IMAGE` with the exact
`registry/repository@sha256:…` reference and insert
`-f compose.release.yaml` **last** before `"$@"` in the corresponding
function. This removes the portal build definition. Run `config -q` and
`pull portal` through that function first. Omit `--build` for the pinned
live portal. Keep the fixture build for the disposable profile.

```sh
live_compose() {
  docker --context colima compose -f compose.yaml -f compose.https.yaml -f compose.deployment.yaml "$@"
}
live_compose config -q
live_compose run --build --rm --no-deps -T portal --validate
live_compose up --build --wait
live_compose ps
```

### Reach the running release on Colima

Leave Docker ports unpublished. Use a Mac with `socat`, a free port 18443
and permission to [execute commands in the selected container](https://docs.docker.com/reference/cli/docker/container/exec/).
Kestrel sees connections from container loopback. Verify the host
does not trust loopback as a forwarding proxy. The direct TLS override in `compose.https.yaml` explicitly sets an empty
`TrustedProxies` list. If trust must change, follow [offline publication](grant-storage.md#publish-a-change)
before proceeding.

In the same terminal, list running replicas. The example selects the first ID. Change `1p` to `2p` for the
second. Stop if the ID is empty, the project, replica or image is wrong,
the portal is unhealthy or any expected read-only mount is absent.
During overlap check both `oauth_signing_previous.pfx` and
`oauth_encryption_previous.pfx`.

```sh
live_compose ps --status running --no-trunc --format '{{.Name}} {{.ID}}' portal
portal=$(live_compose ps --status running --no-trunc -q portal | sed -n '1p')
docker --context colima inspect --format '{{.Name}} {{.Config.Image}} {{.State.Health.Status}}{{range .Mounts}}{{println}}{{.Destination}} writable={{.RW}}{{end}}' "$portal"
docker --context colima exec "$portal" which nc
```

Expect `/usr/bin/nc` in the shipped image. Run this foreground relay as
your own user. It opens one byte stream per connection to Kestrel on 8443
and leaves TLS intact. If it exits or cannot bind, stop and check the port.

```sh
socat TCP4-LISTEN:18443,bind=127.0.0.1,reuseaddr,fork \
  "EXEC:docker --context colima exec -i $portal nc 127.0.0.1 8443"
```

In another terminal set `MCPGATEWAY_TLS_DIR` to the same TLS directory.
Check for just one listener on `127.0.0.1:18443`. Verify both names with the
matching public leaf, preserving the original HTTPS URLs, Host and SNI.

```sh
lsof -nP -iTCP:18443 -sTCP:LISTEN
host=cloudflare-mcp.mcpgateway.test
curl -q --noproxy '*' --cacert "$MCPGATEWAY_TLS_DIR/portal.crt" \
  --connect-to "$host:443:127.0.0.1:18443" --max-time 10 -fsS "https://$host/health/ready"
host=auth.mcpgateway.test
curl -q --noproxy '*' --cacert "$MCPGATEWAY_TLS_DIR/portal.crt" \
  --connect-to "$host:443:127.0.0.1:18443" --max-time 10 -sS -o /dev/null -w '%{http_code}\n' "https://$host/signin-entra"
```

Expect `MCPGateway ready` and HTTP 400 for the return without state.
With matching local DNS and trust already in place, ordinary clients can
use just the [port 443 relay command](local-https.md#enable-ordinary-mac-clients-on-port-443).
Keep this portal running and skip the controlled startup and installer.
Stop the port 443 relay first. Close the 18443 tunnel with **Ctrl+C**
in its terminal. Repeat `lsof` and expect no
listener. `live_compose ps` should still show the same healthy services.
Use `live_compose stop` only if you also want to stop services and retain
the database. For an unchanged stopped deployment, `live_compose start --wait`
resumes those containers. Reselect the running container before reopening
the tunnel, especially after a restart or rotation.

## OpenShift

Use an isolated namespace with an enforced NetworkPolicy, an approved
[External Secrets Operator](https://external-secrets.io/latest/api/externalsecret/)
serving the v1 CRDs, and a dedicated writable PostgreSQL database with
verified server TLS. Supply a protected, tested backup, login privileges
for [both EF histories](grant-storage.md) and capacity for the
[shared pool, replica locks and housekeeping](capacity.md).
Manage PostgreSQL, Vault, registry credentials, ingress certificates,
DNS and external registrations outside the application.

1. Prepare a private release copy of the [root Kustomization](../kustomization.yaml).
   Replace the synthetic IDs, registrations, policy, addresses and exact
   proxy IPs. Its four JSON sources match Docker. Include every additional
   file in the generator and its projected `items`. The rendered immutable
   ConfigMap has a content suffix. Replace the image in
   [portal.yaml](../deploy/openshift/portal.yaml) with the promoted
   `registry/repository@sha256:…` digest. Record the expected graph fingerprint
   by validating the complete intended files independently of the cluster
   projection, with this image and credentials mounted read-only.
2. Configure [Vault Kubernetes authentication](https://external-secrets.io/latest/provider/hashicorp-vault/)
   in [vault.yaml](../deploy/openshift/vault.yaml). Bind role `mcpgateway`
   to the exact namespace, service account `mcpgateway-vault` and audience
   `vault`. Grant just read access to `secret/data/mcpgateway/portal` on
   KV v2. Ensure the operator can request the token and trusts the Vault
   server certificate. The portal uses a different account with automount
   disabled. Restrict permission to use these accounts, create pods, read
   Secrets or change synchronization. Require Secret encryption at rest.
3. Populate the referenced KV version securely. All four references pin
   the same version. Never commit values, send them as arguments, print
   Secret YAML or include them in logs. The deployment mounts only the
   synchronized files. Neither application nor maintenance Job calls Vault.

| Vault property | Mounted under `SecretDirectory` | Format |
| --- | --- | --- |
| proxy | entra_proxy_secret | Proxy application secret |
| database | oauth_database | Npgsql connection for both stores, `SSL Mode=VerifyFull` with trusted CA and matching DNS |
| signing | oauth_signing.pfx | Base64 of passwordless RSA PKCS#12, decoded by the operator |
| encryption | oauth_encryption.pfx | Separate PKCS#12 in the same format, also wraps the shared key ring |

For private PostgreSQL roots, separately project the trusted CA and set
`Root Certificate` to that file in the connection. The two 0440 projected
volumes use `ConfigDirectory=/etc/mcpgateway/graph` and
`SecretDirectory=/var/run/mcpgateway/credentials`. Verify the SCC assigns
an [arbitrary non-root UID](https://docs.redhat.com/en/documentation/openshift_container_platform/4.18/html/images/creating-images)
and permits group read through the projected volume group. No writable home
is required. Only the small in-memory `/tmp` mount is writable. Missing
synchronized files block mounting. Invalid inputs fail validation and
readiness. Do not relax permissions to repair a projection.

### Ingress and callbacks

Configure both DNS records to the designated router and ensure its default
certificate covers **both** authorities. Replace both Route hosts and graph
origins together for production. Register the exact proxy Web redirect
`https://auth.mcpgateway.test/signin-entra` for the local example. In the
production registration use the configured callback host. The Cloudflare
return on that same host is `/signin-backend` when response `iss` is
advertised. Otherwise use the issuer-specific suffix from `--validate`
for the shipped explicit issuer or [compute it after discovery](interactive.md#shared-backend-return)
if your configuration omits the issuer.
Changing a provider return requires [registration cutover](grant-storage.md#registration-cutover).
Keep portal issuers, MCP URLs and client redirects separate. Carry the
original paths and query through without rewriting. The dedicated host also
needs `/entra/setup`, `/entra/challenge`, `/backend/setup` and
`/backend/challenge`. The application rejects other paths there. Confirm and
resume on the initiating portal.

The separate [ingress Kustomization](../deploy/openshift/ingress/kustomization.yaml)
uses [edge TLS Routes](https://docs.redhat.com/en/documentation/openshift_container_platform/4.22/html/ingress_and_load_balancing/routes)
with HTTP disabled and no affinity. The router-to-pod hop carries sensitive
data over HTTP. Require isolated, encrypted cluster networking on that hop.
If that boundary cannot be secured, do not expose this example. Restrict
Service and pod access to the selected router, including review of additive
policies, host networking, node traffic, SNAT and port-forward privileges.
Keep egress limited to trusted DNS, authorized endpoints, telemetry and
PostgreSQL. [Disable sensitive access logs](telemetry.md) at every hop,
including failed redirects. Disable automatic transport retries.

Observe source IPs on the pod side using network flow metadata during a
synthetic probe through every router replica. Match the IPs to dedicated
ingress peers and check the namespace and pod labels against the policy.
**Do not omit proxy settings on exposed listeners.** With every source
unset, any peer can supply a configured host and claim HTTPS.
Use [explicit trust](configuration.md#ingress) and restrict listener access.
Replace `192.0.2.10` in [the portal environment](../deploy/openshift/portal.yaml)
with the first exact stable address in `TrustedProxies__0`. Add consecutive
indexed environment variables for additional peers. Keep validation,
maintenance and service environments identical.
Revalidate on router changes. Never trust a shared node or client range.
Require the router to replace incoming forwarding headers with a single
correct scheme and authority or preserve Host and remove forwarded host.
Verify actual behavior for your router version. A route annotation alone
does not establish this boundary.

### Stage with traffic closed

Use a verified namespace and a trusted release copy. Stop other reconcilers
including autoscaling. During upgrades follow [Change a deployment](#change-a-deployment)
**before applying any new objects**. The first Kustomization intentionally
starts at zero replicas. The second adds the Service and Routes only after
the database, configuration and replicas pass checks. Applying the first
again scales the deployment down. Expect downtime.

```sh
oc kustomize . > release.yaml
oc kustomize deploy/openshift/ingress > edge.yaml
oc apply --dry-run=server -f release.yaml
oc apply --dry-run=server -f edge.yaml
oc apply -f release.yaml
oc wait --for=condition=Ready secretstore/portal-vault --timeout=2m
oc wait --for=condition=Ready externalsecret/mcpgateway-v1 --timeout=2m
```

Check the rendered names, source versions, file list, target Secret ownership,
successful synchronization and expected registry digest. Protect release
files containing private topology. With the Deployment drained, emit a
one-off Job from its actual pod specification. These shell functions stop
on generation failure, Job failure or timeout. Use the same namespace for
all commands. Inspect only the sanitized Job output. Verify the Job succeeded
and its pod terminated before continuing. Retain the Job name for diagnostics
and remove the completed Job after recording the outcome.

```sh
maintenance_job() {
  manifest=$(oc get deployment/mcpgateway -o json |
    python3 scripts/maintenance_job.py "$@") || return 1
  job=$(printf '%s' "$manifest" | oc create -f - -o name) || return 1
  printf '%s\n' "$job"
  oc wait --for=condition=complete "$job" --timeout=10m || return 1
  oc logs "$job"
}
maintenance_job --validate
```

Compare `Graph` to the independently validated release. A timeout does
not prove maintenance stopped. Keep traffic closed and check for remaining
workers. Do not retry apply blindly. With a fresh database or unchanged
upgrade graph, start one replica for automatic migrations. For a binding
change on an already migrated database, complete publication first.

```sh
oc scale deployment/mcpgateway --replicas=1
oc rollout status deployment/mcpgateway --timeout=6m
oc exec deployment/mcpgateway -- wget -qO- http://127.0.0.1:8080/health/ready
```

Expect `MCPGateway ready`. Check the [migration histories](grant-storage.md#mapping-changes)
and accepted generation on the designated primary. Require the
[offline retirement query](grant-storage.md#named-connection-cutover)
when upgrading a portal-bound database. Check unrelated sessions and key
continuity. Verify release digest and file modes on each pod using `id`
and `stat` without reading credentials. Scale to two and confirm both are
ready. Expose the Service and Routes behind a **closed upstream traffic
gate**, test via restricted probes, then admit traffic.

```sh
oc scale deployment/mcpgateway --replicas=2
oc rollout status deployment/mcpgateway --timeout=6m
oc apply -f edge.yaml
```

Verify both TLS names, Service port 8080 to named port `http`, liveness
`/health/live`, readiness `/health/ready` and shutdown. Test discovery on
the canonical portal with client-supplied wrong forwarding headers. Expect
the configured resource in both normal and forged-header requests. A wrong
Origin must give 403. The dedicated host must refuse `/mcp` and discovery
with 404. Missing-state provider returns should fail with 400 on the callback
host and 404 on the portal. Verify ordinary clients cannot reach pod ports
directly. Confirm suspended clients must reconnect where intended. Verify
shared sign-in, discovery and a permitted read through each replica before
opening the gate. If any check fails, keep it closed.

## Verify access after a change

Validate the complete intended graph independently. Compare the release
and mounted `Graph` values before starting a replica or applying cleanup.
An omitted file can still leave valid JSON. Check the primary identity,
key ring and both migration histories. Keep traffic closed for binding
changes and follow [Change a deployment](#change-a-deployment).
Use the following expectations to verify one ready replica before scaling
out. Repeat on the second replica before reopening ingress.

| Edit | Expected result |
|---|---|
| Unchanged restart, equivalent omitted or explicit default connection, or [application label](configuration.md#direct-application-names) only | Restart without cleanup. Even if the file fingerprint changes, authorization revisions, approvals, pending reviews and deadlines stay the same. |
| Add or reorder mappings | Publish offline. Start discovery and review again. Unchanged approvals and selections survive. New OAuth mappings need separate consent from each direct application and proxy client. |
| Change prefix, effective tool rules or choice eligibility | Publish offline. Relist from page one. Verify old cursors and affected continuations fail. Renew approval for changed access. An ineligible selection must clear without fallback. |
| Remove a proxy client or change the portal origin or proxy application | Publish offline. Verify affected codes and references fail and unchanged client bindings still work. Reinstating an ID must never restore retired approvals or sessions. |
| Change a shared backend destination or incompatible provider registration | Publish offline. Check every dependent portal for loss of old credentials and approvals before reconnecting. No request should use old credentials at the new destination. |

For a [reproducible controlled test](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.Redeployment.cs),
start with header tools on X and an approved `alpha/default` on west.
Add alpha to X, approve independently and add a selectable beta on X.
Create `beta/personal`. After reordering, remove alpha from X and then
beta, leaving header tools only. Sign-out still works and discovery no
longer creates direct requests on X. Restore both mappings through a new
publication. X must approve alpha again and reconnect beta. West retains
alpha throughout. Test direct, proxy and workload calls before relisting
and compare actual tools and outbound credentials against approved scopes
using synthetic fixtures. Never log live credentials.

The [Docker delivery check](../tests/deployment/delivery.py) uses a retained
disposable volume to compare mounted and intended graphs, restart after a
label edit, remove and restore mappings, verify a fresh preview and repeat
publication. Its HTTPS probe stops before external sign-in. OpenShift checks
validate rendered resources and maintenance Jobs offline. Verify actual
ingress and access separately on your cluster.

## Change a deployment

1. Preserve a protected backup. Independently validate the complete target
   graph, including both returns, clients, trust, scopes and connection
   names. Record `Graph` as `expected` and separately verify each secret
   version. Recreate causes an outage and does not by itself fence old
   processes. Disable restarts and other writers. Close the upstream gate,
   remove the existing Routes and Service using the **previous** edge
   manifest, let requests drain, then scale to zero. Wait for old pods and
   Jobs to exit. Allow the 65-second shutdown budget inside the 80-second
   termination grace. In Compose stop only the portal with PostgreSQL up.
2. Before moving between binary generations, give the successor an
   independently provisioned nonsuperuser login. Do not give old deployments
   access to its files. Block all former writers at the network and database,
   including poolers, alternate credentials and the old primary. For each
   retired dedicated login, disable login, drain or terminate any remaining
   sessions and transfer required ownership and privileges in the dedicated
   database. Audit memberships, inherited roles, prepared transactions and
   database DDL separately. For example, as the database administrator, with
   a dedicated owner and an already provisioned successor, run the following SQL.

```sql
ALTER ROLE gateway_a NOLOGIN;
REASSIGN OWNED BY gateway_a TO gateway_b;
```

   Use only roles dedicated to this database. [Reassignment](https://www.postgresql.org/docs/18/sql-reassign-owned.html) can affect shared
   objects too. Verify database identity independently and run the read-only
   gate from a sole administrative connection on the writable primary.

```sh
psql -X -v retired=gateway_a -v successor=gateway_b -f scripts/check-cutover.sql
```

   Stop on any failure. The check rejects an enabled retired login, live
   client sessions, prepared transactions or an unusable primary. It cannot
   rule out a future reconnect by another identity. Keep fences in place and
   prove the retired principal cannot log in. Pre-publication binaries do not
   participate in the current advisory lock. Never let them use the new
   database login. In local development, replace an older shared superuser
   login setup with dedicated database ownership before relying on this gate.

3. For an older database, first [stage](#stage-with-traffic-closed) one
   isolated replica with the complete original bindings, matching keys
   and successor login. It migrates both schemas. Portal-bound ownership
   requires [offline reconnect](grant-storage.md#named-connection-cutover),
   even for the implicit default connection. Previous grants, approvals,
   leases and in-flight backend work cannot be reused. Preserve unrelated
   sessions, registration compatibility and the protected key ring. Verify
   both histories and migration-specific checks before moving on. Drain
   this replica again before publishing a different graph.
4. Stage new projections at zero replicas. Validate again. For any binding
   change, including proxy trust, portal removal or final detach, follow
   [offline publication](grant-storage.md#publish-a-change). Pass the
   independent Graph value, inspect counts, then set `receipt` to the
   returned receipt only after confirming the plan. Run each step separately.

```sh
maintenance_job --cleanup-preview "$expected"
maintenance_job --cleanup-apply "$expected" "$receipt"
maintenance_job --cleanup-preview "$expected"
```

   For Compose substitute `live_compose run --rm --no-deps -T portal`
   for `maintenance_job`. Require the published-primary query and no
   outstanding retirements before [starting one replica](#stage-with-traffic-closed).
   After interruption repeat preview for the **same target**. Never clear
   a pending marker or run a down migration. Roll back only to a compatible
   binary. Reverting configuration is a new drained publication and cannot
   revive removed access. Do not use a backup as a configuration rollback.

### Rotate credentials

Create a complete new Vault version. Pin every remote reference to it
and change both the ExternalSecret and target Secret names, plus the
Deployment volume reference, to unused versioned names. `CreatedOnce`
and immutable Secrets deliberately require a new name. Re-render and
verify the new synchronization. For proxy rotation provision overlap at
Entra and retire the previous secret only after verifying fresh sign-in.
For database login turnover use the fence above. Validate with the
successor connection and ensure no application uses a stale pooled login.

For OAuth key rotation use a new pair with later expiry. During overlap
add two additional properties to that same Vault version holding the
previous Base64 files. Copy both PFX mappings in the ExternalSecret,
using `signing_previous` and `encryption_previous` as properties. In
both the additional mappings and the projected Secret items, use
`oauth_signing_previous.pfx` and `oauth_encryption_previous.pfx` as keys
and filenames. Keep Base64 decoding. In Compose use the rotation overlay
instead. Restart consistently after drain, check retained and new sessions,
grants and revocation on both replicas. Do not retire a previous encryption
certificate while any Data Protection key still needs it. The loader
accepts one previous pair and requires valid certificates. Plan rewrapping
before expiry or the next rotation. If continuity cannot be proven, use
offline invalidation and require fresh sign-in, reconnect and consent.
Remove superseded volumes and synchronization resources only when safe.
Changing a mounted file alone does not reload running replicas.

### Cleanup and disaster recovery

[Scheduled cleanup](grant-storage.md#idle-cleanup) runs in each interactive
replica even while idle. Check failures, lag and backlog for both stores.
After [final detach](grant-storage.md#disable-the-last-interactive-portal)
run the same preview and apply pair periodically with the direct graph,
database and keys retained for maintenance. Serving direct-only processes
can omit these files and the database. Review provider permissions,
registrations and backup retention separately.

After possible data loss close traffic and fence **all** writers. Restore
into isolation. Recheck roles and former writer fences, migrate offline
if needed and follow [database recovery](grant-storage.md#recovery).
Run `psql -X -v ON_ERROR_STOP=1 -f scripts/invalidate-restored-state.sql`
on the designated isolated primary. Require the final `invalidated`
result to be true. Never resume stale approvals or reuse a preview receipt.
Verify current credentials, graph, generation and publication. Start one
replica, prove former sessions and grants are unusable and require fresh
authorization before scaling out and reopening.

## Verification boundary

From the repository root, `python3 -B tests/deployment/render.py` uses
`kubectl kustomize` and Ruby YAML locally to check resource references,
secret mapping, volumes, Routes, probes and Job construction.
`python3 -B tests/deployment/delivery.py` includes those checks and
exercises the ordinary image with isolated synthetic volumes on Docker.
It rehearses login turnover, upgrade, rotation, forwarding, scheduled
cleanup, graph publication, portal removal, final detach and separate
database restore. It removes its own project and images. The [source
suite](../README.md#verify-from-source) exercises actual protected tokens,
shared grants, stale writers and interrupted recovery.

These are offline contract checks and local container tests. Cluster API
admission, Vault synchronization, SCC and NetworkPolicy enforcement, router
behavior, trusted DNS, external sign-in and real client acceptance require
separate live verification.
