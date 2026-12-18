# Run the local HTTPS portal on macOS

The [synthetic example](../config/examples/local) serves one portal, `atlassian-mcp`,
with no backends. Its canonical MCP resource is
`https://atlassian-mcp.mcpkoskino.test/mcp`. The issuer is
`https://atlassian-mcp.mcpkoskino.test/` and the Entra web callback is
`https://atlassian-mcp.mcpkoskino.test/signin-entra/atlassian-mcp`.
The API requests use `api://<API-app-guid>/mcp.access`. Keep the HTTPS resource
in both the MCP authorization and token requests.

Use the default Colima profile with Docker, Compose supporting `!override`,
Python 3.9+, OpenSSL with `req -addext`, OpenSSH and curl. Run the commands
from the repository root as the Mac user who owns Colima. No host .NET SDK
or live account is needed for the Compose checks.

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
and verifies TLS using the generated leaf, the canonical hostname and SNI.
It checks readiness, the MCP challenge, both resource metadata paths, issuer
discovery, Host, Origin and forwarding handling, both first redirects and
an empty `tools/list` with a signed synthetic JWT. It checks logs and Git for
credential markers. For the ordinary direct-only stack, run `tests/compose-smoke.sh`.

For a reusable controlled portal, run

```sh
scripts/local_https.py up
tests/https/smoke.py --running
host=atlassian-mcp.mcpkoskino.test
curl -q --noproxy '*' --cacert "$HOME/.mcpkoskino/atlassian-mcp/portal.crt" \
  --connect-to "$host:443:127.0.0.1:18443" -fsS "https://$host/health/ready"
```

Expect `MCPKoskino ready`. The private folder `~/.mcpkoskino/atlassian-mcp`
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

The installer reuses a matching loopback mapping or appends a project-tagged
line to `/etc/hosts`. It refuses conflicting mappings. It trusts just the
self-signed non-CA TLS leaf for this hostname and SSL in the user's login
keychain. Approve only that certificate. The relay binds IPv4 loopback and
passes TLS through to Kestrel. Stop it with **Ctrl+C** before stopping the
portal. Do not leave a relay pointing at an unused local port.

In a second terminal, check the exact name and actual bindings.

```sh
dscacheutil -q host -a name atlassian-mcp.mcpkoskino.test
netstat -an -p tcp | grep -E '\.(443|18443) +.*LISTEN'
CURL_SSL_BACKEND=SecureTransport /usr/bin/curl -q --noproxy '*' -fsS \
  https://atlassian-mcp.mcpkoskino.test/health/ready
```

Expect `127.0.0.1`, both listeners only on that address, and `MCPKoskino ready`.
Clients with their own trust stores may need the public `portal.crt` explicitly.
For LibreSSL curl, use `--cacert "$HOME/.mcpkoskino/atlassian-mcp/portal.crt"`.
Keep certificate checks enabled. Exclude this test name from any outbound proxy.

## Stop, undo and renew

Stop the foreground relay first. Run `scripts/local_https.py down` to close
this project's SSH tunnel and remove its containers, local image and disposable
database volumes. Generated files and any Mac integration remain available
for the next `up`. No shared Colima or Docker service needs restarting.

To undo Mac integration, run `scripts/mac_client.py remove` before moving any
files. This removes only the exact tagged line and the recorded SHA-256
certificate from the login keychain with its trust entry. Existing matching
hosts entries stay in place. The installer records the fingerprint before
requesting trust. If setup is interrupted, run the same removal command.
It checks whether that certificate reached the keychain before deleting it.
Retry installation after cleanup. Keep the original certificate
and marker until removal succeeds. To renew or discard the fixture, stop
both profiles, remove Mac integration and move the private synthetic folder
aside. The next `up` creates fresh files. Repeat installation for the new leaf.

## Reuse TLS with a separately prepared deployment

For later approved tenant testing, stop the relay and synthetic stack first.
Keep the local TLS files. Prepare a **separate**, private
`~/.mcpkoskino/atlassian-mcp-live` directory with these contents.

- `config/` holds the [validated graph](configuration.md) including an empty
  `backends/` directory, the exact portal ID and callback above, the API GUID,
  delegated `mcp.access`, the proxy registration, authorized callers and
  [client registrations](client-verification.md#prepare-a-live-run).
- `secrets/` holds `proxy_secret` for the web application, `postgres_password`,
  `oauth_database` for this Compose PostgreSQL service at host `postgres` with
  the matching password, and distinct `oauth_signing.pfx` and
  `oauth_encryption.pfx` as described in [shared state](interactive.md#shared-state-and-rollout).
  Use fresh disposable credentials. Keep workload credentials with the client.

When ready, `scripts/local_https.py up --deployment` uses the ordinary image
and these private mounts. It omits the controlled provider override and
shares only the development TLS certificate with the synthetic profile.
Start the foreground relay as above. Use `scripts/local_https.py down --deployment`
after stopping the relay. This also discards that local test database.
A live client run requires separate verification.
