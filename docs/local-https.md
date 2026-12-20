# Run the local HTTPS portal on macOS

The [synthetic example](../config/examples/local) serves one portal, `atlassian-mcp`,
with no backends. Its canonical MCP resource is
`https://atlassian-mcp.mcpkoskino.test/mcp`. The issuer is
`https://atlassian-mcp.mcpkoskino.test/` and the Entra web callback is
`https://auth.mcpkoskino.test/signin-entra`.
The operator registered this Web redirect on the proxy app. The
[supervised trial on 2026-12-20](cloudflare.md#supervised-verification-on-2026-12-20)
verified live Entra sign-in through it, return to the initiating client
and authenticated tool listing. The synthetic smoke check below stops
before live sign-in. The portal and callback host share a TLS listener
and have separate browser cookies.
Backend OAuth uses [separate paths](interactive.md#shared-backend-return)
on `auth.mcpkoskino.test`. With backend assignments,
`scripts/local_https.py validate` prints both candidate addresses per
backend without registering a client or contacting the provider. Select
the address matching the validated issuer metadata. Before upgrading
an existing stack, read the [registration cutover](grant-storage.md#registration-cutover).
The API requests use `api://<API-app-guid>/mcp.access`. Keep the HTTPS resource
in both the MCP authorization and token requests.

Use the default Colima profile with Docker, Compose supporting `!override`,
Python 3.9+, OpenSSL with `req -addext`, OpenSSH and curl. Run the commands
from the repository root as the Mac user who owns Colima. No host .NET SDK
or live account is needed for the Compose checks.

## Select the installation

Run `scripts/local_https.py home` to print the selected installation directory.
Examples below show fresh paths. A sole `~/.mcpkoskino` installation stays there,
including the older `atlassian-mcp-live/` migration source. When both roots exist,
export `MCPGATEWAY_HOME_DIR` with the intended absolute path. Read the
[rename guide](rename.md) before upgrading. Keep the same settings for teardown.

## Upgrade a single-name installation

The launcher requires the public leaf in Kestrel’s passwordless `portal.pfx`
to match `portal.crt` and cover both names. Validation, startup and Mac
trust installation reject a single-name leaf or mixed certificate pair.
Keep the original pair and trust marker together for removal. If files were
partially replaced, restore the original files from backup before cleanup.
The launcher also refuses a graph missing the local shared return.

1. Stop the foreground relay and both projects. Preserve any needed local
   database data before using `down`, which removes disposable volumes.
   If Mac integration was installed, run `scripts/mac_client.py remove`
   while the old fingerprint, certificate and project ID are still in place.
2. Move the old **controlled** folder `~/.mcpgateway/atlassian-mcp` to an
   unused private backup location. Leave the private deployment, OAuth
   certificates and credential files in place. Run `scripts/local_https.py up`
   to generate the two-name leaf and a fresh controlled project. Run
   `tests/https/smoke.py --running` and then `scripts/local_https.py down`.
3. Back up the private graph outside all mounts. Add
   `"callbackOrigin": "https://auth.mcpkoskino.test"` at the top level
   of its `defaults.json`. Retain the existing policies, portals, backend
   assignments and secret references. Check the [Web redirects](interactive.md#shared-entra-return)
   before starting. The local example uses a single delegated authority.
   Custom TLS folders must contain the matching `portal.crt` and `portal.pfx`.
4. Reinstall optional Mac integration only after verifying the fresh profile.
   For rollback, stop the new projects, remove the new integration first,
   set the new controlled folder aside and restore the old folder and graph
   with the corresponding code and registered redirects.

## Test without changing Mac trust or DNS

Start Colima with `colima start` if needed. Leave port 18443 free. For a
disposable verification, run these before starting a persistent local project.

```sh
python3 tests/https/mac_client_test.py
tests/https/smoke.py
```

The first command exercises host-file ownership on a temporary file and
simulates the keychain commands. The second runs two complete setup and
teardown cycles in a temporary private directory outside the checkout.
It validates the graph, checks published ports and the actual Mac listener,
and verifies TLS using the generated leaf, both canonical hostnames and SNI.
It checks readiness, the MCP challenge, both resource metadata paths, issuer
discovery, Host, Origin and forwarding handling, both browser handoffs
up to the Entra redirect and an empty `tools/list` with a signed synthetic JWT. It checks logs and Git for
credential markers. For the ordinary direct-only stack, run `tests/compose-smoke.sh`.

For a reusable controlled portal, run

```sh
scripts/local_https.py up
tests/https/smoke.py --running
installation="$(scripts/local_https.py home)" || exit 1
host=atlassian-mcp.mcpkoskino.test
curl -q --noproxy '*' --cacert "$installation/atlassian-mcp/portal.crt" \
  --connect-to "$host:443:127.0.0.1:18443" -fsS "https://$host/health/ready"
```

Expect `MCPGateway ready`. The private folder `~/.mcpgateway/atlassian-mcp`
holds a copy of the synthetic configuration, separate 30-day TLS, signing,
encryption and provider keys, disposable secrets and a random Compose project ID.
Rerunning `up` reuses these files and reestablishes the tunnel. Keep the folder
private. Only the provider's public verification certificate enters the container.
No Docker port is published. A dedicated SSH connection through Colima binds
only `127.0.0.1:18443` and forwards encrypted traffic to Kestrel. This avoids
wildcard listeners on versions of Lima that forward guest loopback publishes
to every Mac interface. Do not put `:18443` in the portal URL.

This profile uses [controlled metadata](../tests/https/ControlledMetadata.cs)
in a separate Docker build target. Do not follow the redirect to Microsoft.
The fixture has no real registration. The [solution tests](../README.md#verify-from-source)
use a controlled provider to complete the browser flow, including callback,
authorization code redemption and authenticated listing.

## Enable ordinary Mac clients on port 443

This optional installation requires local authorization and `socat`.
Start the controlled portal first. Ensure nothing else owns port 443.
Run the following in a terminal and keep the last command in the foreground.

```sh
scripts/mac_client.py install
sudo "$(command -v socat)" "TCP4-LISTEN:443,bind=127.0.0.1,reuseaddr,fork,su=$(id -un)" TCP4:127.0.0.1:18443
```

For each name the installer reuses a matching loopback mapping or appends a
project-tagged line to `/etc/hosts`. It checks both names for conflicts first.
It trusts just the two-name self-signed non-CA TLS leaf for SSL in the user's login
keychain. Approve only that certificate. The relay binds IPv4 loopback and
passes TLS through to Kestrel. Stop it with **Ctrl+C** before stopping the
portal. Do not leave a relay pointing at an unused local port.

In a second terminal, check the exact name and actual bindings.

```sh
dscacheutil -q host -a name atlassian-mcp.mcpkoskino.test
dscacheutil -q host -a name auth.mcpkoskino.test
netstat -an -p tcp | grep -E '\.(443|18443) +.*LISTEN'
CURL_SSL_BACKEND=SecureTransport /usr/bin/curl -q --noproxy '*' -fsS \
  https://atlassian-mcp.mcpkoskino.test/health/ready
```

Expect `127.0.0.1` for both names, both listeners only on that address, and `MCPGateway ready`.
Clients with their own trust stores may need the public `portal.crt` explicitly.
For LibreSSL curl, use `--cacert "$installation/atlassian-mcp/portal.crt"`.
Keep certificate checks enabled. Exclude both test names from any outbound proxy.

## Stop, undo and renew

Stop the foreground relay first. Run `scripts/local_https.py down` to close
this project's SSH tunnel and remove its containers, local image and disposable
database volumes. Generated files and any Mac integration remain available
for the next `up`. No shared Colima or Docker service needs restarting.

To undo Mac integration, run `scripts/mac_client.py remove` before moving any
files. This removes only the exact tagged lines and the recorded SHA-256
certificate from the login keychain with its trust entry. Existing matching
hosts entries stay in place. The installer records the fingerprint before
requesting trust. If setup is interrupted, run the same removal command.
It checks whether that certificate reached the keychain before deleting it.
Retry installation after cleanup. Keep the original certificate
and marker until removal succeeds. To renew or discard the fixture, stop
both profiles, remove Mac integration and move the private synthetic folder
aside. The next `up` creates fresh files. Repeat installation for the new leaf.

## Private local environment

The normal image uses one environment at `~/.mcpgateway/environments/local/`.
Multiple portals can reference one policy and share backend definitions here.
Keep the directory private and outside the checkout. The managed TLS leaf
remains in `~/.mcpgateway/atlassian-mcp/` so existing Mac trust and cleanup
continue to work. Only its `portal.pfx` is shared with the normal container.

### Move an older profile

Stop the relay and both projects before moving files. On an older checkout,
use that version's `scripts/local_https.py down --deployment` first. The local
PostgreSQL volume is disposable. With no per-directory overrides, run

```zsh
scripts/local_https.py migrate
```

This moves `~/.mcpgateway/atlassian-mcp-live/` on the same filesystem,
keeps the original graph in the private sibling `local.config-before-migration/`,
renames `secrets/proxy_secret` to `secrets/entra_proxy_secret` if present
and updates the corresponding secret references. It verifies the graph and
file inventory without displaying values. A completed move can be rerun.
The script refuses conflicting destinations, backups, links or proxy files.

For a new installation, create the private graph directly under `config/`.
Use the [graph layout](configuration.md#file-layout), including
`defaults.json`, `policies/`, `portals/` and `backends/`. An empty
`backends/` directory and `"backends": []` are valid. Set
`"callbackOrigin": "https://auth.mcpkoskino.test"` at the top level of
`defaults.json`. In the portal file, configure the original portal origin,
the API GUID, delegated `mcp.access`, the Entra proxy registration with `"clientSecret": "entra_proxy_secret"`, authorized
callers and [client registrations](client-verification.md#prepare-a-live-run).
The controlled example retains its own `proxy_secret` name.

### Save credentials and run

From the checkout in an interactive zsh terminal, run **one command at a time**.
Paste only the value when prompted, then press Return. Input stays hidden
and out of shell history. Skip any command whose file already exists.

```zsh
scripts/local_https.py save-proxy
```

This saves the web application's secret in `secrets/entra_proxy_secret`.
For a headless client test only, save the separate workload application's
secret in `client-secrets/entra_test_workload_secret` with

```zsh
scripts/local_https.py save-workload
```

Each command creates a private file exclusively. A retry after interruption
cannot replace an existing value. To rotate a secret, stop the project, move
the original into private storage outside all mounts and rerun its command.
Never paste credentials into command lines, environment variables or chat.
Only the client reads the workload file. The portal runs without it.

Keep the development TLS files from the controlled setup. On a fresh Mac,
run the controlled setup once and stop it before using the same port.
For an approved tenant run, execute each step after the preceding one succeeds.

```zsh
scripts/local_https.py prepare
scripts/local_https.py validate
scripts/local_https.py up --deployment
```

`prepare` generates missing local `postgres_password`, the matching
`oauth_database` connection string and distinct 30-day `oauth_signing.pfx`
and `oauth_encryption.pfx` files under `secrets/`. It leaves both Entra
files and existing database and OAuth files intact. If only a database
string remains, restore its corresponding password before retrying.
`validate` uses the normal image and read-only mounts without starting
dependencies or the portal listener. `up --deployment` starts the
separate Compose project and checks readiness and validation before
opening the SSH tunnel. Use the same curl check and optional relay above.
A healthy local portal does not establish live client compatibility.

Stop the relay first, then run

```zsh
scripts/local_https.py down --deployment
```

This closes the private tunnel, removes this project's containers and
discards its local database. It leaves the host files and Mac trust intact.
Repeat validation and startup after configuration, path or credential changes.
Use the same overrides during teardown as during startup.

### Change an existing private deployment

To retain the database across a change to protected bindings, follow
[publication](grant-storage.md#publish-a-change). Stop the relay. Obtain
`expected` from `scripts/local_https.py validate` against the complete,
independently checked source. Use the existing project and verify the
intended deployment mounts before continuing. Run each step separately.

```zsh
scripts/local_https.py drain --deployment
scripts/local_https.py cleanup-preview --deployment --expected "$expected"
# Check counts and set receipt from the preview before continuing.
scripts/local_https.py cleanup-apply --deployment --expected "$expected" --receipt "$receipt"
scripts/local_https.py cleanup-preview --deployment --expected "$expected"
scripts/local_https.py up --deployment
```

Drain closes the tunnel and stops the portal while preserving PostgreSQL
and its volume. The cleanup commands run a one-off portal without starting
dependencies or publishing ports. Keep the project isolated if any step
fails and use the [recovery instructions](grant-storage.md#publish-a-change).

### Host path overrides

The launcher supplies these **host sources** to [Compose](../compose.https.yaml).
Per-directory settings win over defaults derived from the environment root.
Use absolute paths accessible to Colima. Keep the configuration and credential
directories separate, without symlink aliases or enclosing one another.
Select just the graph folder, never an environment root. The launcher
checks filesystem identity and rejects client-only directories and workload
files anywhere within a graph, including those from another environment.
Use the launcher for these checks before Compose creates any mounts.

| Variable | Default | Use |
|---|---|---|
| `MCPGATEWAY_LOCAL_DIR` | `$HOME/.mcpgateway/environments/local` | Project ID, SSH tunnel, `client-secrets/` and defaults below |
| `MCPGATEWAY_CONFIG_DIR` | `$MCPGATEWAY_LOCAL_DIR/config` | Entire graph, read-only at `/app/config` |
| `MCPGATEWAY_SECRET_DIR` | `$MCPGATEWAY_LOCAL_DIR/secrets` | Selected files only at `/run/secrets` in each service |
| `MCPGATEWAY_TLS_DIR` | `$HOME/.mcpgateway/atlassian-mcp` | Two-name leaf and matching bundle. Only the bundle is mounted. |

If a database connection or password already exists in the selected or default
secret directory, the launcher expects the original `project` file. Restore a
missing ID before any upgrade. Private operations, including teardown, refuse
a controlled project ID even with explicit paths and both installation roots.

For a **fresh separate project only**, with a second graph and existing
credential mounts, run `new-project` once to choose a new disposable database.
This writes a new project ID and leaves the mounted files unchanged. Skip
that command for any existing project.

```zsh
installation="$(scripts/local_https.py home)" || exit 1
export MCPGATEWAY_LOCAL_DIR="$installation/environments/sandbox"
export MCPGATEWAY_CONFIG_DIR="$MCPGATEWAY_LOCAL_DIR/graph-v2"
export MCPGATEWAY_SECRET_DIR="$MCPGATEWAY_LOCAL_DIR/server-files"
scripts/local_https.py new-project
scripts/local_https.py validate
```

The launcher also supplies the Mac UID and project ID. The controlled
`up` and `down` use their own files. PostgreSQL gets only its password.
Interactive backend grants use the existing database mount. To introduce a new backend or proxy
credential, add the named file to the Compose top-level secrets and the
portal's explicit list. For example, append `- search_token` to
`services.portal.secrets` in [compose.deployment.yaml](../compose.deployment.yaml) and add this entry under
its top-level `secrets` mapping to retain the selected host source.

```yaml
  search_token:
    file: ${MCPGATEWAY_SECRET_DIR:-${MCPGATEWAY_LOCAL_DIR:?}/secrets}/search_token
```

The launcher merges `compose.yaml` and `compose.https.yaml` with
`compose.deployment.yaml` for the normal project only. The controlled
fixture uses `tests/https/controlled.yaml` as its third file. Never mount
a parent directory to pick up more files. For application-side path selection see [configuration](configuration.md#validate-a-deployment).

### Recovery and verification

On a conflict, keep both profiles and the original graph backup private.
Move unrelated destinations aside before retrying. For an interrupted move,
find the root containing the original secrets (legacy before the final
rename, environment after). With both projects stopped, move that root
back to the legacy name if needed and free. Move any revised `config/` aside
and restore the backup as `config/` if the backup exists. Reverse the
proxy rename only if the legacy file previously existed and its name is
free. Resolve any divergent credentials privately. Never merge by overwriting.
Then rerun migration. Preserve the controlled folder and its trust markers.

Run these disposable checks before starting a persistent stack. The last
uses Ruby's YAML library to exercise the documented OpenShift mounts in
the ordinary image with isolated synthetic credentials. It drains the
synthetic deployment and [publishes](grant-storage.md#publish-a-change)
the empty catalog offline before starting with the projected files.
Using a different graph on the same primary without publication can
prevent startup before the liveness probe is available.

```sh
python3 tests/https/profile_test.py
python3 tests/https/deployment_smoke.py
```
